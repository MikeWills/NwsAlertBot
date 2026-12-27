using System.Net;
using Microsoft.Extensions.Logging;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Coordinates fetching alerts and posting to all enabled platforms,
/// including social media and push/SMS notification channels.
/// </summary>
public class SocialMediaOrchestrator
{
    private readonly PollingSettings _polling;
    private readonly NwsAlertService _nws;
    private readonly SpcOutlookService _spc;
    private readonly SpcMcdService _spcMcd;
    private readonly HwoService _hwo;
    private readonly WpcEroService _ero;
    private readonly WpcPwpfService _pwpf;
    private readonly WpcWssiService _wssi;
    private readonly WeatherStoryService _weatherStory;
    private readonly CpcHazardsService _cpc;
    private readonly AlertTrackerService _tracker;
    private readonly AlertHistoryService _history;
    private readonly MapService _map;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly FacebookService _facebook;
    private readonly InstagramService _instagram;
    private readonly XService _x;
    private readonly BlueskyService _bluesky;
    private readonly MastodonService _mastodon;
    private readonly PushoverService _pushover;
    private readonly TwilioService _twilio;
    private readonly DiscordService _discord;
    private readonly DiscordDmService _discordDm;
    private readonly TelegramService _telegram;
    private readonly VoipMsService _voipMs;
    private readonly ILogger<SocialMediaOrchestrator> _logger;

    // MCDs waiting for SPC to publish their graphic, keyed by alert ID. In-memory only: a held MCD
    // isn't marked posted, so after a restart SpcMcdService simply finds it again.
    private readonly Dictionary<string, (NwsAlert Alert, DateTimeOffset FirstSeen)> _heldMcds = new();

    // Alerts some platforms failed to deliver; each poll sends them to just those platforms again.
    private readonly DeliveryRetryQueue _retries;

    public SocialMediaOrchestrator(
        PollingSettings polling,
        NwsAlertService nws,
        SpcOutlookService spc,
        SpcMcdService spcMcd,
        HwoService hwo,
        WpcEroService ero,
        WpcPwpfService pwpf,
        WpcWssiService wssi,
        WeatherStoryService weatherStory,
        CpcHazardsService cpc,
        AlertTrackerService tracker,
        AlertHistoryService history,
        MapService map,
        IHttpClientFactory httpClientFactory,
        FacebookService facebook,
        InstagramService instagram,
        XService x,
        BlueskyService bluesky,
        MastodonService mastodon,
        PushoverService pushover,
        TwilioService twilio,
        DiscordService discord,
        DiscordDmService discordDm,
        TelegramService telegram,
        VoipMsService voipMs,
        ILogger<SocialMediaOrchestrator> logger)
    {
        _polling          = polling;
        _nws              = nws;
        _spc              = spc;
        _spcMcd           = spcMcd;
        _hwo              = hwo;
        _ero              = ero;
        _pwpf             = pwpf;
        _wssi             = wssi;
        _weatherStory     = weatherStory;
        _cpc              = cpc;
        _tracker          = tracker;
        _map              = map;
        _httpClientFactory = httpClientFactory;
        _facebook         = facebook;
        _instagram = instagram;
        _x         = x;
        _bluesky   = bluesky;
        _mastodon  = mastodon;
        _pushover  = pushover;
        _twilio    = twilio;
        _discord   = discord;
        _discordDm = discordDm;
        _telegram  = telegram;
        _voipMs    = voipMs;
        _logger    = logger;
        _history   = history;
        _retries   = new DeliveryRetryQueue(logger);
    }

    /// <summary>
    /// Runs one poll cycle. Returns the number of new alerts that qualify as active-storm
    /// triggers (i.e. meet ActiveAlertMinSeverity), plus the latest expiry time among any
    /// storm-triggering *Watch* alerts seen this cycle (null if none). Lower-severity alerts
    /// are still posted but do not count toward triggering accelerated polling.
    ///
    /// Watches get their own expiry-based signal rather than the default fixed-hours window
    /// because they can run far longer than ActiveAlertWindowHours (e.g. an 8h Severe
    /// Thunderstorm Watch vs. a 4h default) — without it, the bot drops back to idle polling
    /// while the Watch is still in effect and can miss its cancellation, which NWS only keeps
    /// in the active-alerts feed for a few minutes after issuance. Warnings and other event
    /// types don't get this treatment; they rely on the default ActiveAlertWindowHours as before.
    /// </summary>
    public async Task<(int StormCount, DateTimeOffset? WatchExpiresUtc)> RunAsync(CancellationToken ct = default)
    {
        await _retries.RetryAsync((alert, only) => PostToAllPlatformsAsync(alert, only));

        _logger.LogInformation("Checking for new NWS alerts...");

        var alerts = await _nws.GetActiveAlertsAsync();

        int newCount = 0;
        int stormCount = 0;
        DateTimeOffset? watchExpiresUtc = null;
        foreach (var alert in alerts)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New {MessageType}: [{Severity}] {Event} — {AreaDesc}",
                alert.MessageType, alert.Severity, alert.Event, alert.AreaDesc);

            alert.MapImageUrl = await _map.GetMapUrlAsync(alert);
            await DownloadMapImageAsync(alert);

            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
            newCount++;

            if (PassesFilter(alert.Severity, _polling.ActiveAlertMinSeverity))
            {
                stormCount++;

                if (alert.Event.Contains("Watch", StringComparison.OrdinalIgnoreCase))
                {
                    var expiry = (alert.Ends ?? alert.Expires)?.ToUniversalTime();
                    if (expiry.HasValue && (!watchExpiresUtc.HasValue || expiry.Value > watchExpiresUtc.Value))
                        watchExpiresUtc = expiry;
                }
            }

            // Brief delay between alerts to avoid rate limit bursts
            if (newCount < alerts.Count)
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        if (newCount == 0)
            _logger.LogInformation("No new alerts to post.");
        else
            _logger.LogInformation("Posted {Count} new alert(s) ({StormCount} storm-triggering).", newCount, stormCount);

        if (_spc.IsEnabled)
            await CheckSpcOutlooksAsync(ct);

        if (_spcMcd.IsEnabled)
            stormCount += await CheckSpcMcdsAsync(ct);

        if (_hwo.IsEnabled)
            await CheckHwoAsync(ct);

        if (_ero.IsEnabled)
            await CheckEroAsync(ct);

        if (_pwpf.IsEnabled)
            await CheckPwpfAsync(ct);

        if (_wssi.IsEnabled)
            await CheckWssiAsync(ct);

        if (_weatherStory.IsEnabled)
            await CheckWeatherStoryAsync(ct);

        if (_cpc.IsEnabled)
            await CheckCpcAsync(ct);

        return (stormCount, watchExpiresUtc);
    }

    private async Task CheckSpcOutlooksAsync(CancellationToken ct)
    {
        var outlookAlerts = await _spc.GetOutlookAlertsAsync();

        foreach (var alert in outlookAlerts)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New SPC outlook: [{Severity}] {Headline}", alert.Severity, alert.Headline);

            await DownloadMapImageAsync(alert);
            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
        }

        // Only after posting: if the bot stops mid-loop, the next start finds these outlooks again.
        if (!ct.IsCancellationRequested) _spc.SaveHistory();
    }

    /// <summary>
    /// Returns the number of new MCDs found (each counts as one storm-triggering event
    /// for expedited polling, since MCDs indicate active or developing severe weather).
    /// An MCD whose SPC graphic isn't published yet is held and retried on later polls (see
    /// <see cref="SpcMcdService.ShouldWaitForImage"/>); it counts when first found, not when
    /// posted, so that the fast poll interval is what drives those retries.
    /// </summary>
    private async Task<int> CheckSpcMcdsAsync(CancellationToken ct)
    {
        var mcdAlerts = await _spcMcd.GetMcdAlertsAsync();
        int count = 0;

        foreach (var alert in mcdAlerts)
        {
            if (_tracker.HasBeenPosted(alert.Id)) continue;
            if (!_heldMcds.TryAdd(alert.Id, (alert, DateTimeOffset.UtcNow))) continue;

            _logger.LogInformation("New SPC MCD: {Event} — {AreaDesc}", alert.Event, alert.AreaDesc);
            count++;
        }

        foreach (var (alert, firstSeen) in _heldMcds.Values.ToList())
        {
            if (ct.IsCancellationRequested) break;

            var (downloaded, status) = await TryDownloadAsync("WeatherImageryPrimary", alert.MapImageUrl!, alert, ct);
            if (!downloaded)
            {
                if (SpcMcdService.ShouldWaitForImage(status, firstSeen, DateTimeOffset.UtcNow, alert.Expires))
                {
                    _logger.LogInformation("SpcMcd: Graphic for {Id} not published yet; retrying next poll.", alert.Id);
                    continue;
                }
                await DownloadFallbackMapAsync(alert, ct);
            }

            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
            _heldMcds.Remove(alert.Id);
        }

        return count;
    }

    /// <summary>
    /// HWO is text-only (no polygon, no map image), so unlike the MCD/outlook checks this
    /// skips DownloadMapImageAsync entirely rather than attempting a pointless Mapbox fallback.
    /// </summary>
    private async Task CheckHwoAsync(CancellationToken ct)
    {
        var hwoAlerts = await _hwo.GetHwoAlertsAsync();

        foreach (var alert in hwoAlerts)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New HWO: {AreaDesc}", alert.AreaDesc);

            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
        }
    }

    private async Task CheckEroAsync(CancellationToken ct)
    {
        var eroAlerts = await _ero.GetEroAlertsAsync();

        foreach (var alert in eroAlerts)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New WPC ERO: [{Severity}] {Event} — {AreaDesc}",
                alert.Severity, alert.Event, alert.AreaDesc);

            await DownloadMapImageAsync(alert);
            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
        }
    }

    private async Task CheckPwpfAsync(CancellationToken ct)
    {
        var pwpfAlerts = await _pwpf.GetPwpfAlertsAsync();

        foreach (var alert in pwpfAlerts)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New WPC PWPF: [{Severity}] {Event} — {Headline}",
                alert.Severity, alert.Event, alert.Headline);

            await DownloadMapImageAsync(alert);
            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
        }
    }

    private async Task CheckWssiAsync(CancellationToken ct)
    {
        var wssiAlerts = await _wssi.GetWssiAlertsAsync();

        foreach (var alert in wssiAlerts)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New WPC WSSI: [{Severity}] {Headline}", alert.Severity, alert.Headline);

            await DownloadMapImageAsync(alert);
            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
        }
    }

    private async Task CheckWeatherStoryAsync(CancellationToken ct)
    {
        var stories = await _weatherStory.GetWeatherStoryAlertsAsync();

        foreach (var alert in stories)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New Weather Story: {Headline}", alert.Headline);

            await DownloadMapImageAsync(alert, ct);
            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
        }
    }

    private async Task CheckCpcAsync(CancellationToken ct)
    {
        var cpcAlerts = await _cpc.GetCpcAlertsAsync();

        foreach (var alert in cpcAlerts)
        {
            if (ct.IsCancellationRequested) break;
            if (_tracker.HasBeenPosted(alert.Id)) continue;

            _logger.LogInformation("New CPC Day 8-14 hazard: [{Severity}] {Headline}", alert.Severity, alert.Headline);

            await DownloadMapImageAsync(alert, ct);
            await PostToAllPlatformsAsync(alert);
            _tracker.MarkPosted(alert.Id);
        }
    }

    /// <summary>
    /// Logs which feeds and platforms are on and what each platform accepts, plus a warning for
    /// anything that can never work (typo'd MinSeverity, an enabled feed no platform includes).
    /// Called once at startup so a misconfiguration shows up in the log instead of as silence.
    /// </summary>
    public void LogConfigurationSummary()
    {
        var platforms = new[]
        {
            new PlatformInfo("Facebook",  _facebook.IsEnabled,  _facebook.Filter),
            new PlatformInfo("Instagram", _instagram.IsEnabled, _instagram.Filter),
            new PlatformInfo("X",         _x.IsEnabled,         _x.Filter),
            new PlatformInfo("Bluesky",   _bluesky.IsEnabled,   _bluesky.Filter),
            new PlatformInfo("Mastodon",  _mastodon.IsEnabled,  _mastodon.Filter),
            new PlatformInfo("Pushover",  _pushover.IsEnabled,  _pushover.Filter),
            new PlatformInfo("Twilio",    _twilio.IsEnabled,    _twilio.Filter),
            new PlatformInfo("Discord",   _discord.IsEnabled,   _discord.Filter),
            new PlatformInfo("DiscordDm", _discordDm.IsEnabled, _discordDm.Filter),
            new PlatformInfo("Telegram",  _telegram.IsEnabled,  _telegram.Filter),
            new PlatformInfo("VoipMs",    _voipMs.IsEnabled,    _voipMs.Filter),
        };
        // Names match the per-platform Include* flag (IncludeSpcOutlooks, IncludeCpc, ...).
        var feeds = new[]
        {
            new FeedInfo("SpcOutlooks",  _spc.IsEnabled,          f => f.IncludeSpcOutlooks),
            new FeedInfo("SpcMcd",       _spcMcd.IsEnabled,       f => f.IncludeSpcMcd),
            new FeedInfo("Hwo",          _hwo.IsEnabled,          f => f.IncludeHwo),
            new FeedInfo("Ero",          _ero.IsEnabled,          f => f.IncludeEro),
            new FeedInfo("Pwpf",         _pwpf.IsEnabled,         f => f.IncludePwpf),
            new FeedInfo("Wssi",         _wssi.IsEnabled,         f => f.IncludeWssi),
            new FeedInfo("WeatherStory", _weatherStory.IsEnabled, f => f.IncludeWeatherStory),
            new FeedInfo("Cpc",          _cpc.IsEnabled,          f => f.IncludeCpc),
        };

        foreach (var line in ConfigReport.Summary(feeds, platforms))
            _logger.LogInformation("Config: {Line}", line);
        foreach (var warning in platforms.SelectMany(ConfigReport.PlatformWarnings)
                     .Concat(ConfigReport.FeedWarnings(feeds, platforms))
                     .Concat(_spc.ConfigWarnings)
                     .Concat(_spcMcd.ConfigWarnings)
                     .Concat(_discord.ConfigWarnings))
            _logger.LogWarning("Config: {Warning}", warning);
    }

    /// <summary>
    /// Posts to every enabled platform whose filter accepts the alert, or with <paramref name="only"/> to
    /// just those platforms (a retry). Platforms that failed are queued to try again on the next poll.
    /// Returns the platforms that failed.
    /// </summary>
    private async Task<IReadOnlyCollection<string>> PostToAllPlatformsAsync(NwsAlert alert, IReadOnlySet<string>? only = null)
    {
        bool retry = only != null;
        var all = new (string Name, bool Enabled, IPlatformFilterSettings Filter, Func<Task<bool>> Action)[]
        {
            ("Facebook",  _facebook.IsEnabled,  _facebook.Filter,  () => _facebook.PostAlertAsync(alert)),
            ("Instagram", _instagram.IsEnabled, _instagram.Filter, () => _instagram.PostAlertAsync(alert)),
            ("X",         _x.IsEnabled,         _x.Filter,         () => _x.PostAlertAsync(alert)),
            ("Bluesky",   _bluesky.IsEnabled,   _bluesky.Filter,   () => _bluesky.PostAlertAsync(alert)),
            ("Mastodon",  _mastodon.IsEnabled,  _mastodon.Filter,  () => _mastodon.PostAlertAsync(alert)),
            ("Pushover",  _pushover.IsEnabled,  _pushover.Filter,  () => _pushover.SendAlertAsync(alert)),
            ("Twilio",    _twilio.IsEnabled,    _twilio.Filter,    () => _twilio.SendAlertAsync(alert)),
            ("Discord",   _discord.IsEnabled,   _discord.Filter,   () => _discord.PostAlertAsync(alert)),
            ("DiscordDm", _discordDm.IsEnabled, _discordDm.Filter, () => _discordDm.PostAlertAsync(alert)),
            ("Telegram",  _telegram.IsEnabled,  _telegram.Filter,  () => _telegram.SendAlertAsync(alert)),
            ("VoipMs",    _voipMs.IsEnabled,    _voipMs.Filter,    () => _voipMs.SendAlertAsync(alert)),
        };

        if (retry)
            all = all.Where(p => only!.Contains(p.Name)).ToArray();

        var filtered = all
            .Where(p => p.Enabled && (
                (alert.IsSpcOutlook && !p.Filter.IncludeSpcOutlooks) ||
                (alert.IsSpcMcd && !p.Filter.IncludeSpcMcd) ||
                (alert.IsHwo && !p.Filter.IncludeHwo) ||
                (alert.IsEro && !p.Filter.IncludeEro) ||
                (alert.IsPwpf && !p.Filter.IncludePwpf) ||
                (alert.IsWssi && !p.Filter.IncludeWssi) ||
                (alert.IsWeatherStory && !p.Filter.IncludeWeatherStory) ||
                (alert.IsCpc && !p.Filter.IncludeCpc) ||
                !PassesFilter(alert.Severity, p.Filter.MinSeverity) ||
                !PassesFilter(alert.Event, p.Filter.EventTypes)))
            .Select(p => p.Name)
            .ToList();
        if (filtered.Count > 0 && !retry)
            _logger.LogInformation("{Platforms}: Skipped [{Severity}] {Event} — platform filter.",
                string.Join(", ", filtered), alert.Severity, alert.Event);

        var tasks = all
            .Where(p => p.Enabled &&
                !(alert.IsSpcOutlook && !p.Filter.IncludeSpcOutlooks) &&
                !(alert.IsSpcMcd && !p.Filter.IncludeSpcMcd) &&
                !(alert.IsHwo && !p.Filter.IncludeHwo) &&
                !(alert.IsEro && !p.Filter.IncludeEro) &&
                !(alert.IsPwpf && !p.Filter.IncludePwpf) &&
                !(alert.IsWssi && !p.Filter.IncludeWssi) &&
                !(alert.IsWeatherStory && !p.Filter.IncludeWeatherStory) &&
                !(alert.IsCpc && !p.Filter.IncludeCpc) &&
                PassesFilter(alert.Severity, p.Filter.MinSeverity) &&
                PassesFilter(alert.Event, p.Filter.EventTypes))
            .Select(async p => (p.Name, Ok: await WrapPost(p.Name, p.Action)))
            .ToArray();

        var failed = (await Task.WhenAll(tasks)).Where(r => !r.Ok).Select(r => r.Name).ToList();
        if (retry) return failed;

        _retries.Add(alert, failed);
        // Last, so saving never delays an alert. Saved even when every platform's filter skipped it.
        _history.Record(alert);
        return failed;
    }

    private async Task DownloadMapImageAsync(NwsAlert alert, CancellationToken ct = default)
    {
        // If a primary URL is set, try it first ("WeatherImageryPrimary" retries transient
        // failures — IEM may take a few seconds to index a new event).
        if (!string.IsNullOrEmpty(alert.MapImageUrl) &&
            (await TryDownloadAsync("WeatherImageryPrimary", alert.MapImageUrl, alert, ct)).Success)
            return;

        // A Weather Story graphic is the story itself — a generic Mapbox map under a forecaster's
        // caption would be misleading, so post text-only if the graphic can't be downloaded.
        if (alert.IsWeatherStory)
        {
            _logger.LogWarning("WeatherStory: Graphic unavailable for \"{Headline}\"; posting without image.", alert.Headline);
            return;
        }

        await DownloadFallbackMapAsync(alert, ct);
    }

    private async Task DownloadFallbackMapAsync(NwsAlert alert, CancellationToken ct)
    {
        // Fall back to Mapbox when the primary URL is absent or its download fails. No retry here
        // ("WeatherImageryFallback") — this is already the last resort.
        var mapboxUrl = await _map.GetMapboxFallbackUrlAsync(alert);
        if (mapboxUrl != null)
        {
            _logger.LogInformation("Map: Primary image unavailable; trying Mapbox fallback for {Event}.", alert.Event);
            if ((await TryDownloadAsync("WeatherImageryFallback", mapboxUrl, alert, ct)).Success)
                return;
        }

        _logger.LogWarning("Map: Image unavailable for {Event}; platforms will post without image.", alert.Event);
    }

    /// <summary>Status is the HTTP error code, or null when there was none (success, timeout, connection failure).</summary>
    private async Task<(bool Success, HttpStatusCode? Status)> TryDownloadAsync(string clientName, string url, NwsAlert alert, CancellationToken ct)
    {
        try
        {
            alert.MapImageBytes = await _httpClientFactory.CreateClient(clientName).GetByteArrayAsync(url, ct);
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Map: Download failed for {Event} — {Error}.", alert.Event, ex.Message);
            return (false, (ex as HttpRequestException)?.StatusCode);
        }
    }

    private static bool PassesFilter(string? value, string? allowList)
    {
        if (string.IsNullOrWhiteSpace(allowList)) return true;
        return allowList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(s => s.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> WrapPost(string platform, Func<Task<bool>> action)
    {
        try
        {
            var success = await action();
            if (!success)
                _logger.LogWarning("{Platform}: Delivery was not successful (see above for details).", platform);
            return success;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Platform}: Unhandled exception.", platform);
            return false;
        }
    }
}
