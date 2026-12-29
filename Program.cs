using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Serilog;
using System.Text.Json;
using System.Text.Json.Nodes;
using NwsAlertBot.Config;
using NwsAlertBot.Services;

// ---------------------------------------------------------------
// NWS Alert Social Media + Push Notification Bot
// Built with .NET 8 Console App / Generic Host
// ---------------------------------------------------------------

// A Windows Service's working directory defaults to C:\Windows\System32, not the executable's
// own folder -- and there's no service-creation parameter that can override that. Every relative
// path in this app (appsettings.json, posted_alerts.txt, logs/, etc.) is resolved against the
// process's current directory, so this must run before anything else touches the filesystem.
// Harmless when run interactively or under systemd (WorkingDirectory= already points here).
Directory.SetCurrentDirectory(AppContext.BaseDirectory);

// A typo in any config file stops the bot here with one line per problem, naming the file and
// line, before the sync or the config loader can crash with a stack trace (issue #72). The lines
// also go to the log file, for a Windows Service with no console. --check-config runs only this.
{
    var problems = ConfigCheck.Problems();
    bool checkOnly = args.Contains("--check-config");
    if (problems.Count > 0)
    {
        foreach (var problem in problems) Console.Error.WriteLine(problem);
        Directory.CreateDirectory("logs");
        File.AppendAllLines($"logs/nwsalertbot-{DateTime.Now:yyyyMMdd}.log",
            problems.Select(p => $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} ERR {p}"));
        Environment.ExitCode = 1;
        return;
    }
    if (checkOnly)
    {
        Console.WriteLine("Config: All files are valid.");
        return;
    }
}

LocalConfigSync.RunAll();

// Write a startup separator to both the console and the daily log file so it's
// easy to find where a new run begins when reviewing logs.
{
    var startLine = $"Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
    Console.WriteLine();
    Console.WriteLine("==============================");
    Console.WriteLine(startLine);
    Console.WriteLine();

    Directory.CreateDirectory("logs");
    File.AppendAllText($"logs/nwsalertbot-{DateTime.Now:yyyyMMdd}.log",
        $"\n==============================\n{startLine}\n\n");
}

var host = Host.CreateDefaultBuilder(args)
    // No-op unless actually running under the Windows Service Control Manager (interactive runs,
    // and systemd on Linux, are unaffected) -- required for the process to respond to the SCM's
    // start/stop handshake at all. Without it, Windows kills a service-wrapped console app almost
    // immediately (error 1053). See scripts/setup-service.ps1 for creating the actual service.
    .UseWindowsService()
    .ConfigureAppConfiguration(config =>
    {
        // appsettings, sources and delivery templates, then their .Local.json files (ConfigFiles).
        ConfigFiles.AddAll(config);
    })
    .ConfigureServices((context, services) =>
    {
        var cfg = context.Configuration;

        // Bind all config sections
        var locationSettings  = cfg.GetSection("Location").Get<LocationSettings>()   ?? new LocationSettings();
        var pollingSettings   = cfg.GetSection("Polling").Get<PollingSettings>()     ?? new PollingSettings();
        var nwsSettings       = cfg.GetSection("Nws").Get<NwsSettings>()             ?? new NwsSettings();
        var facebookSettings  = cfg.GetSection("Facebook").Get<FacebookSettings>()   ?? new FacebookSettings();
        var instagramSettings = cfg.GetSection("Instagram").Get<InstagramSettings>() ?? new InstagramSettings();
        var xSettings         = cfg.GetSection("X").Get<XSettings>()                 ?? new XSettings();
        var blueskySettings   = cfg.GetSection("Bluesky").Get<BlueskySettings>()     ?? new BlueskySettings();
        var mastodonSettings  = cfg.GetSection("Mastodon").Get<MastodonSettings>()   ?? new MastodonSettings();
        var pushoverSettings  = cfg.GetSection("Pushover").Get<PushoverSettings>()   ?? new PushoverSettings();
        var twilioSettings    = cfg.GetSection("Twilio").Get<TwilioSettings>()       ?? new TwilioSettings();
        var discordSettings   = cfg.GetSection("Discord").Get<DiscordSettings>()       ?? new DiscordSettings();
        var discordDmSettings = cfg.GetSection("DiscordDm").Get<DiscordDmSettings>() ?? new DiscordDmSettings();
        var telegramSettings  = cfg.GetSection("Telegram").Get<TelegramSettings>()   ?? new TelegramSettings();
        var voipMsSettings    = cfg.GetSection("VoipMs").Get<VoipMsSettings>()       ?? new VoipMsSettings();
        var mapSettings       = cfg.GetSection("Map").Get<MapSettings>()             ?? new MapSettings();
        var spcSettings       = cfg.GetSection("Spc").Get<SpcSettings>()             ?? new SpcSettings();
        var spcMcdSettings    = cfg.GetSection("SpcMcd").Get<SpcMcdSettings>()       ?? new SpcMcdSettings();
        var hwoSettings       = cfg.GetSection("Hwo").Get<HwoSettings>()             ?? new HwoSettings();
        var eroSettings       = cfg.GetSection("Ero").Get<EroSettings>()             ?? new EroSettings();
        var pwpfSettings      = cfg.GetSection("Pwpf").Get<PwpfSettings>()           ?? new PwpfSettings();
        var wssiSettings      = cfg.GetSection("Wssi").Get<WssiSettings>()           ?? new WssiSettings();
        var weatherStorySettings = cfg.GetSection("WeatherStory").Get<WeatherStorySettings>() ?? new WeatherStorySettings();
        var cpcSettings       = cfg.GetSection("Cpc").Get<CpcSettings>()             ?? new CpcSettings();
        var updateSettings    = cfg.GetSection("Update").Get<UpdateSettings>()       ?? new UpdateSettings();

        var historySettings   = cfg.GetSection("History").Get<HistorySettings>()     ?? new HistorySettings();

        // Register settings as singletons
        services.AddSingleton(historySettings);
        services.AddSingleton(locationSettings);
        services.AddSingleton(pollingSettings);
        services.AddSingleton(nwsSettings);
        services.AddSingleton(facebookSettings);
        services.AddSingleton(instagramSettings);
        services.AddSingleton(xSettings);
        services.AddSingleton(blueskySettings);
        services.AddSingleton(mastodonSettings);
        services.AddSingleton(pushoverSettings);
        services.AddSingleton(twilioSettings);
        services.AddSingleton(discordSettings);
        services.AddSingleton(discordDmSettings);
        services.AddSingleton(telegramSettings);
        services.AddSingleton(voipMsSettings);
        services.AddSingleton(mapSettings);
        services.AddSingleton(spcSettings);
        services.AddSingleton(spcMcdSettings);
        services.AddSingleton(hwoSettings);
        services.AddSingleton(eroSettings);
        services.AddSingleton(pwpfSettings);
        services.AddSingleton(wssiSettings);
        services.AddSingleton(weatherStorySettings);
        services.AddSingleton(cpcSettings);
        services.AddSingleton(updateSettings);

        // HttpClients — each service gets its own typed client.
        // The read-only weather/mapping feeds (NWS, SPC, HWO, WPC ERO/PWPF/WSSI, CPC, IEM, Mapbox) get a
        // standard resilience handler (retry + circuit breaker + timeouts) since they're all
        // idempotent GETs against occasionally-flaky government/free-tier APIs polled every few
        // minutes anyway — a transient failure just means waiting for the next poll otherwise.
        // Deliberately NOT applied to platform-posting clients: X's OAuth1.0a signature includes
        // a per-request timestamp/nonce (retrying an identical signed request looks like a replay),
        // and Bluesky already has its own hand-rolled 401-reauth retry (CLAUDE.md says don't touch).
        services.AddHttpClient<NwsAlertService>(client =>
        {
            // NWS API requires a descriptive User-Agent with contact info
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
            client.DefaultRequestHeaders.Add("Accept", "application/geo+json");
        }).AddStandardResilienceHandler();

        services.AddHttpClient<FacebookService>();
        services.AddHttpClient<InstagramService>();
        services.AddHttpClient<XService>();
        services.AddHttpClient<BlueskyService>();
        services.AddHttpClient<MastodonService>();
        services.AddHttpClient<PushoverService>();
        services.AddHttpClient<TwilioService>();
        services.AddHttpClient<DiscordService>();
        services.AddHttpClient<DiscordDmService>();
        services.AddHttpClient<TelegramService>();
        services.AddHttpClient<VoipMsService>();
        services.AddHttpClient<NwsZoneService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
            client.DefaultRequestHeaders.Add("Accept", "application/geo+json");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<SpcOutlookService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
            client.DefaultRequestHeaders.Add("Accept", "application/geo+json");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<SpcMcdService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
            client.DefaultRequestHeaders.Add("Accept", "application/geo+json");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<HwoService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
            client.DefaultRequestHeaders.Add("Accept", "application/geo+json");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<WpcEroService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
            client.DefaultRequestHeaders.Add("Accept", "application/geo+json");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<WpcPwpfService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<WpcWssiService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<WeatherStoryService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
        }).AddStandardResilienceHandler();
        services.AddHttpClient<CpcHazardsService>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
        }).AddStandardResilienceHandler();

        // Named client for MapService's read-only IEM pre-flight checks (ResolveIemPhenomenaAsync,
        // VerifyIemSpsAsync), which currently go through IHttpClientFactory.CreateClient() with no
        // name and no existing retry logic.
        services.AddHttpClient("WeatherImagery").AddStandardResilienceHandler();

        // SocialMediaOrchestrator's map image download previously hand-rolled its own retry loop
        // (TryDownloadAsync). Replaced with named clients so the retry policy lives in one place,
        // consistent with every other read-only feed above, instead of a bespoke for-loop. Primary
        // (IEM) gets the standard resilience handler like everything else; the Mapbox fallback
        // deliberately doesn't (it's already the last resort, so there's nothing further to fall
        // back to if a retry also fails).
        // weather.gov (Weather Story graphics) returns 403 to requests with no User-Agent, so this
        // client must send one like every other weather client.
        services.AddHttpClient("WeatherImageryPrimary", client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "NwsAlertBot/1.0 (contact@yourorg.com)");
        }).AddStandardResilienceHandler();
        services.AddHttpClient("WeatherImageryFallback");

        // GitHub Releases API check for UpdateCheckService — read-only, occasional, benefits
        // from the same retry/circuit-breaker handling as the weather feeds above.
        services.AddHttpClient<UpdateCheckService>().AddStandardResilienceHandler();

        // Core services
        services.AddSingleton<AlertTrackerService>();
        services.AddSingleton<AlertHistoryService>();
        services.AddSingleton<MapService>();
        services.AddSingleton<StartupConfirmationService>();
        services.AddSingleton<SocialMediaOrchestrator>();
        services.AddSingleton<ImageSmokeTestService>();

        // Background polling loop
        services.AddHostedService<AlertPollingService>();
    })
    .UseSerilog((_, _, config) => config
        .MinimumLevel.Information()
        // Suppress noisy framework namespaces
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System",    Serilog.Events.LogEventLevel.Warning)
        // Polly logs every request at Information, even ones that worked first time. Retries and
        // failures it logs at Warning or above, so those still show.
        .MinimumLevel.Override("Polly",     Serilog.Events.LogEventLevel.Warning)
        // Suppress HttpClient request-URL logs that would expose API tokens in log files
        .MinimumLevel.Override("System.Net.Http.HttpClient.TelegramService", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System.Net.Http.HttpClient.BlueskyService",  Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System.Net.Http.HttpClient.XService",        Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System.Net.Http.HttpClient.MastodonService", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System.Net.Http.HttpClient.VoipMsService",   Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
        .WriteTo.File(
            path: "logs/nwsalertbot-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"))
    .Build();

// Dev tool: posts a synthetic alert with a test image to every enabled image-capable platform,
// then exits without starting the live polling loop. See ImageSmokeTestService for details.
if (args.Contains("--smoke-test-image"))
{
    await host.Services.GetRequiredService<ImageSmokeTestService>().RunAsync();
    return;
}

await host.RunAsync();


// ---------------------------------------------------------------
// Local config sync — runs once at startup before the host is built.
// Compares each .Local.json file against its template (ConfigFiles.Pairs) and adds
// any missing keys (within sections that already exist in local) with
// conservative defaults: booleans → false, strings → "", numbers keep
// the base default. Top-level sections absent from local are skipped
// so unconfigured platforms don't get empty blocks injected.
// ---------------------------------------------------------------
static class LocalConfigSync
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    // Must match the leniency of the Microsoft.Extensions.Configuration.Json provider used by
    // AddJsonFile() (which tolerates "//" comments) — JsonNode.Parse's default options do NOT
    // allow comments and throw JsonReaderException on the very first "//" line, crashing the
    // process with SIGABRT before the host even builds.
    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <param name="addSections">
    /// Whether to add whole missing sections, switched off. Only for appsettings.Local.json:
    /// sources.Local.json and delivery.Local.json load after it, so a switched-off section added
    /// to them would override one that is still set up in appsettings.Local.json.
    /// </param>
    /// <param name="skipSections">Top-level sections never to add, matched ignoring case.</param>
    public static void Run(string basePath = "appsettings.json", string localPath = "appsettings.Local.json",
        bool addSections = true, IReadOnlySet<string>? skipSections = null)
    {
        if (!File.Exists(localPath) || !File.Exists(basePath)) return;

        var localRoot = JsonNode.Parse(File.ReadAllText(localPath), documentOptions: ParseOptions);
        var baseRoot  = JsonNode.Parse(File.ReadAllText(basePath), documentOptions: ParseOptions);

        if (localRoot is not JsonObject localObj || baseRoot is not JsonObject baseObj) return;

        var added = new List<string>();
        Merge(localObj, baseObj, path: "", added, addSections, skipSections);

        if (added.Count == 0) return;

        File.WriteAllText(localPath, localRoot.ToJsonString(WriteOptions));
        Console.WriteLine($"[Config] Added {added.Count} missing setting(s) to {localPath}: {string.Join(", ", added)}");
    }

    /// <summary>
    /// Syncs every local file with its template (ConfigFiles.Pairs). Only appsettings.Local.json
    /// gets whole missing sections, and never one already in sources.Local.json or
    /// delivery.Local.json: a self-updated install keeps its old full appsettings.json, so after a
    /// split it would otherwise get a disabled copy of every moved section back.
    /// </summary>
    public static void RunAll(string? directory = null)
    {
        string At(string file) => directory == null ? file : Path.Combine(directory, file);

        var inNewFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, local) in ConfigFiles.Pairs.Where(p => p.Local != "appsettings.Local.json"))
            inNewFiles.UnionWith(TopLevelSections(At(local)));

        foreach (var (template, local) in ConfigFiles.Pairs)
        {
            bool isOldFile = local == "appsettings.Local.json";
            Run(At(template), At(local), addSections: isOldFile, skipSections: isOldFile ? inNewFiles : null);
        }
    }

    private static IEnumerable<string> TopLevelSections(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return JsonNode.Parse(File.ReadAllText(path), documentOptions: ParseOptions) is JsonObject obj
                ? obj.Select(p => p.Key).ToList()
                : [];
        }
        catch (JsonException)
        {
            return []; // The config loader reports a broken file itself.
        }
    }

    // Recursively copies keys present in source but absent from local.
    // Missing top-level sections that have an Enabled field are injected as disabled.
    // Sections without Enabled (e.g. Nws) are skipped at the top level.
    // New nested keys (e.g. IncludeSpcMcd added to an existing platform section) preserve
    // their base-config default value so feature flags that default to true stay enabled.
    private static void Merge(JsonObject local, JsonObject source, string path, List<string> added, bool addSections,
        IReadOnlySet<string>? skipSections = null)
    {
        foreach (var (key, sourceValue) in source)
        {
            string fullKey = path.Length > 0 ? $"{path}.{key}" : key;

            if (local.ContainsKey(key))
            {
                if (sourceValue is JsonObject srcChild && local[key] is JsonObject localChild)
                    Merge(localChild, srcChild, fullKey, added, addSections);
            }
            else if (path.Length == 0)
            {
                if (!addSections || skipSections?.Contains(key) == true) continue;
                // Top-level: inject service sections (those with Enabled) as disabled
                if (sourceValue is JsonObject srcSection && srcSection.ContainsKey("Enabled"))
                {
                    local[key] = BuildOffSection(srcSection);
                    added.Add($"{key} (disabled)");
                }
            }
            else
            {
                // New key inside an existing section — preserve the base-config value so
                // feature flags that default to true (e.g. IncludeSpcMcd) stay enabled.
                local[key] = sourceValue?.DeepClone() ?? JsonValue.Create(false)!;
                added.Add(fullKey);
            }
        }
    }

    // Builds a JsonObject from source with all values set to off defaults.
    private static JsonObject BuildOffSection(JsonObject source)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in source)
            obj[key] = value is JsonObject nested ? BuildOffSection(nested) : OffDefault(value);
        return obj;
    }

    // Returns a conservative "off" default for a missing key.
    // Booleans → false, strings → "", numbers keep the base value.
    private static JsonNode OffDefault(JsonNode? node) => node switch
    {
        JsonObject                                     => new JsonObject(),
        JsonArray                                      => new JsonArray(),
        JsonValue v when v.TryGetValue<bool>(out _)   => JsonValue.Create(false)!,
        JsonValue v when v.TryGetValue<string>(out _) => JsonValue.Create("")!,
        JsonValue                                      => node.DeepClone(), // numbers — keep base default
        _                                              => JsonValue.Create(false)!,
    };
}

// ---------------------------------------------------------------
// Background polling service
// ---------------------------------------------------------------
public class AlertPollingService : BackgroundService
{
    private readonly StartupConfirmationService  _confirmation;
    private readonly SocialMediaOrchestrator     _orchestrator;
    private readonly UpdateCheckService          _updateCheck;
    private readonly NwsSettings                 _settings;
    private readonly LocationSettings            _location;
    private readonly PollingSettings             _polling;
    private readonly ILogger<AlertPollingService> _logger;

    // Tracks when the last new alert was posted; null means no alert seen yet this session.
    private DateTime? _lastNewAlertUtc;

    // Tracks the latest expiry time among active Watches, so fast polling covers a Watch's full
    // duration rather than dropping back to idle after ActiveAlertWindowHours — see
    // SocialMediaOrchestrator.RunAsync's remarks for why Watches need this and Warnings don't.
    private DateTimeOffset? _watchActiveUntilUtc;

    public AlertPollingService(
        StartupConfirmationService  confirmation,
        SocialMediaOrchestrator     orchestrator,
        UpdateCheckService          updateCheck,
        NwsSettings                 settings,
        LocationSettings            location,
        PollingSettings             polling,
        ILogger<AlertPollingService> logger)
    {
        _confirmation = confirmation;
        _orchestrator = orchestrator;
        _updateCheck  = updateCheck;
        _settings     = settings;
        _location     = location;
        _polling      = polling;
        _logger       = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string geoFilter = _location.Zones.Count > 0
            ? $"Zones: {string.Join(", ", _location.Zones)}"
            : _location.Counties.Count > 0
                ? $"Counties: {string.Join(", ", _location.Counties)}"
                : string.IsNullOrWhiteSpace(_settings.State) ? "Nationwide" : $"State: {_settings.State}";

        _logger.LogInformation(
            "NWS Alert Bot v{Version} started. Idle poll: {Idle}s | Active poll: {Active}s (window: {Hours}h) | {GeoFilter} | Min severity: {Severity} | Active mode trigger: {ActiveMinSeverity}",
            UpdateCheckService.GetCurrentVersion()?.ToString() ?? "unknown",
            _polling.PollIntervalSeconds, _polling.ActiveAlertPollIntervalSeconds,
            _polling.ActiveAlertWindowHours, geoFilter, _settings.FilterSeverity,
            string.IsNullOrWhiteSpace(_polling.ActiveAlertMinSeverity) ? "any" : _polling.ActiveAlertMinSeverity);

        foreach (var warning in ConfigReport.GlobalWarnings(_settings, _polling))
            _logger.LogWarning("Config: {Warning}", warning);
        _orchestrator.LogConfigurationSummary();

        // Send one-time confirmation to any platform not yet verified
        await _confirmation.RunAsync(stoppingToken);

        // Main polling loop
        while (!stoppingToken.IsCancellationRequested)
        {
            // Self-throttles internally (UpdateSettings.CheckIntervalHours); a no-op when disabled.
            await _updateCheck.CheckForUpdateAsync(stoppingToken);

            var (newAlerts, watchExpiresUtc) = await _orchestrator.RunAsync(stoppingToken);

            if (newAlerts > 0)
            {
                if (_lastNewAlertUtc == null && !_watchActiveUntilUtc.HasValue)
                    _logger.LogInformation("Active storm mode engaged — polling every {Interval}s for {Hours}h.",
                        _polling.ActiveAlertPollIntervalSeconds, _polling.ActiveAlertWindowHours);
                else
                    _logger.LogInformation("Active storm window reset — {Count} new alert(s) posted.", newAlerts);

                _lastNewAlertUtc = DateTime.UtcNow;
            }

            if (watchExpiresUtc.HasValue &&
                (!_watchActiveUntilUtc.HasValue || watchExpiresUtc.Value > _watchActiveUntilUtc.Value))
            {
                _logger.LogInformation("Active Watch in effect — polling every {Interval}s until it expires at {ExpiresUtc:u}.",
                    _polling.ActiveAlertPollIntervalSeconds, watchExpiresUtc.Value);
                _watchActiveUntilUtc = watchExpiresUtc.Value;
            }

            bool inFixedWindow = _lastNewAlertUtc.HasValue &&
                (DateTime.UtcNow - _lastNewAlertUtc.Value).TotalHours < _polling.ActiveAlertWindowHours;
            bool inWatchWindow = _watchActiveUntilUtc.HasValue && DateTimeOffset.UtcNow < _watchActiveUntilUtc.Value;

            int delaySeconds;
            if (inFixedWindow || inWatchWindow)
            {
                delaySeconds = _polling.ActiveAlertPollIntervalSeconds;
            }
            else
            {
                if (_lastNewAlertUtc.HasValue || _watchActiveUntilUtc.HasValue)
                {
                    _logger.LogInformation("Active storm window expired — returning to idle poll interval ({Interval}s).",
                        _polling.PollIntervalSeconds);
                    _lastNewAlertUtc = null;
                    _watchActiveUntilUtc = null;
                }
                delaySeconds = _polling.PollIntervalSeconds;
            }

            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
        }

        _logger.LogInformation("NWS Alert Bot stopped.");
    }
}
