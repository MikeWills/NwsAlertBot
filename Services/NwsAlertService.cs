using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Polls the NWS REST API for active alerts.
/// API docs: https://www.weather.gov/documentation/services-web-api
///
/// Filtering is pushed to the API where possible (zones, counties, severity,
/// urgency, certainty, event type) to minimize data transfer and processing.
/// When AdditionalEventTypes is set, a second API call is made with only the
/// geographic filter so those event types bypass the Severity filter.
///
/// Cancellations ("cancel" message type) are always fetched via a separate, unconditional
/// third query with no severity/urgency/certainty filter — NWS downgrades every cancel message
/// to severity=Minor/urgency=Past/certainty=Observed regardless of the original event's actual
/// severity, so a FilterSeverity/FilterUrgency/FilterCertainty that excludes those values would
/// otherwise silently drop every cancellation, for every alert type, before it ever reached the
/// bot. Confirmed against live NWS data for Tornado Warning and Flash Flood Warning cancels.
/// </summary>
public class NwsAlertService
{
    private readonly HttpClient _http;
    private readonly NwsSettings _settings;
    private readonly LocationSettings _location;
    private readonly ILogger<NwsAlertService> _logger;
    private readonly TimeZoneInfo _timeZone;

    public NwsAlertService(HttpClient http, NwsSettings settings, LocationSettings location, ILogger<NwsAlertService> logger)
    {
        _http = http;
        _settings = settings;
        _location = location;
        _logger = logger;
        _timeZone = ResolveTimeZone(location.TimeZone, logger);
    }

    private static TimeZoneInfo ResolveTimeZone(string id, ILogger logger)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { logger.LogWarning("Nws: Unknown TimeZone \"{Id}\"; falling back to America/Chicago.", id); }
        }

        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"); }
        catch
        {
            logger.LogWarning("Nws: Could not load America/Chicago as fallback timezone; using UTC. Set Location.TimeZone to a valid IANA ID such as \"America/Chicago\".");
            return TimeZoneInfo.Utc;
        }
    }

    public async Task<List<NwsAlert>> GetActiveAlertsAsync()
    {
        var alerts = new List<NwsAlert>();

        try
        {
            alerts = await FetchAlertsAsync(BuildUrl());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch NWS alerts.");
        }

        try
        {
            var cancellations = await FetchAlertsAsync(BuildCancelUrl());
            var seenCancel = new HashSet<string>(alerts.Select(a => a.Id), StringComparer.Ordinal);
            foreach (var a in cancellations)
                if (seenCancel.Add(a.Id)) alerts.Add(a);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NWS: Failed to fetch cancellation alerts.");
        }

        if (!string.IsNullOrWhiteSpace(_settings.AdditionalEventTypes))
        {
            try
            {
                var additional = await FetchAlertsAsync(BuildAdditionalUrl());
                var seen = new HashSet<string>(alerts.Select(a => a.Id), StringComparer.Ordinal);
                foreach (var a in additional)
                    if (seen.Add(a.Id)) alerts.Add(a);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NWS: Failed to fetch AdditionalEventTypes alerts.");
            }
        }

        _logger.LogInformation("NWS returned {Count} qualifying active alerts.", alerts.Count);
        return alerts;
    }

    private async Task<List<NwsAlert>> FetchAlertsAsync(string url)
    {
        var response = await _http.GetAsync(url);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("NWS request failed. Status={Status} URL={Url}", response.StatusCode, url);
            response.EnsureSuccessStatusCode();
        }
        var json = await response.Content.ReadAsStringAsync();
        return ParseAlerts(JsonDocument.Parse(json));
    }

    private List<NwsAlert> ParseAlerts(JsonDocument doc)
    {
        var alerts = new List<NwsAlert>();

        if (!doc.RootElement.TryGetProperty("features", out var features))
            return alerts;

        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("properties", out var props))
                continue;

            var alert = new NwsAlert
            {
                Id              = GetString(props, "id"),
                Event           = GetString(props, "event"),
                Headline        = NormalizeNwsText(GetString(props, "headline")),
                Description     = NormalizeNwsText(GetString(props, "description")),
                Instruction     = NormalizeNwsText(GetString(props, "instruction")),
                AreaDesc        = GetString(props, "areaDesc"),
                Severity        = GetString(props, "severity"),
                Urgency         = GetString(props, "urgency"),
                Certainty       = GetString(props, "certainty"),
                SenderName      = GetString(props, "senderName"),
                MessageType     = GetString(props, "messageType"),
                Sent            = GetDateTimeOffset(props, "sent"),
                Expires         = GetNullableDateTimeOffset(props, "expires"),
                Ends            = GetNullableDateTimeOffset(props, "ends"),
                DisplayTimeZone = _timeZone,
            };

            if (feature.TryGetProperty("geometry", out var geo) && geo.ValueKind != JsonValueKind.Null)
                alert.GeometryJson = geo.GetRawText();

            if (props.TryGetProperty("geocode", out var geocode) &&
                geocode.TryGetProperty("UGC", out var ugc) &&
                ugc.ValueKind == JsonValueKind.Array)
            {
                foreach (var code in ugc.EnumerateArray())
                {
                    var s = code.GetString();
                    if (!string.IsNullOrEmpty(s)) alert.GeocodeUgc.Add(s);
                }
            }

            if (props.TryGetProperty("parameters", out var parameters))
            {
                if (parameters.TryGetProperty("VTEC", out var vtecArray) &&
                    vtecArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var vtecEl in vtecArray.EnumerateArray())
                    {
                        var vtecStr = vtecEl.GetString();
                        if (string.IsNullOrEmpty(vtecStr)) continue;
                        var m = VtecPattern.Match(vtecStr);
                        if (!m.Success) continue;

                        alert.VtecAction = m.Groups["action"].Value;
                        var rawWfo = m.Groups["wfo"].Value;
                        alert.VtecWfo = rawWfo.Length == 4 && rawWfo[0] == 'K' ? rawWfo[1..] : rawWfo;
                        alert.VtecPhenomena = m.Groups["phenom"].Value;
                        alert.VtecSignificance = m.Groups["sig"].Value;
                        alert.VtecEtn = int.Parse(m.Groups["etn"].Value);
                        break; // use the first (primary) VTEC string only
                    }
                }

                alert.DamageThreat = ParseDamageThreat(parameters);

                // AFOS PIL (e.g. "SPSMPX") — used to build IEM autoplot #217 image URLs for non-VTEC products.
                if (parameters.TryGetProperty("AWIPSidentifier", out var awipsEl) &&
                    awipsEl.ValueKind == JsonValueKind.Array && awipsEl.GetArrayLength() > 0)
                {
                    var afosVal = awipsEl[0].GetString();
                    if (afosVal != null) alert.AfosId = afosVal;
                    else _logger.LogWarning("NwsAlert: AWIPSidentifier element was JSON null for alert {Id}.", alert.Id);
                }

                // WMO identifier (e.g. "WWUS83 KMPX 011045") — first 6 chars are the WMO routing code in IEM product IDs.
                if (parameters.TryGetProperty("WMOidentifier", out var wmoEl) &&
                    wmoEl.ValueKind == JsonValueKind.Array && wmoEl.GetArrayLength() > 0)
                {
                    var wmoVal = wmoEl[0].GetString();
                    if (wmoVal != null) alert.WmoIdentifier = wmoVal;
                }
            }

            alert.DetailsUrl = BuildDetailsUrl(alert);

            alerts.Add(alert);
        }

        return alerts;
    }

    /// <summary>
    /// Appends the geographic filter to the query string.
    /// Zones and counties are combined — both use the NWS "zone" parameter and the API
    /// accepts a mixed list of UGC zone codes (MNZxxx) and county codes (MNCxxx).
    /// </summary>
    private void AddGeoFilter(List<string> qs)
    {
        var ugcCodes = _location.Zones.Concat(_location.Counties).ToList();

        if (ugcCodes.Count > 0)
            qs.Add($"zone={string.Join(",", ugcCodes)}");
        else if (!string.IsNullOrWhiteSpace(_settings.State))
            qs.Add($"area={_settings.State.ToUpper()}");
        else
            _logger.LogWarning("No geographic filter configured. Fetching nationwide alerts (high volume).");
    }

    /// <summary>
    /// Main query: geographic + severity/urgency/certainty/event filters. Only "alert" and
    /// "update" message types — "cancel" is fetched separately by BuildCancelUrl() because NWS
    /// downgrades every cancellation to severity=Minor/urgency=Past/certainty=Observed
    /// regardless of the original event's severity (confirmed even for Tornado Warning and
    /// Flash Flood Warning cancellations). Any FilterSeverity/FilterUrgency/FilterCertainty
    /// that excludes those values would otherwise silently drop every single cancellation for
    /// every alert type, server-side, before the bot ever saw it.
    /// </summary>
    private string BuildUrl()
    {
        var qs = new List<string> { "status=actual", "message_type=alert,update" };

        AddGeoFilter(qs);

        if (!string.IsNullOrWhiteSpace(_settings.FilterSeverity))
            qs.Add($"severity={Uri.EscapeDataString(_settings.FilterSeverity)}");

        if (!string.IsNullOrWhiteSpace(_settings.FilterUrgency))
            qs.Add($"urgency={Uri.EscapeDataString(_settings.FilterUrgency)}");

        if (!string.IsNullOrWhiteSpace(_settings.FilterCertainty))
            qs.Add($"certainty={Uri.EscapeDataString(_settings.FilterCertainty)}");

        if (!string.IsNullOrWhiteSpace(_settings.FilterEventTypes))
            qs.Add($"event={Uri.EscapeDataString(_settings.FilterEventTypes)}");

        return "https://api.weather.gov/alerts/active?" + string.Join("&", qs);
    }

    /// <summary>
    /// Secondary query for cancellations: geographic + FilterEventTypes only — deliberately
    /// omits severity/urgency/certainty, which NWS always downgrades on cancel messages
    /// (see BuildUrl() remarks). FilterEventTypes is still applied since a cancellation for an
    /// event type the user isn't tracking at all is still not relevant to them.
    /// </summary>
    private string BuildCancelUrl()
    {
        var qs = new List<string> { "status=actual", "message_type=cancel" };

        AddGeoFilter(qs);

        if (!string.IsNullOrWhiteSpace(_settings.FilterEventTypes))
            qs.Add($"event={Uri.EscapeDataString(_settings.FilterEventTypes)}");

        return "https://api.weather.gov/alerts/active?" + string.Join("&", qs);
    }

    /// <summary>
    /// Secondary query for AdditionalEventTypes: geographic filter + specific event types only,
    /// no severity filter, so Minor events are included regardless of the main Severity setting.
    /// </summary>
    private string BuildAdditionalUrl()
    {
        var qs = new List<string> { "status=actual", "message_type=alert,update,cancel" };

        AddGeoFilter(qs);

        qs.Add($"event={Uri.EscapeDataString(_settings.AdditionalEventTypes)}");

        return "https://api.weather.gov/alerts/active?" + string.Join("&", qs);
    }

    /// <summary>
    /// Collapses NWS teletype-style mid-sentence line wraps into spaces while
    /// preserving intentional paragraph breaks (two or more consecutive newlines).
    /// </summary>
    /// <summary>The damage tag from an alert's parameters. An alert carries at most one of the three.</summary>
    internal static string? ParseDamageThreat(JsonElement parameters)
    {
        foreach (var name in new[] { "tornadoDamageThreat", "thunderstormDamageThreat", "flashFloodDamageThreat" })
            if (parameters.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0)
                return el[0].GetString();
        return null;
    }

    // Matches the fixed-position segments of a P-VTEC string:
    // /O.NEW.KMPX.HT.W.0001.260628T0000Z-260630T0000Z/
    private static readonly Regex VtecPattern = new(
        @"/[A-Z]\.(?<action>[A-Z]+)\.(?<wfo>[A-Z]{4})\.(?<phenom>[A-Z]{2})\.(?<sig>[A-Z])\.(?<etn>\d{4})\.",
        RegexOptions.Compiled);

    // AWIPSidentifier (AFOS PIL), e.g. "NPWDLH": 3-char product category + 3-char WFO id.
    private static readonly Regex AwipsIdPattern = new(@"^[A-Z]{6}$", RegexOptions.Compiled);

    /// <summary>
    /// Builds a human-readable "Details" link for the alert instead of the raw
    /// api.weather.gov JSON endpoint (which iMessage/SMS link previews render as an
    /// unreadable JSON dump). Prefers the NWS text-product viewer built from the AFOS PIL
    /// (server-rendered HTML); falls back to IEM's VTEC event page (a JS single-page app —
    /// worse link-preview quality, but still a real webpage) if the PIL is missing/malformed.
    /// </summary>
    internal static string? BuildDetailsUrl(NwsAlert alert)
    {
        if (alert.AfosId != null && AwipsIdPattern.IsMatch(alert.AfosId))
        {
            string product = alert.AfosId[..3];
            string wfo = alert.AfosId[3..];
            return $"https://forecast.weather.gov/product.php?site=NWS&issuedby={wfo}&product={product}&format=CI&version=1&glossary=0";
        }

        if (alert.VtecWfo != null && alert.VtecPhenomena != null && alert.VtecSignificance != null && alert.VtecEtn.HasValue)
        {
            return "https://mesonet.agron.iastate.edu/vtec/" +
                   $"?wfo=K{alert.VtecWfo}&phenomena={alert.VtecPhenomena}&significance={alert.VtecSignificance}" +
                   $"&eventid={alert.VtecEtn.Value:D4}&year={alert.Sent.Year}";
        }

        return null;
    }

    internal static string NormalizeNwsText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = text.Replace("\r\n", "\n").Replace("\r", "\n");
        text = Regex.Replace(text, @"(?<!\n)\n(?!\n)", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    private static string GetString(JsonElement el, string key)
    {
        if (el.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? "";
        return "";
    }

    private static DateTimeOffset GetDateTimeOffset(JsonElement el, string key)
    {
        var s = GetString(el, key);
        return DateTimeOffset.TryParse(s, out var dt) ? dt : DateTimeOffset.UtcNow;
    }

    private static DateTimeOffset? GetNullableDateTimeOffset(JsonElement el, string key)
    {
        var s = GetString(el, key);
        return DateTimeOffset.TryParse(s, out var dt) ? dt : null;
    }
}
