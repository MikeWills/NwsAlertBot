using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Polls the SPC (Storm Prediction Center) Day 1/Day 2 Convective Outlook GeoJSON feeds
/// and checks each monitored location (derived from Location.Zones/Location.Counties) against the
/// categorical risk polygons (TSTM/MRGL/SLGT/ENH/MDT/HIGH) and the tornado/wind/hail
/// probability polygons. Produces one synthetic NwsAlert per (location, day) that is in
/// any non-"None" categorical risk, bundling the tornado/wind/hail breakdown and a
/// categorical outlook map image (via Iowa State's IEM Mesonet plotting service, keyed
/// off the location's WFO/state) that flows through the same MapImageUrl pipeline as
/// Mapbox alert maps.
/// Docs: https://www.spc.noaa.gov/misc/about.html
/// </summary>
public class SpcOutlookService
{
    private readonly HttpClient _http;
    private readonly SpcSettings _settings;
    private readonly LocationSettings _location;
    private readonly NwsZoneService _zones;
    private readonly ILogger<SpcOutlookService> _logger;

    private const string BaseUrl = "https://www.spc.noaa.gov/products/outlook/";

    private List<MonitoredLocation>? _locations;
    private DateTimeOffset _lastCheckedUtc = DateTimeOffset.MinValue;
    private readonly TimeZoneInfo _timeZone;

    /// <summary>How many checks an outlook with a missing hazard layer gets before it is posted as "unavailable".</summary>
    private const int MaxIncompleteChecks = 3;

    // Day -> the outlook last seen with a missing hazard layer, and how many checks it has been missing for.
    private readonly Dictionary<int, (string Id, int Checks)> _incomplete = new();

    private const string StateFile = "spc_outlook_state.json";
    private SpcOutlookHistory? _history;
    private bool _historyChanged;

    /// <summary>
    /// One hazard's highest risk over the monitored locations. Available = false means the layer
    /// couldn't be read, which must never be shown as "below threshold". A null Probability on an
    /// available layer does mean below SPC's lowest contour (2% tornado, 5% wind/hail).
    /// </summary>
    internal record HazardRisk(bool Available, double? Probability, string? Cig);

    /// <summary>The highest risk across the monitored locations for one outlook. Label is null when none is in any category.</summary>
    internal record OutlookRisk(
        int Day, int Dn, string? Label, string? Label2,
        HazardRisk Tornado, HazardRisk Wind, HazardRisk Hail,
        DateTimeOffset? Issue, DateTimeOffset? Valid, DateTimeOffset? Expire,
        string? Wfo, string? State)
    {
        public bool IsComplete => Tornado.Available && Wind.Available && Hail.Available;

        /// <summary>
        /// Dedup ID from ISSUE_ISO, or EXPIRE_ISO (stable for the outlook period) if that's absent. Never
        /// UtcNow: it would re-post the same outlook every poll. Null when SPC gave neither.
        /// </summary>
        public string? Id => (Issue ?? Expire) is { } stamp ? $"SPC-Day{Day}-{stamp:yyyyMMddHHmm}" : null;
    }

    public SpcOutlookService(HttpClient http, SpcSettings settings, LocationSettings location, NwsZoneService zones, ILogger<SpcOutlookService> logger)
    {
        _http = http;
        _settings = settings;
        _location = location;
        _zones = zones;
        _logger = logger;
        _timeZone = ResolveTimeZone(location.TimeZone, logger);
    }

    private static TimeZoneInfo ResolveTimeZone(string id, ILogger logger)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { logger.LogWarning("Spc: Unknown TimeZone \"{Id}\"; falling back to America/Chicago.", id); }
        }

        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"); }
        catch
        {
            logger.LogWarning("Spc: Could not load America/Chicago as fallback timezone; using UTC. Set Location.TimeZone to a valid IANA ID such as \"America/Chicago\".");
            return TimeZoneInfo.Utc;
        }
    }

    public bool IsEnabled => _settings.Enabled;
    public IReadOnlyList<string> Platforms => _settings.Platforms;

    /// <summary>Settings that can't work, for the startup log. Empty while the feed is off.</summary>
    public List<string> ConfigWarnings => IsEnabled ? ConfigReport.SpcWarnings(_settings) : new();

    /// <summary>
    /// Returns synthetic alerts for every monitored location currently in a non-"None"
    /// categorical outlook on Day 1 or Day 2. Returns an empty list (no HTTP calls) if
    /// called before CheckIntervalSeconds has elapsed since the last check.
    /// </summary>
    public async Task<List<NwsAlert>> GetOutlookAlertsAsync()
    {
        if (!_settings.Enabled) return new();

        if (DateTimeOffset.UtcNow - _lastCheckedUtc < TimeSpan.FromSeconds(_settings.CheckIntervalSeconds))
            return new();
        _lastCheckedUtc = DateTimeOffset.UtcNow;

        var locations = await EnsureLocationsResolvedAsync();
        if (locations.Count == 0)
        {
            _logger.LogWarning("Spc: No monitored locations resolved from Location.Zones/Location.Counties. Skipping outlook check.");
            return new();
        }

        _history ??= new SpcOutlookHistory(StateFile,
            (MonitoredLocation.IsCenterMode(_settings.AreaMatch) ? "Center:" : "Overlap:") + string.Join(",", locations.Select(l => l.Code).Order(StringComparer.Ordinal)));

        var results = new List<NwsAlert>();
        foreach (var day in new[] { 1, 2 })
        {
            var alert = await CheckDayAsync(day, locations);
            if (alert != null) results.Add(alert);
        }

        return results;
    }

    private async Task<List<MonitoredLocation>> EnsureLocationsResolvedAsync()
    {
        if (_locations != null) return _locations;

        var codes = _location.Zones.Concat(_location.Counties).ToList();
        var resolved = new List<MonitoredLocation>();

        foreach (var code in codes)
        {
            var info = await _zones.GetZoneInfoAsync(code);
            if (info == null)
            {
                _logger.LogWarning("Spc: Could not resolve geometry for {Code}; this location will not be monitored.", code);
                continue;
            }

            var location = MonitoredLocation.Create(code, info, _settings.AreaMatch);
            if (location == null)
            {
                _logger.LogWarning("Spc: No usable polygon for {Code}; this location will not be monitored.", code);
                continue;
            }

            resolved.Add(location);
        }

        _locations = resolved;

        if (resolved.Count > 0)
            _logger.LogInformation("Spc: Resolved {Count} monitored location(s) for outlook checks.", resolved.Count);
        else
            _logger.LogWarning("Spc: No zone/county geometries resolved. Zones and Counties must be configured; State-only config is not supported for SPC outlook polygon checking.");

        return resolved;
    }

    private async Task<NwsAlert?> CheckDayAsync(int day, List<MonitoredLocation> locations)
    {
        try
        {
            using var catDoc  = await FetchLayerAsync($"day{day}otlk_cat.lyr.geojson");
            using var tornDoc = await FetchLayerAsync($"day{day}otlk_torn.lyr.geojson");
            using var windDoc = await FetchLayerAsync($"day{day}otlk_wind.lyr.geojson");
            using var hailDoc = await FetchLayerAsync($"day{day}otlk_hail.lyr.geojson");

            if (catDoc == null) return null;

            var risk = Evaluate(day, catDoc, tornDoc, windDoc, hailDoc, locations);
            if (risk == null) return null;
            if (risk.Id == null)
            {
                _logger.LogWarning("Spc: Skipping Day {Day} outlook — both ISSUE_ISO and EXPIRE_ISO are absent.", day);
                return null;
            }

            if (!_history!.IsNew(risk) || ShouldRetryIncomplete(risk)) return null;

            var decision = _history.Decide(risk, _settings);
            if (decision.Next != null)
            {
                _history.Remember(decision.Next);
                _historyChanged = true;
            }

            if (decision.Action == SpcOutlookHistory.Action.None && risk.Label != null)
                _logger.LogInformation("Spc: Day {Day} outlook ({Label}) not posted: unchanged or below Spc.MinRisk.", day, risk.Label);

            switch (decision.Action)
            {
                case SpcOutlookHistory.Action.Post:
                    var alert = BuildAlert(risk, _timeZone, decision.Previous?.Risk, _settings.TornadoFocusPercent)!;
                    alert.IsHighlighted = IsHighlighted(risk, decision.Previous?.Risk, _settings);
                    return alert;
                case SpcOutlookHistory.Action.Dropped:
                    return BuildDroppedAlert(risk, decision.Previous!.Risk, _timeZone);
                default:
                    return null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Spc: Failed to check Day {Day} outlook.", day);
            return null;
        }
    }

    /// <summary>Persists what GetOutlookAlertsAsync found. Called once those alerts have been posted.</summary>
    public void SaveHistory()
    {
        if (!_historyChanged) return;
        _historyChanged = false;
        if (!_history!.Save(DateTimeOffset.UtcNow))
            _logger.LogWarning("Spc: Could not write {File}; after a restart the next outlook may repeat or have no trend.", StateFile);
    }

    /// <summary>
    /// True while an outlook with an unreadable hazard layer should be held and re-checked on the next
    /// poll instead of posted. Gives up after MaxIncompleteChecks so a layer SPC stops publishing can't
    /// silence outlooks entirely; the post then says "unavailable" for that hazard.
    /// </summary>
    private bool ShouldRetryIncomplete(OutlookRisk risk)
    {
        if (risk.IsComplete)
        {
            _incomplete.Remove(risk.Day);
            return false;
        }

        int checks = _incomplete.TryGetValue(risk.Day, out var seen) && seen.Id == risk.Id ? seen.Checks + 1 : 1;
        _incomplete[risk.Day] = (risk.Id!, checks);
        if (checks >= MaxIncompleteChecks) return false;

        _logger.LogWarning("Spc: Day {Day} outlook is missing hazard data; retrying next poll ({Checks}/{Max}).",
            risk.Day, checks, MaxIncompleteChecks);
        _lastCheckedUtc = DateTimeOffset.MinValue;
        return true;
    }

    /// <summary>Highest categorical, tornado, wind and hail risk across all locations, or null if the category layer is empty.</summary>
    internal static OutlookRisk? Evaluate(
        int day, JsonDocument cat, JsonDocument? torn, JsonDocument? wind, JsonDocument? hail, List<MonitoredLocation> locations)
    {
        var catFeatures = cat.RootElement.GetProperty("features");
        if (catFeatures.GetArrayLength() == 0) return null;

        // Every feature in a layer carries the same times, including the empty "no risk" feature.
        var times = catFeatures[0].GetProperty("properties");
        var issue = ParseIso(times, "ISSUE_ISO");

        int bestDn = -1;
        string? label = null, label2 = null;
        MonitoredLocation? bestLocation = null;
        var categories = ParseAreas(catFeatures);
        foreach (var loc in locations)
        {
            var (dn, locLabel, locLabel2) = FindCategorical(categories, loc);
            if (locLabel == null || dn <= bestDn) continue;
            (bestDn, label, label2, bestLocation) = (dn, locLabel, locLabel2, loc);
        }

        return new OutlookRisk(
            day, bestDn, label, label2,
            EvaluateHazard(torn, issue, locations), EvaluateHazard(wind, issue, locations), EvaluateHazard(hail, issue, locations),
            issue, ParseIso(times, "VALID_ISO"), ParseIso(times, "EXPIRE_ISO"),
            bestLocation?.Wfo, bestLocation?.State);
    }

    private static HazardRisk EvaluateHazard(JsonDocument? layer, DateTimeOffset? catIssue, List<MonitoredLocation> locations)
    {
        var unavailable = new HazardRisk(false, null, null);
        if (layer == null) return unavailable;

        // SPC publishes the layers as separate files; one from another issuance doesn't belong to this outlook.
        var features = layer.RootElement.GetProperty("features");
        if (features.GetArrayLength() == 0 || ParseIso(features[0].GetProperty("properties"), "ISSUE_ISO") != catIssue)
            return unavailable;

        double? probability = null;
        string? cig = null;
        foreach (var feature in features.EnumerateArray())
        {
            // Labels are a probability ("0.05"), a conditional intensity group ("CIG1"), or text such as
            // "Less Than 2% All Areas" on the empty no-risk feature.
            var value = feature.GetProperty("properties").GetProperty("LABEL").GetString();
            if (string.IsNullOrEmpty(value)) continue;
            bool isCig = value.StartsWith("CIG", StringComparison.OrdinalIgnoreCase);
            double pct = 0;
            if (!isCig && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out pct)) continue;
            var area = PolygonGeometry.ParseArea(feature.GetProperty("geometry").GetRawText());
            if (!locations.Any(loc => loc.IsIn(area))) continue;

            if (isCig)
            {
                if (string.CompareOrdinal(value, cig) > 0) cig = value;
            }
            else if (probability == null || pct > probability) probability = pct;
        }
        return new HazardRisk(true, probability, cig);
    }

    private static List<(JsonElement Props, Geometry? Area)> ParseAreas(JsonElement features) =>
        features.EnumerateArray()
            .Select(f => (f.GetProperty("properties"), PolygonGeometry.ParseArea(f.GetProperty("geometry").GetRawText())))
            .ToList();

    private async Task<JsonDocument?> FetchLayerAsync(string fileName)
    {
        try
        {
            var response = await _http.GetAsync(BaseUrl + fileName);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Spc: {File} returned {Status}.", fileName, response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync();
            return JsonDocument.Parse(json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spc: Failed to fetch {File}.", fileName);
            return null;
        }
    }

    private static (int Dn, string? Label, string? Label2) FindCategorical(List<(JsonElement Props, Geometry? Area)> features, MonitoredLocation loc)
    {
        int bestDn = -1;
        string? label = null, label2 = null;

        foreach (var (props, area) in features)
        {
            if (!loc.IsIn(area)) continue;
            if (!props.TryGetProperty("DN", out var dnEl) || !dnEl.TryGetInt32(out int dn)) continue;
            if (dn <= bestDn) continue;

            bestDn = dn;
            label  = props.GetProperty("LABEL").GetString();
            label2 = props.GetProperty("LABEL2").GetString();
        }

        return (bestDn, label, label2);
    }

    // SPC timestamps are UTC. AssumeUniversal treats offset-free strings as UTC;
    // explicit offsets (+00:00, Z) are still honoured.
    private static DateTimeOffset? ParseIso(JsonElement props, string key)
    {
        if (!props.TryGetProperty(key, out var el)) return null;
        var str = el.GetString();
        return str != null && DateTimeOffset.TryParse(str, null,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt : null;
    }

    /// <summary>True when the tornado risk is worth interrupting someone for: at or above the focus, or higher than last time.</summary>
    internal static bool IsHighlighted(OutlookRisk risk, OutlookRisk? previous, SpcSettings settings) =>
        SpcOutlookHistory.MeetsTornadoFocus(risk, settings) ||
        (previous is { Tornado.Available: true } && (risk.Tornado.Probability ?? 0) > (previous.Tornado.Probability ?? 0));

    internal static string SeverityFor(string? label) => label switch
    {
        "HIGH" => "Extreme",
        "MDT"  => "Severe",
        "ENH"  => "Severe",
        "SLGT" => "Moderate",
        _      => "Minor", // MRGL, TSTM
    };

    /// <summary>
    /// "TODAY" / "TOMORROW (Thu)" / "FRI" for the outlook's convective day, relative to the local date it
    /// was issued. An outlook day ends at 12Z, so the day it describes began 24 hours before that.
    /// </summary>
    internal static string DayName(DateTimeOffset issue, DateTimeOffset expire, TimeZoneInfo timeZone)
    {
        var day = TimeZoneInfo.ConvertTime(expire.AddDays(-1), timeZone);
        int daysOut = (day.Date - TimeZoneInfo.ConvertTime(issue, timeZone).Date).Days;
        string weekday = day.ToString("ddd", CultureInfo.InvariantCulture);
        return daysOut switch
        {
            <= 0 => "TODAY",
            1    => $"TOMORROW ({weekday})",
            _    => weekday.ToUpperInvariant(),
        };
    }

    // SPC's lowest contours are 2% (tornado) and 5% (wind/hail); no polygon means below that, not zero.
    private static string FormatPct(HazardRisk risk, string below) =>
        !risk.Available ? "unavailable" : risk.Probability is { } p ? $"{p * 100:0}%" : below;

    private static string Hazard(string name, HazardRisk risk, string below) =>
        $"{name} {FormatPct(risk, below)}" + (risk.Cig != null ? $" {risk.Cig}" : "");

    /// <summary>
    /// Builds the post so the notification alone answers "is this day worth attention": day, tornado
    /// chance and category in the headline (with what they were in the previous outlook for the same
    /// day, if they changed), everything else on one line under it.
    /// </summary>
    internal static NwsAlert? BuildAlert(OutlookRisk risk, TimeZoneInfo timeZone, OutlookRisk? previous = null, int tornadoFocusPercent = 0)
    {
        if (risk.Id == null || risk.Label == null) return null;

        string tornadoWas = previous is { Tornado.Available: true } && risk.Tornado.Available
                            && previous.Tornado.Probability != risk.Tornado.Probability
            ? $" (was {FormatPct(previous.Tornado, "< 2%")})" : "";
        string categoryWas = previous != null && previous.Label != risk.Label ? $" (was {CategoryName(previous)})" : "";

        bool leadWithTornado = risk.Tornado.Probability != null || tornadoWas != "";
        string headline = $"{DayName(risk, timeZone)}: " +
            (leadWithTornado ? $"Tornado {FormatPct(risk.Tornado, "< 2%")}{tornadoWas}, " : "") +
            risk.Label2 + categoryWas;

        var alert = NewAlert(risk, timeZone);
        alert.Severity    = SeverityFor(risk.Label);
        // At the focus the question is where the tornado risk is, not where the category is.
        if (tornadoFocusPercent > 0 && Math.Round((risk.Tornado.Probability ?? 0) * 100) >= tornadoFocusPercent)
            alert.MapImageUrl = BuildOutlookImageUrl(risk.Day, risk.Wfo, risk.State, "tornado");
        alert.Headline    = headline;
        alert.Instruction = HazardLine(risk, leadWithTornado);
        return alert;
    }

    /// <summary>
    /// The risk went away or fell below Spc.MinRisk. Carries the earlier outlook's severity so every
    /// platform whose MinSeverity let that one through also gets this.
    /// </summary>
    internal static NwsAlert BuildDroppedAlert(OutlookRisk risk, OutlookRisk previous, TimeZoneInfo timeZone)
    {
        var alert = NewAlert(risk, timeZone);
        alert.MessageType = "Cancel";
        alert.Severity    = SeverityFor(previous.Label);
        alert.Headline    = $"{DayName(risk, timeZone)}: Risk dropped to {CategoryName(risk)} (was {CategoryName(previous)})";
        alert.Instruction = risk.Label == null ? "" : HazardLine(risk, tornadoInHeadline: false);
        return alert;
    }

    // "Slight Risk" -> "Slight"
    private static string CategoryName(OutlookRisk risk) =>
        risk.Label == null ? "none" : (risk.Label2 ?? risk.Label).Replace(" Risk", "");

    private static string DayName(OutlookRisk risk, TimeZoneInfo timeZone) =>
        risk.Issue is { } issue && risk.Expire is { } expire ? DayName(issue, expire, timeZone) : $"DAY {risk.Day}";

    private static string HazardLine(OutlookRisk risk, bool tornadoInHeadline)
    {
        // The tornado percentage is already in the headline; repeat only its intensity group.
        var hazards = new List<string>();
        if (!tornadoInHeadline) hazards.Add(Hazard("Tornado", risk.Tornado, "< 2%"));
        else if (risk.Tornado.Cig != null) hazards.Add($"Tornado {risk.Tornado.Cig}");
        hazards.Add(Hazard("Wind", risk.Wind, "< 5%"));
        hazards.Add(Hazard("Hail", risk.Hail, "< 5%"));

        return string.Join(" | ", hazards);
    }

    /// <summary>The fields every outlook post shares.</summary>
    private static NwsAlert NewAlert(OutlookRisk risk, TimeZoneInfo timeZone) => new()
    {
        Id              = risk.Id!,
        Event           = $"SPC Day {risk.Day} Convective Outlook",
        AreaDesc        = "Monitored Area",
        SenderName      = "NOAA Storm Prediction Center",
        Sent            = risk.Issue ?? DateTimeOffset.UtcNow,
        ValidFrom       = risk.Valid,
        Expires         = risk.Expire,
        MapImageUrl     = BuildOutlookImageUrl(risk.Day, risk.Wfo, risk.State),
        DetailsUrl      = $"https://www.spc.noaa.gov/products/outlook/day{risk.Day}otlk.html",
        IsSpcOutlook    = true,
        DisplayTimeZone = timeZone,
    };

    /// <summary>
    /// Builds an IEM Mesonet auto-plot URL showing the categorical (or "tornado") outlook for the location's
    /// WFO/state, e.g. https://mesonet.agron.iastate.edu/plotting/auto/plot/220/which:1C::...
    /// Returns null if the WFO or state couldn't be resolved (e.g. some Alaska/Pacific/Caribbean
    /// offices use ICAO-prefixed codes on IEM's side that don't match the NWS API's plain CWA id).
    /// No API key required. Plot docs: https://mesonet.agron.iastate.edu/plotting/auto/?q=220
    /// </summary>
    private static string? BuildOutlookImageUrl(int day, string? wfo, string? state, string category = "categorical")
    {
        if (string.IsNullOrEmpty(wfo) || string.IsNullOrEmpty(state)) return null;

        return "https://mesonet.agron.iastate.edu/plotting/auto/plot/220/" +
               $"which:{day}C::cat:{category}::t:cwa::network:WFO::wfo:{wfo}::csector:{state}::_r:t::dpi:100.png";
    }

}
