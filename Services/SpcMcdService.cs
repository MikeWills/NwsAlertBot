using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Polls the NWS products API for SPC Mesoscale Discussions (MCDs) and checks
/// each active MCD polygon against the monitored zones/counties. Produces
/// a synthetic NwsAlert for each MCD that is currently active and covers at least
/// one monitored location.
///
/// MCDs are issued from KWNS as product type "SWO" on the NWS API. They contain
/// a LAT...LON polygon in concatenated lat/lon pairs (4-digit lat×100 N + 4-digit lon×100 W,
/// always 8 chars — SPC drops the leading "1" when lon &gt;= 100.00°W rather than widening
/// the field) and a "Valid DDHHMM Z - DDHHMM Z" line for the active window.
/// Image URL: https://www.spc.noaa.gov/products/md/{year}/mcd{NNNN}.png
/// </summary>
public class SpcMcdService
{
    private readonly HttpClient _http;
    private readonly SpcMcdSettings _settings;
    private readonly LocationSettings _location;
    private readonly NwsZoneService _zones;
    private readonly ILogger<SpcMcdService> _logger;
    private readonly TimeZoneInfo _timeZone;

    private List<MonitoredLocation>? _locations;
    private DateTimeOffset _lastCheckedUtc = DateTimeOffset.MinValue;
    // ConcurrentDictionary used as a thread-safe set — Task.WhenAll writes concurrently.
    private readonly ConcurrentDictionary<string, byte> _checkedUuids = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex McdNumberRegex = new(
        @"Mesoscale Discussion\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ValidTimeRegex = new(
        @"Valid\s+(\d{6})Z\s*-\s*(\d{6})Z", RegexOptions.Compiled);
    private static readonly Regex LatLonRegex = new(
        @"LAT\.\.\.LON\s+([\d\s]+?)(?=\n\n|\n[A-Z]|\z)", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex AreasAffectedRegex = new(
        @"Areas affected\.\.\.(.*?)(?=\n\nConcerning|\nConcerning)", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ConcerningRegex = new(
        @"Concerning\.\.\.(.*?)(?=\n\nValid|\nValid)", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex WatchProbabilityRegex = new(
        @"Probability of Watch Issuance\.\.\.\s*(\d+)\s*percent", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PeakRegex = new(
        @"MOST PROBABLE PEAK (TORNADO INTENSITY|WIND GUST|HAIL SIZE)\.\.\.[ \t]*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public bool IsEnabled => _settings.Enabled;
    public IReadOnlyList<string> Platforms => _settings.Platforms;

    /// <summary>Settings that can't work, for the startup log. Empty while the feed is off.</summary>
    public List<string> ConfigWarnings => IsEnabled ? ConfigReport.SpcMcdWarnings(_settings) : new();

    public SpcMcdService(
        HttpClient http,
        SpcMcdSettings settings,
        LocationSettings location,
        NwsZoneService zones,
        ILogger<SpcMcdService> logger)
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
            catch { logger.LogWarning("SpcMcd: Unknown TimeZone \"{Id}\"; falling back to America/Chicago.", id); }
        }
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"); }
        catch
        {
            logger.LogWarning("SpcMcd: Could not load America/Chicago; using UTC.");
            return TimeZoneInfo.Utc;
        }
    }

    /// <summary>
    /// Returns synthetic alerts for any active SPC Mesoscale Discussion whose polygon
    /// covers at least one monitored zone/county (see SpcMcd.AreaMatch). Returns an empty list when
    /// called before CheckIntervalSeconds has elapsed since the last check.
    /// </summary>
    public async Task<List<NwsAlert>> GetMcdAlertsAsync()
    {
        if (!_settings.Enabled) return new();

        if (DateTimeOffset.UtcNow - _lastCheckedUtc < TimeSpan.FromSeconds(_settings.CheckIntervalSeconds))
            return new();
        _lastCheckedUtc = DateTimeOffset.UtcNow;

        var locations = await EnsureLocationsAsync();
        if (locations.Count == 0)
        {
            _logger.LogWarning("SpcMcd: No monitored locations resolved; skipping MCD check.");
            return new();
        }

        var results = new List<NwsAlert>();
        try
        {
            var listing = await FetchProductListingAsync();
            var newUuids = listing.Where(uuid => !_checkedUuids.ContainsKey(uuid)).ToList();

            if (newUuids.Count > 0)
            {
                var fetchTasks = newUuids
                    .Select(uuid => FetchAndProcessAsync(uuid, locations))
                    .ToArray();
                var processed = await Task.WhenAll(fetchTasks);
                foreach (var alert in processed.Where(a => a != null))
                    results.Add(alert!);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SpcMcd: Failed to check for active MCDs.");
        }

        return results;
    }

    private async Task<NwsAlert?> FetchAndProcessAsync(
        string uuid,
        List<MonitoredLocation> locations)
    {
        try
        {
            var text = await FetchProductTextAsync(uuid);
            if (text == null) return null;  // transient error — don't mark seen; retry next cycle

            // Mark seen only after a successful fetch so transient 503s don't permanently suppress.
            _checkedUuids.TryAdd(uuid, 0);

            if (!text.Contains("SWOMCD", StringComparison.OrdinalIgnoreCase)) return null;

            var mcdNum = ParseMcdNumber(text);
            if (mcdNum == null) return null;

            var now = DateTimeOffset.UtcNow;
            var (issueUtc, expireUtc) = ParseValidWindow(text, now);
            if (issueUtc == null || expireUtc == null) return null;

            if (now < issueUtc.Value || now > expireUtc.Value) return null;

            var polygon = ParseLatLon(text);
            if (polygon == null || polygon.Count < 3) return null;

            var area = ToPolygon(polygon);
            if (!locations.Any(loc => loc.IsIn(area))) return null;

            _logger.LogInformation("SpcMcd: MCD #{Num} covers monitored area (expires {Expire:HH:mm}Z).",
                mcdNum.Value, expireUtc.Value);

            return BuildAlert(text, mcdNum.Value, issueUtc.Value, expireUtc.Value, polygon, _timeZone);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SpcMcd: Error processing product {Uuid}.", uuid);
            return null;
        }
    }

    private async Task<List<string>> FetchProductListingAsync()
    {
        var response = await _http.GetAsync("https://api.weather.gov/products?type=SWO&limit=50");
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("SpcMcd: Products API returned {Status}.", response.StatusCode);
            return new();
        }

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("@graph", out var graph)) return new();

        var now = DateTimeOffset.UtcNow;
        var result = new List<string>();

        foreach (var item in graph.EnumerateArray())
        {
            if (!item.TryGetProperty("@id", out var idEl)) continue;
            var url = idEl.GetString();
            if (string.IsNullOrEmpty(url)) continue;
            var uuid = url.Split('/').Last();

            // MCDs come only from KWNS (SPC Norman OK). Skip items with any other office,
            // including items where issuingOffice is absent.
            if (!item.TryGetProperty("issuingOffice", out var officeEl) ||
                officeEl.GetString() != "KWNS") continue;

            DateTimeOffset issuanceTime = now;
            if (item.TryGetProperty("issuanceTime", out var timeEl))
            {
                var timeStr = timeEl.GetString() ?? "";
                if (!DateTimeOffset.TryParse(timeStr, null,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out issuanceTime))
                    issuanceTime = now;
            }

            // MCDs last at most 3 hours — look back 6 to be safe
            if (now - issuanceTime > TimeSpan.FromHours(6)) continue;

            result.Add(uuid);
        }

        return result;
    }

    private async Task<string?> FetchProductTextAsync(string uuid)
    {
        try
        {
            var response = await _http.GetAsync($"https://api.weather.gov/products/{uuid}");
            if (!response.IsSuccessStatusCode) return null;
            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("productText", out var el) ? el.GetString() : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SpcMcd: Failed to fetch product {Uuid}.", uuid);
            return null;
        }
    }

    private async Task<List<MonitoredLocation>> EnsureLocationsAsync()
    {
        if (_locations != null) return _locations;

        var codes = _location.Zones.Concat(_location.Counties).ToList();
        var resolved = new List<MonitoredLocation>();

        foreach (var code in codes)
        {
            var info = await _zones.GetZoneInfoAsync(code);
            if (info == null)
            {
                _logger.LogWarning("SpcMcd: Could not resolve geometry for {Code}; skipping.", code);
                continue;
            }
            var location = MonitoredLocation.Create(code, info, _settings.AreaMatch);
            if (location == null)
            {
                _logger.LogWarning("SpcMcd: No usable polygon for {Code}; skipping.", code);
                continue;
            }
            resolved.Add(location);
        }

        // Cache even when empty — avoids repeated zone API calls on every poll if config is wrong.
        _locations = resolved;

        if (resolved.Count > 0)
            _logger.LogInformation("SpcMcd: Resolved {Count} monitored location(s).", resolved.Count);
        else
            _logger.LogWarning("SpcMcd: No zone/county geometries resolved. Zones and Counties must be configured; State-only config is not supported for MCD polygon checking.");

        return resolved;
    }

    internal static int? ParseMcdNumber(string text)
    {
        var m = McdNumberRegex.Match(text);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    internal static (DateTimeOffset? Issue, DateTimeOffset? Expire) ParseValidWindow(string text, DateTimeOffset now)
    {
        var m = ValidTimeRegex.Match(text);
        if (!m.Success) return (null, null);

        // Share the same `now` snapshot for both parses to avoid month-boundary split.
        var issue  = ParseDdhhmm(m.Groups[1].Value, now);
        var expire = ParseDdhhmm(m.Groups[2].Value, now);

        // Handle midnight crossover (expire before issue after wrapping)
        if (issue != null && expire != null && expire.Value < issue.Value)
            expire = expire.Value.AddDays(1);

        return (issue, expire);
    }

    /// <summary>
    /// Parses a 6-digit DDHHMM UTC string from SPC product valid lines.
    /// The ValidTimeRegex guarantees exactly 6 decimal digits, so length and parse always succeed.
    /// Uses the caller's UTC snapshot to handle month-boundary edge cases deterministically.
    /// </summary>
    private static DateTimeOffset? ParseDdhhmm(string ddhhmm, DateTimeOffset now)
    {
        int day  = int.Parse(ddhhmm[..2]);
        int hour = int.Parse(ddhhmm[2..4]);
        int min  = int.Parse(ddhhmm[4..6]);

        var candidates = new List<DateTimeOffset>();
        for (int delta = -1; delta <= 1; delta++)
        {
            try
            {
                var d = now.AddMonths(delta);
                candidates.Add(new DateTimeOffset(d.Year, d.Month, day, hour, min, 0, TimeSpan.Zero));
            }
            catch { }
        }

        return candidates.Count == 0 ? null : candidates.MinBy(c => Math.Abs((c - now).TotalHours));
    }

    /// <summary>
    /// Parses the LAT...LON block from MCD product text.
    /// Tokens are always 8 chars: 4-digit lat×100 + 4-digit lon×100 (e.g. 42769694 →
    /// 42.76°N, 96.94°W). For lon &gt;= 100.00°W, SPC drops the leading "1" digit instead of
    /// widening the field (e.g. 101.73°W is encoded as 0173, not 10173) — confirmed against
    /// live MCD product text. CONUS longitudes run ~67-125°W, so the wrapped range (0000-2500)
    /// never overlaps the unwrapped range (6700-9999), making the unwrap unambiguous.
    /// </summary>
    internal static List<(double Lat, double Lon)>? ParseLatLon(string text)
    {
        var m = LatLonRegex.Match(text);
        if (!m.Success) return null;

        var tokens = m.Groups[1].Value
            .Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);

        var polygon = new List<(double, double)>();
        foreach (var token in tokens)
        {
            if (token.Length != 8) continue;
            if (!double.TryParse(token[..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out double lat100)) continue;
            if (!double.TryParse(token[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out double lon100)) continue;
            if (lon100 < 5000) lon100 += 10000;
            polygon.Add((lat100 / 100.0, -lon100 / 100.0));
        }

        return polygon.Count >= 3 ? polygon : null;
    }

    /// <summary>
    /// How long a new MCD is held while SPC's graphic returns 404. SPC can publish the text
    /// before the image, and the HTTP resilience handler doesn't retry a 404.
    /// </summary>
    internal static readonly TimeSpan ImageWaitLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// True if posting should wait for a later poll because SPC's graphic isn't published yet.
    /// Only a 404 waits; other failures (null = no HTTP response) go straight to the fallback map.
    /// </summary>
    internal static bool ShouldWaitForImage(
        HttpStatusCode? status, DateTimeOffset firstSeen, DateTimeOffset now, DateTimeOffset? expires) =>
        status == HttpStatusCode.NotFound
        && now - firstSeen < ImageWaitLimit
        && (expires == null || now < expires.Value);

    private static Polygon ToRawPolygon(List<(double Lat, double Lon)> points)
    {
        var coords = points.Select(p => new Coordinate(p.Lon, p.Lat)).ToList();
        if (!coords[0].Equals2D(coords[^1])) coords.Add(coords[0].Copy());
        return new GeometryFactory().CreatePolygon(coords.ToArray());
    }

    /// <summary>The MCD outline ready for overlap tests (self-crossings repaired).</summary>
    internal static Geometry ToPolygon(List<(double Lat, double Lon)> points) => PolygonGeometry.Repair(ToRawPolygon(points));

    /// <summary>GeoJSON Polygon for the MCD outline (ring closed if needed), or null if it can't be built.</summary>
    internal static string? ToGeoJson(List<(double Lat, double Lon)> polygon)
    {
        try
        {
            return PolygonGeometry.ToGeoJson(ToRawPolygon(polygon));
        }
        catch
        {
            return null;  // the map is optional; never lose the post over it
        }
    }

    internal static NwsAlert BuildAlert(
        string text, int mcdNum, DateTimeOffset issueUtc, DateTimeOffset expireUtc,
        List<(double Lat, double Lon)> polygon, TimeZoneInfo timeZone)
    {
        var areasMatch      = AreasAffectedRegex.Match(text);
        var concerningMatch = ConcerningRegex.Match(text);

        string areas = areasMatch.Success
            ? Collapse(areasMatch.Groups[1].Value)
            : "";
        string concerning = concerningMatch.Success
            ? Collapse(concerningMatch.Groups[1].Value).TrimEnd('.', ' ').Replace("...", ", ")
            : "";
        string productName = $"SPC Mesoscale Discussion {mcdNum}";

        // "UP TO 90 MPH" -> "up to 90 mph"
        var peaks = PeakRegex.Matches(text)
            .GroupBy(m => m.Groups[1].Value.ToUpperInvariant())
            .ToDictionary(g => g.Key, g => g.First().Groups[2].Value.Trim().ToLowerInvariant());

        // The chance of a new watch when SPC gives one; otherwise the topic, which names any watch in effect.
        var watch = WatchProbabilityRegex.Match(text);
        string lead = watch.Success ? $"Watch chance {watch.Groups[1].Value}%"
            : concerning.Length > 0 ? concerning
            : productName;
        string headline = "MCD: " + lead +
            (peaks.TryGetValue("TORNADO INTENSITY", out var tornado) ? $", Peak tornado {tornado}" : "");

        var details = new List<string>();
        if (watch.Success && concerning.Length > 0) details.Add(concerning);
        if (peaks.TryGetValue("WIND GUST", out var wind)) details.Add($"Wind {wind}");
        if (peaks.TryGetValue("HAIL SIZE", out var hail)) details.Add($"Hail {hail}");
        string instruction = string.Join("\n", new[] { string.Join(" | ", details), areas }.Where(s => s.Length > 0));

        string detailsUrl = $"https://www.spc.noaa.gov/products/md/{issueUtc.Year}/md{mcdNum:D4}.html";

        return new NwsAlert
        {
            Id              = $"SPC-MCD-{issueUtc.Year}-{mcdNum}",
            Event           = "SPC Mesoscale Discussion",
            Headline        = headline,
            ProductName     = productName,
            AreaDesc        = areas.Length > 0 ? areas : "Monitored Area",
            Severity        = "Severe",
            Urgency         = "Future",
            Certainty       = "Possible",
            SenderName      = "NOAA Storm Prediction Center",
            Instruction     = instruction,
            Sent            = issueUtc,
            Expires         = expireUtc,
            MapImageUrl     = $"https://www.spc.noaa.gov/products/md/{issueUtc.Year}/mcd{mcdNum:D4}.png",
            // Drawn by MapService's Mapbox fallback when SPC's own graphic is unavailable.
            GeometryJson    = ToGeoJson(polygon),
            DetailsUrl      = detailsUrl,
            IsSpcMcd        = true,
            DisplayTimeZone = timeZone,
        };
    }

    private static string Collapse(string s) =>
        Regex.Replace(s.Trim(), @"\s+", " ");
}
