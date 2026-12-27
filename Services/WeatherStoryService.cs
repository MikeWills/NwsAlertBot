using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Posts the "Weather Story" graphics a local NWS office publishes on its weather.gov/{office}/weatherstory
/// page: a forecaster-made image plus a short caption, one per tab. Backed by the office's public
/// feed https://www.weather.gov/source/{office}/wxstory/wxstory.xml — no API key.
///
/// The feed keeps expired entries, so "current" means StartTime &lt;= now &lt; EndTime (Unix seconds,
/// UTC). An entry's image file is overwritten in place when its slot is reused, so the dedup key is
/// graphicNumber + StartTime (a new issuance in the same slot gets a new StartTime) rather than the
/// image URL. Each current story becomes one synthetic NwsAlert whose graphic is carried in
/// MapImageUrl so the orchestrator's normal image download/attach path handles it.
///
/// The feed's root element is a bare &lt;xml version="1.0"&gt; (not an XML declaration); it parses fine as an
/// ordinary element, but don't "fix" it by swapping in a stricter parser.
/// </summary>
public class WeatherStoryService
{
    private readonly HttpClient _http;
    private readonly WeatherStorySettings _settings;
    private readonly LocationSettings _location;
    private readonly NwsZoneService _zones;
    private readonly ILogger<WeatherStoryService> _logger;
    private readonly TimeZoneInfo _timeZone;

    private List<string>? _offices;
    private DateTimeOffset _lastCheckedUtc = DateTimeOffset.MinValue;

    // Last successful body + Last-Modified per office, so a 304 can be re-evaluated against "now"
    // (a story whose StartTime is still in the future when first fetched becomes current later).
    private readonly Dictionary<string, (DateTimeOffset? LastModified, string Body)> _cache = new();

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>One graphic/caption tab from the feed.</summary>
    internal record WeatherStory(int GraphicNumber, long StartTime, long EndTime, int Order,
        string Title, string Description, string ImageUrl)
    {
        public DateTimeOffset StartsUtc => DateTimeOffset.FromUnixTimeSeconds(StartTime);
        public DateTimeOffset EndsUtc => DateTimeOffset.FromUnixTimeSeconds(EndTime);
    }

    internal record WeatherStoryFeed(string? OfficeName, List<WeatherStory> Stories);

    public bool IsEnabled => _settings.Enabled;
    public IReadOnlyList<string> Platforms => _settings.Platforms;

    public WeatherStoryService(HttpClient http, WeatherStorySettings settings, LocationSettings location,
        NwsZoneService zones, ILogger<WeatherStoryService> logger)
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
            catch { logger.LogWarning("WeatherStory: Unknown TimeZone \"{Id}\"; falling back to America/Chicago.", id); }
        }
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"); }
        catch
        {
            logger.LogWarning("WeatherStory: Could not load America/Chicago as fallback timezone; using UTC.");
            return TimeZoneInfo.Utc;
        }
    }

    /// <summary>
    /// Returns one synthetic alert per current story across the monitored office(s). No HTTP calls
    /// if CheckIntervalSeconds hasn't elapsed. Dedup is by alert.Id in AlertTrackerService.
    /// </summary>
    public async Task<List<NwsAlert>> GetWeatherStoryAlertsAsync()
    {
        if (!_settings.Enabled) return new();

        if (DateTimeOffset.UtcNow - _lastCheckedUtc < TimeSpan.FromSeconds(_settings.CheckIntervalSeconds))
            return new();
        _lastCheckedUtc = DateTimeOffset.UtcNow;

        var offices = await EnsureOfficesResolvedAsync();
        if (offices.Count == 0)
        {
            _logger.LogWarning("WeatherStory: No offices resolved from Location.Zones/Location.Counties. Skipping check.");
            return new();
        }

        var results = await Task.WhenAll(offices.Select(FetchOfficeAsync));
        return results.SelectMany(r => r).ToList();
    }

    private async Task<List<string>> EnsureOfficesResolvedAsync()
    {
        if (_offices != null) return _offices;

        var offices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in _location.Zones.Concat(_location.Counties))
        {
            var info = await _zones.GetZoneInfoAsync(code);
            if (info?.Cwa == null)
            {
                _logger.LogWarning("WeatherStory: Could not resolve WFO for {Code}; skipping.", code);
                continue;
            }
            offices.Add(info.Cwa);
        }

        _offices = offices.ToList();
        if (_offices.Count > 0)
            _logger.LogInformation("WeatherStory: Resolved {Count} office(s): {Offices}.", _offices.Count, string.Join(", ", _offices));
        else
            _logger.LogWarning("WeatherStory: No offices resolved. Zones and Counties must be configured; State-only config is not supported.");

        return _offices;
    }

    private async Task<List<NwsAlert>> FetchOfficeAsync(string office)
    {
        try
        {
            string url = $"https://www.weather.gov/source/{office.ToLowerInvariant()}/wxstory/wxstory.xml";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (_cache.TryGetValue(office, out var cached) && cached.LastModified.HasValue)
                request.Headers.IfModifiedSince = cached.LastModified;

            using var response = await _http.SendAsync(request);

            string body;
            if (response.StatusCode == HttpStatusCode.NotModified && _cache.TryGetValue(office, out var again))
            {
                body = again.Body;
            }
            else if (response.IsSuccessStatusCode)
            {
                body = await response.Content.ReadAsStringAsync();
                _cache[office] = (response.Content.Headers.LastModified, body);
            }
            else
            {
                _logger.LogWarning("WeatherStory: {Office} feed returned {Status}.", office, response.StatusCode);
                return new();
            }

            var feed = ParseFeed(body, DateTimeOffset.UtcNow);
            return feed.Stories.Select(s => BuildAlert(office, feed.OfficeName, s, _timeZone)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WeatherStory: Failed to fetch feed for {Office}.", office);
            return new();
        }
    }

    /// <summary>
    /// Parses a wxstory.xml body and returns the stories that are current at <paramref name="now"/>
    /// (StartTime &lt;= now &lt; EndTime), sorted by order. Entries missing a title, image, or times are
    /// skipped. Unparseable input yields an empty result rather than throwing.
    /// </summary>
    internal static WeatherStoryFeed ParseFeed(string xml, DateTimeOffset now)
    {
        var empty = new WeatherStoryFeed(null, new List<WeatherStory>());
        if (string.IsNullOrWhiteSpace(xml)) return empty;

        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return empty; }

        string? officeName = doc.Descendants("production-center").FirstOrDefault()?.Value.Trim();
        if (string.IsNullOrEmpty(officeName)) officeName = null;

        long nowSec = now.ToUnixTimeSeconds();
        var stories = new List<WeatherStory>();

        foreach (var g in doc.Descendants("graphicast"))
        {
            string title = Collapse(g.Element("title")?.Value);
            string image = (g.Element("FullImage")?.Value ?? "").Trim();
            if (title.Length == 0 || image.Length == 0) continue;
            if (!long.TryParse(g.Element("StartTime")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)) continue;
            if (!long.TryParse(g.Element("EndTime")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var end)) continue;
            if (!int.TryParse(g.Element("graphicNumber")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) continue;
            int.TryParse(g.Element("order")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var order);

            if (!(start <= nowSec && nowSec < end)) continue;

            stories.Add(new WeatherStory(number, start, end, order, title, Collapse(g.Element("description")?.Value), image));
        }

        return new WeatherStoryFeed(officeName, stories.OrderBy(s => s.Order).ThenBy(s => s.GraphicNumber).ToList());
    }

    private static string Collapse(string? text)
        => string.IsNullOrWhiteSpace(text) ? "" : Whitespace.Replace(text, " ").Trim();

    /// <summary>
    /// Builds the synthetic alert for one story. The Id (office + slot + StartTime) is the dedup
    /// key: re-issuing a story in the same slot changes StartTime, so it posts again.
    /// </summary>
    internal static NwsAlert BuildAlert(string office, string? officeName, WeatherStory story, TimeZoneInfo timeZone)
    {
        string code = office.ToUpperInvariant();
        return new NwsAlert
        {
            Id              = $"WXSTORY-{code}-{story.GraphicNumber}-{story.StartTime}",
            Event           = "Weather Story",
            Headline        = story.Title,
            Instruction     = story.Description,
            AreaDesc        = officeName ?? code,
            Severity        = "Unknown",
            SenderName      = officeName != null ? $"National Weather Service {officeName}" : "National Weather Service",
            Sent            = story.StartsUtc,
            Expires         = story.EndsUtc,
            MapImageUrl     = story.ImageUrl,
            DetailsUrl      = $"https://www.weather.gov/{office.ToLowerInvariant()}/weatherstory",
            IsWeatherStory  = true,
            DisplayTimeZone = timeZone,
        };
    }
}
