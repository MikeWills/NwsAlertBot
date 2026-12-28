using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Polls NOAA's Climate Prediction Center (CPC) Day 8-14 Hazards Outlook KML files and alerts when a
/// monitored location (centroid of each Location.Zones/Location.Counties entry) is inside a hazard
/// area — an early "start watching this" heads-up, 8-14 days out.
///
/// Each KML Placemark is one hazard area with a Label ("Slight Risk of Heavy Snow") and a date
/// window. The bot compares the set of (label, level, window) tuples covering the monitored
/// locations against the set it saved last time (cpc_state.txt) and posts only on a change: a new
/// tuple (entered, level changed, dates changed), or — if PostWhenDropped — the hazard going to none.
/// AlertTrackerService alone can't do this: it only knows "was this ID posted" (and forgets after 7
/// days), not "was the location in the area last time". See docs/TECHNICAL.md.
/// Data: https://www.cpc.ncep.noaa.gov/products/predictions/threats/threats.php
/// </summary>
public class CpcHazardsService
{
    private readonly HttpClient _http;
    private readonly CpcSettings _settings;
    private readonly LocationSettings _location;
    private readonly NwsZoneService _zones;
    private readonly ILogger<CpcHazardsService> _logger;
    private readonly TimeZoneInfo _timeZone;

    internal const string BaseUrl = "https://www.cpc.ncep.noaa.gov/products/predictions/threats/";
    internal const string DetailsUrl = BaseUrl + "threats.php";
    private const string StateFile = "cpc_state.txt";
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";

    // Hazard key -> KML file. Only the probabilistic (_prob_) files carry areas; the deterministic
    // ones were empty when checked.
    private static readonly Dictionary<string, string> Files = new()
    {
        ["snow"] = "snow_prob_D8_14.kml",
        ["wind"] = "wind_prob_D8_14.kml",
        ["prcp"] = "prcp_prob_D8_14.kml",
        ["temp"] = "temp_prob_D8_14.kml",
        ["heat"] = "excess_heat_prob_D8_14.kml",
    };

    // Hazard key -> map PNG. "prcp" is "precip" in the image name, and heat has no image of its own
    // (the per-hazard URL is a 404), so it uses the combined hazards map.
    private static readonly Dictionary<string, string> Images = new()
    {
        ["snow"] = "snow_probhazards_d8_14_contours.png",
        ["wind"] = "wind_probhazards_d8_14_contours.png",
        ["prcp"] = "precip_probhazards_d8_14_contours.png",
        ["temp"] = "temp_probhazards_d8_14_contours.png",
        ["heat"] = "hazards_d8_14_contours.png",
    };

    /// <summary>One hazard area from the KML: label, level (first word of the label), date window, polygons.</summary>
    internal record CpcArea(string Label, string Level, DateOnly Start, DateOnly End, List<Polygon> Polygons);

    /// <summary>The comparable part of an area. Equality is what change detection keys on.</summary>
    internal record CpcTuple(string Hazard, string Label, string Level, DateOnly Start, DateOnly End);

    internal record CpcChange(List<CpcTuple> Added, bool IsUpdate, bool Dropped);

    private List<(double Lat, double Lon)>? _locations;
    private DateTimeOffset _lastCheckedUtc = DateTimeOffset.MinValue;

    // Last successful body + Last-Modified per hazard file, so an If-Modified-Since 304 is cheap.
    private readonly Dictionary<string, (DateTimeOffset? LastModified, string Body)> _cache = new();

    public CpcHazardsService(HttpClient http, CpcSettings settings, LocationSettings location, NwsZoneService zones, ILogger<CpcHazardsService> logger)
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
            catch { logger.LogWarning("Cpc: Unknown TimeZone \"{Id}\"; falling back to America/Chicago.", id); }
        }

        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"); }
        catch
        {
            logger.LogWarning("Cpc: Could not load America/Chicago as fallback timezone; using UTC.");
            return TimeZoneInfo.Utc;
        }
    }

    public bool IsEnabled => _settings.Enabled;
    public IReadOnlyList<string> Platforms => _settings.Platforms;

    /// <summary>
    /// Returns the synthetic alerts for hazards whose coverage of the monitored locations changed
    /// since the last check. No HTTP calls if CheckIntervalSeconds hasn't elapsed.
    /// </summary>
    public async Task<List<NwsAlert>> GetCpcAlertsAsync()
    {
        if (!_settings.Enabled) return new();

        if (DateTimeOffset.UtcNow - _lastCheckedUtc < TimeSpan.FromSeconds(_settings.CheckIntervalSeconds))
            return new();
        _lastCheckedUtc = DateTimeOffset.UtcNow;

        var locations = await EnsureLocationsResolvedAsync();
        if (locations.Count == 0)
        {
            _logger.LogWarning("Cpc: No monitored locations resolved from Location.Zones/Location.Counties. Skipping CPC check.");
            return new();
        }

        var hazards = ParseHazards(_settings.Hazards, out var unknown);
        foreach (var u in unknown)
            _logger.LogWarning("Cpc: Unknown hazard \"{Hazard}\" in Cpc.Hazards (valid: snow, wind, prcp, temp, heat); ignoring.", u);

        var state = LoadState(StateFile);
        bool stateChanged = false;
        var results = new List<NwsAlert>();
        var points = locations.Select(l => (l.Lon, l.Lat)).ToList();

        foreach (var hazard in hazards)
        {
            var (body, lastModified) = await FetchAsync(hazard);
            if (body == null) continue; // 304 (unchanged) or failure — either way, nothing to compare

            try
            {
                var current = CurrentTuples(hazard, ParseKml(body), points);
                state.TryGetValue(hazard, out var previous);
                previous ??= new();

                var change = Diff(previous, current);
                var stamp = lastModified ?? DateTimeOffset.UtcNow;

                foreach (var tuple in change.Added)
                    results.Add(BuildAlert(tuple, change.IsUpdate, stamp, _timeZone));

                if (change.Dropped && _settings.PostWhenDropped)
                    results.Add(BuildClearAlert(previous[^1], stamp, _timeZone));

                if (!previous.SequenceEqual(current))
                {
                    if (current.Count == 0) state.Remove(hazard); else state[hazard] = current;
                    stateChanged = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cpc: Failed to evaluate {Hazard} hazards.", hazard);
            }
        }

        if (stateChanged && !SaveState(StateFile, state))
            _logger.LogWarning("Cpc: Could not write {File}; a restart may re-post areas that are currently active.", StateFile);
        return results;
    }

    private async Task<List<(double Lat, double Lon)>> EnsureLocationsResolvedAsync()
    {
        if (_locations != null) return _locations;

        var resolved = new List<(double Lat, double Lon)>();
        foreach (var code in _location.Zones.Concat(_location.Counties))
        {
            var info = await _zones.GetZoneInfoAsync(code);
            var centroid = info == null ? null : PolygonGeometry.ComputeCentroid(info.Geometry);
            if (centroid == null)
            {
                _logger.LogWarning("Cpc: Could not resolve a centroid for {Code}; this location will not be monitored.", code);
                continue;
            }
            resolved.Add((centroid.Value.Lat, centroid.Value.Lon));
        }

        _locations = resolved;
        if (resolved.Count > 0)
            _logger.LogInformation("Cpc: Resolved {Count} monitored location(s) for CPC checks.", resolved.Count);
        else
            _logger.LogWarning("Cpc: No zone/county geometries resolved. Zones and Counties must be configured; State-only config is not supported.");
        return resolved;
    }

    /// <summary>Returns the new body and its Last-Modified, or (null, null) on 304/failure.</summary>
    private async Task<(string? Body, DateTimeOffset? LastModified)> FetchAsync(string hazard)
    {
        string file = Files[hazard];
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + file);
            if (_cache.TryGetValue(hazard, out var cached) && cached.LastModified.HasValue)
                request.Headers.IfModifiedSince = cached.LastModified;

            using var response = await _http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.NotModified)
                return (null, null);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Cpc: {File} returned {Status}.", file, response.StatusCode);
                return (null, null);
            }

            string body = await response.Content.ReadAsStringAsync();
            var lastModified = response.Content.Headers.LastModified;
            _cache[hazard] = (lastModified, body);
            return (body, lastModified);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cpc: Failed to fetch {File}.", file);
            return (null, null);
        }
    }

    // ── Pure logic (unit-tested) ──────────────────────────────────────────────

    internal static string? FileName(string hazard) => Files.GetValueOrDefault(hazard);

    internal static string ImageFile(string hazard) => Images[hazard];

    private static readonly string[] AllHazards = { "snow", "wind", "prcp", "temp", "heat" };

    /// <summary>
    /// Splits Cpc.Hazards into known, lower-cased, de-duplicated keys; unknown keys are returned
    /// separately. A blank value means all hazards (matching the other allow-lists); a value with
    /// only unknown keys checks nothing, so a typo never silently widens to everything.
    /// </summary>
    internal static List<string> ParseHazards(string? configured, out List<string> unknown)
    {
        var known = new List<string>();
        unknown = new();
        var entries = (configured ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0) return AllHazards.ToList(); // blank = no filter, like every other allow-list
        foreach (var raw in entries)
        {
            var key = raw.ToLowerInvariant();
            if (!Files.ContainsKey(key)) { unknown.Add(key); continue; }
            if (!known.Contains(key)) known.Add(key);
        }
        return known;
    }

    private static readonly Regex[] FieldPatterns = new[] { "Label", "Start_Date", "End_Date", "Start_Dt2", "End_Dt2" }
        .Select(f => new Regex($@"<td>\s*{f}\s*</td>\s*<td>\s*([^<]*?)\s*</td>", RegexOptions.IgnoreCase | RegexOptions.Compiled))
        .ToArray();

    /// <summary>
    /// Parses a CPC hazards KML. Polygons sit under &lt;MultiGeometry&gt;; attributes are in an HTML
    /// table inside the CDATA description, read with tolerant regexes. A placemark whose primary
    /// dates don't parse is skipped; a real second window (Start_Dt2/End_Dt2, "&lt;Null&gt;" today) is
    /// returned as an extra area over the same polygons. Unparseable input yields an empty list.
    /// </summary>
    internal static List<CpcArea> ParseKml(string kml)
    {
        var areas = new List<CpcArea>();
        if (string.IsNullOrWhiteSpace(kml)) return areas;

        XDocument doc;
        try { doc = XDocument.Parse(kml); }
        catch (XmlException) { return areas; }

        var factory = new GeometryFactory();
        foreach (var placemark in doc.Descendants(Kml + "Placemark"))
        {
            string description = placemark.Element(Kml + "description")?.Value ?? "";
            string Field(int i) => FieldPatterns[i].Match(description) is { Success: true } m ? m.Groups[1].Value : "";

            string label = Field(0);
            if (label.Length == 0) continue;

            var polygons = new List<Polygon>();
            foreach (var polygonEl in placemark.Descendants(Kml + "Polygon"))
            {
                var shell = PolygonGeometry.ParseRing(
                    polygonEl.Element(Kml + "outerBoundaryIs")?.Descendants(Kml + "coordinates").FirstOrDefault()?.Value, factory);
                if (shell == null) continue;

                var holes = polygonEl.Elements(Kml + "innerBoundaryIs")
                    .Select(h => PolygonGeometry.ParseRing(h.Descendants(Kml + "coordinates").FirstOrDefault()?.Value, factory))
                    .Where(h => h != null)
                    .Cast<LinearRing>()
                    .ToArray();
                polygons.Add(factory.CreatePolygon(shell, holes));
            }
            if (polygons.Count == 0) continue;

            string level = label.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

            if (TryParseDate(Field(1), out var start) && TryParseDate(Field(2), out var end))
                areas.Add(new CpcArea(label, level, start, end, polygons));
            if (TryParseDate(Field(3), out var start2) && TryParseDate(Field(4), out var end2))
                areas.Add(new CpcArea(label, level, start2, end2, polygons));
        }

        return areas;
    }

    // CPC writes "1/4/2027"; "M/d" also reads "12/29/2026".
    private static bool TryParseDate(string s, out DateOnly date)
        => DateOnly.TryParseExact(s, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>True if any of the area's polygons covers the point (holes honored).</summary>
    internal static bool Covers(CpcArea area, double lon, double lat)
    {
        foreach (var polygon in area.Polygons)
        {
            try
            {
                if (polygon.Covers(polygon.Factory.CreatePoint(new Coordinate(lon, lat)))) return true;
            }
            catch
            {
                // Malformed ring (self-intersection etc.) — skip rather than fail the whole check.
            }
        }
        return false;
    }

    /// <summary>The distinct tuples of every area covering at least one monitored point, ordered by window.</summary>
    internal static List<CpcTuple> CurrentTuples(string hazard, IEnumerable<CpcArea> areas, IReadOnlyCollection<(double Lon, double Lat)> points)
        => areas.Where(a => points.Any(p => Covers(a, p.Lon, p.Lat)))
            .Select(a => new CpcTuple(hazard, a.Label, a.Level, a.Start, a.End))
            .Distinct()
            .OrderBy(t => t.Start).ThenBy(t => t.End).ThenBy(t => t.Label, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// What changed between the saved and current tuples for one hazard. New tuples are posted
    /// (as an update if the hazard already had something). The hazard going from something to
    /// nothing is a drop. One window ending while another remains is deliberately silent.
    /// </summary>
    internal static CpcChange Diff(IReadOnlyCollection<CpcTuple> previous, IReadOnlyCollection<CpcTuple> current)
    {
        var added = current.Where(c => !previous.Contains(c)).ToList();
        return new CpcChange(added, previous.Count > 0 && added.Count > 0, previous.Count > 0 && current.Count == 0);
    }

    // CPC's own levels are Slight/Moderate/High. Kept deliberately low: this is days out.
    internal static string MapSeverity(string level) => level.ToLowerInvariant() switch
    {
        "high"     => "Severe",
        "moderate" => "Moderate",
        _          => "Minor", // Slight, or an unrecognized level
    };

    // "Slight Risk of Heavy Snow" -> "heavy snow"
    private static string Noun(string label)
    {
        int i = label.IndexOf(" of ", StringComparison.OrdinalIgnoreCase);
        return (i >= 0 ? label[(i + 4)..] : label).Trim().ToLowerInvariant();
    }

    private static string Stamped(DateTimeOffset stamp) => stamp.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);

    internal static NwsAlert BuildAlert(CpcTuple tuple, bool isUpdate, DateTimeOffset stamp, TimeZoneInfo timeZone)
    {
        string window = $"{tuple.Start.ToString("ddd MMM d", CultureInfo.InvariantCulture)} - {tuple.End.ToString("ddd MMM d", CultureInfo.InvariantCulture)}";
        var endOfWindow = TimeZoneInfo.ConvertTimeToUtc(tuple.End.ToDateTime(new TimeOnly(23, 59, 59), DateTimeKind.Unspecified), timeZone);

        return new NwsAlert
        {
            Id              = $"CPC-{tuple.Hazard}-{tuple.Level}-{tuple.Start:yyyyMMdd}-{tuple.End:yyyyMMdd}-{Stamped(stamp)}",
            Event           = "CPC Day 8-14 Hazards Outlook",
            Headline        = $"{tuple.Label}, {window}",
            AreaDesc        = "Monitored Area",
            Severity        = MapSeverity(tuple.Level),
            MessageType     = isUpdate ? "Update" : "",
            SenderName      = "NOAA Climate Prediction Center",
            Instruction     = "This is an early heads-up, 8-14 days out; details will change.\n" +
                              $"For more details: {DetailsUrl}",
            Sent            = stamp,
            Expires         = new DateTimeOffset(endOfWindow, TimeSpan.Zero),
            MapImageUrl     = BaseUrl + ImageFile(tuple.Hazard),
            DetailsUrl      = DetailsUrl,
            IsCpc           = true,
            DisplayTimeZone = timeZone,
        };
    }

    /// <summary>"No longer in the CPC … risk area" — a Cancel carrying the last-seen level's severity so every platform that got the entry also gets the exit.</summary>
    internal static NwsAlert BuildClearAlert(CpcTuple lastSeen, DateTimeOffset stamp, TimeZoneInfo timeZone) => new()
    {
        Id              = $"CPC-{lastSeen.Hazard}-CLEAR-{Stamped(stamp)}",
        Event           = "CPC Day 8-14 Hazards Outlook",
        Headline        = $"No longer in the CPC {Noun(lastSeen.Label)} risk area",
        AreaDesc        = "Monitored Area",
        Severity        = MapSeverity(lastSeen.Level),
        MessageType     = "Cancel",
        SenderName      = "NOAA Climate Prediction Center",
        Instruction     = $"The latest CPC Day 8-14 outlook no longer includes your area.\nFor more details: {DetailsUrl}",
        Sent            = stamp,
        MapImageUrl     = BaseUrl + ImageFile(lastSeen.Hazard),
        DetailsUrl      = DetailsUrl,
        IsCpc           = true,
        DisplayTimeZone = timeZone,
    };

    // ── State file: one line per tuple, "hazard\tlabel\tlevel\tstart\tend" (dates yyyy-MM-dd) ──

    internal static Dictionary<string, List<CpcTuple>> LoadState(string path)
    {
        var state = new Dictionary<string, List<CpcTuple>>();
        try
        {
            if (!File.Exists(path)) return state;
            foreach (var line in File.ReadAllLines(path))
            {
                var p = line.Split('\t');
                if (p.Length != 5) continue;
                if (!DateOnly.TryParseExact(p[3], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) continue;
                if (!DateOnly.TryParseExact(p[4], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)) continue;
                if (!state.TryGetValue(p[0], out var list)) state[p[0]] = list = new();
                list.Add(new CpcTuple(p[0], p[1], p[2], start, end));
            }
        }
        catch
        {
            // Unreadable state just means a fresh start: current areas post once.
        }
        return state;
    }

    internal static bool SaveState(string path, Dictionary<string, List<CpcTuple>> state)
    {
        try
        {
            File.WriteAllLines(path, state.Values.SelectMany(l => l).Select(t =>
                $"{t.Hazard}\t{t.Label}\t{t.Level}\t{t.Start:yyyy-MM-dd}\t{t.End:yyyy-MM-dd}"));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
