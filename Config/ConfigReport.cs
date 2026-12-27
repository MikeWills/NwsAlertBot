namespace NwsAlertBot.Config;

/// <summary>A delivery platform as the config report sees it.</summary>
public record PlatformInfo(string Name, bool Enabled, IPlatformFilterSettings Filter);

/// <summary>
/// A synthetic-alert feed: its name (matching the platforms' Include* flag and NwsAlert.FeedName), how to
/// read that flag, its own Platforms list (blank = use the flags) and its config section, such as "Spc".
/// </summary>
public record FeedInfo(string Name, bool Enabled, Func<IPlatformFilterSettings, bool> Included,
    IReadOnlyList<string>? Platforms = null, string? Section = null)
{
    public string Setting => (Section ?? Name) + ".Platforms";
}

/// <summary>
/// Pure checks and summaries over the loaded configuration, so a typo or a stranded setting shows
/// up in the startup log instead of as silence. Convention these checks assume: a blank filter
/// list means "no restriction", and a non-blank list that matches nothing silently blocks everything.
/// </summary>
public static class ConfigReport
{
    /// <summary>The severities NWS and the synthetic feeds can produce.</summary>
    public static readonly string[] Severities = { "Minor", "Moderate", "Severe", "Extreme", "Unknown" };

    /// <summary>Entries of a comma-separated severity list that aren't a real severity (trimmed, original case).</summary>
    public static List<string> UnknownSeverities(string? list)
        => (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !Severities.Contains(s, StringComparer.OrdinalIgnoreCase))
            .ToList();

    public static List<string> GlobalWarnings(NwsSettings nws, PollingSettings polling)
    {
        var warnings = new List<string>();
        AddSeverityWarning(warnings, "Nws.FilterSeverity", nws.FilterSeverity);
        AddSeverityWarning(warnings, "Polling.ActiveAlertMinSeverity", polling.ActiveAlertMinSeverity);
        return warnings;
    }

    public static List<string> SpcWarnings(SpcSettings spc)
    {
        var warnings = new List<string>();
        AddChoiceWarning(warnings, "Spc.MinRisk", spc.MinRisk, Services.SpcOutlookHistory.Categories, "no minimum is applied");
        AddChoiceWarning(warnings, "Spc.AreaMatch", spc.AreaMatch, Services.MonitoredLocation.AreaMatchModes, "using Overlap");
        return warnings;
    }

    public static List<string> SpcMcdWarnings(SpcMcdSettings mcd)
    {
        var warnings = new List<string>();
        AddChoiceWarning(warnings, "SpcMcd.AreaMatch", mcd.AreaMatch, Services.MonitoredLocation.AreaMatchModes, "using Overlap");
        return warnings;
    }

    /// <summary>Discord role problems. Never includes a webhook URL: anyone who has one can post with it.</summary>
    public static List<string> DiscordWarnings(DiscordSettings discord)
    {
        var warnings = new List<string>();
        if (!discord.Enabled) return warnings;
        for (int i = 0; i < discord.Servers.Count; i++)
        {
            var server = discord.Servers[i];
            string name = $"Discord.Servers[{i}]";
            if (string.IsNullOrWhiteSpace(server.WebhookUrl))
                warnings.Add($"{name} has no WebhookUrl, so it is skipped.");
            foreach (var (type, ids) in server.Tags)
            {
                if (ids.All(string.IsNullOrWhiteSpace))
                    warnings.Add($"{name}.Tags \"{type}\" has no role IDs, so it mentions nobody. IDs go in a list: [\"123\"].");
                foreach (var id in ids.Where(id => !string.IsNullOrWhiteSpace(id) && !IsDiscordId(id.Trim())))
                    warnings.Add($"{name}.Tags \"{type}\" has \"{id}\", which is not a role ID (digits only); it is never mentioned.");
            }
        }
        return warnings;
    }

    public static bool IsDiscordId(string id) => id.Length > 0 && id.All(char.IsAsciiDigit);

    /// <summary>For a setting that takes one value from a list; blank means the default, so it isn't flagged.</summary>
    private static void AddChoiceWarning(List<string> warnings, string setting, string? value, string[] valid, string effect)
    {
        if (string.IsNullOrWhiteSpace(value) || valid.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase)) return;
        warnings.Add($"{setting} \"{value}\" is unknown (valid: {string.Join(", ", valid)}); {effect}.");
    }

    public static List<string> PlatformWarnings(PlatformInfo platform)
    {
        var warnings = new List<string>();
        if (platform.Enabled)
            AddSeverityWarning(warnings, $"{platform.Name}.MinSeverity", platform.Filter.MinSeverity);
        return warnings;
    }

    /// <summary>An enabled feed that no enabled platform accepts can never post anywhere.</summary>
    public static List<string> FeedWarnings(IEnumerable<FeedInfo> feeds, IEnumerable<PlatformInfo> platforms)
    {
        var enabledPlatforms = platforms.Where(p => p.Enabled).ToList();
        return feeds
            .Where(f => f.Enabled && !enabledPlatforms.Any(p => FeedRouting.SendsTo(f, p)))
            .Select(f => $"{f.Name} feed is enabled but goes to no enabled platform, so it will never post. " +
                         $"List platforms in {f.Setting}, or set Include{f.Name}: true on a platform.")
            .ToList();
    }

    /// <summary>Names in a feed's Platforms list that aren't a platform, or are a platform that is off.</summary>
    public static List<string> FeedPlatformWarnings(IEnumerable<FeedInfo> feeds, IEnumerable<PlatformInfo> platforms)
    {
        var all = platforms.ToList();
        var warnings = new List<string>();
        foreach (var feed in feeds.Where(f => f.Enabled))
        {
            foreach (var name in (feed.Platforms ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()))
            {
                var platform = all.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (platform == null)
                    warnings.Add($"{feed.Setting} has \"{name}\", which is not a platform " +
                                 $"(valid: {string.Join(", ", FeedRouting.PlatformNames)}); it is ignored.");
                else if (!platform.Enabled)
                    warnings.Add($"{feed.Setting} lists {platform.Name}, which is not enabled, so it gets nothing.");
            }
        }
        return warnings;
    }

    public static List<string> Summary(IEnumerable<FeedInfo> feeds, IEnumerable<PlatformInfo> platforms)
    {
        var feedList = feeds.ToList();
        var enabledPlatforms = platforms.Where(p => p.Enabled).ToList();

        var lines = new List<string>
        {
            $"Feeds enabled: {JoinOrNone(feedList.Where(f => f.Enabled).Select(f => f.Name))}",
            $"Platforms enabled: {JoinOrNone(enabledPlatforms.Select(p => p.Name))}",
        };
        foreach (var p in enabledPlatforms)
        {
            var accepts = JoinOrNone(feedList.Where(f => f.Enabled && FeedRouting.SendsTo(f, p)).Select(f => f.Name));
            lines.Add($"{p.Name}: accepts {accepts} | MinSeverity={OrAny(p.Filter.MinSeverity)} | EventTypes={OrAny(p.Filter.EventTypes)}");
        }
        return lines;
    }

    private static void AddSeverityWarning(List<string> warnings, string setting, string? list)
    {
        var unknown = UnknownSeverities(list);
        if (unknown.Count > 0)
            warnings.Add($"{setting} has unknown value(s) {string.Join(", ", unknown.Select(u => $"\"{u}\""))} " +
                         $"(valid: {string.Join(", ", Severities)}); they will never match.");
    }

    private static string JoinOrNone(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count == 0 ? "none" : string.Join(", ", list);
    }

    private static string OrAny(string? value) => string.IsNullOrWhiteSpace(value) ? "any" : value.Trim();
}
