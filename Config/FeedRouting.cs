using NwsAlertBot.Models;

namespace NwsAlertBot.Config;

/// <summary>
/// Decides which platforms get an alert. A feed's own Platforms list wins when set; when blank, each
/// platform's Include* flag decides, so configs written before Platforms existed keep working. NWS
/// alerts aren't a feed and go to every enabled platform. Each platform's MinSeverity/EventTypes
/// still apply either way. See docs/TECHNICAL.md "Choosing where each feed goes".
/// </summary>
public static class FeedRouting
{
    /// <summary>The platform names a feed's Platforms list can use.</summary>
    public static readonly string[] PlatformNames =
        { "Bluesky", "Discord", "DiscordDm", "Facebook", "Instagram", "Mastodon", "Telegram", "X", "Pushover", "Twilio", "VoipMs" };

    /// <summary>Whether this feed goes to this platform, before severity and event filters.</summary>
    public static bool SendsTo(FeedInfo feed, PlatformInfo platform) =>
        (feed.Platforms ?? []).Any(n => !string.IsNullOrWhiteSpace(n))
            ? feed.Platforms!.Any(n => n.Trim().Equals(platform.Name, StringComparison.OrdinalIgnoreCase))
            : feed.Included(platform.Filter);

    /// <summary>Whether this platform should post this alert.</summary>
    public static bool Accepts(NwsAlert alert, PlatformInfo platform, IEnumerable<FeedInfo> feeds)
    {
        if (!platform.Enabled) return false;
        var feed = alert.FeedName is { } name ? feeds.FirstOrDefault(f => f.Name == name) : null;
        if (feed != null && !SendsTo(feed, platform)) return false;
        return PassesFilter(alert.Severity, platform.Filter.MinSeverity)
            && PassesFilter(alert.Event, platform.Filter.EventTypes);
    }

    /// <summary>True when the comma-separated allow-list is blank or contains the value (ignoring case).</summary>
    public static bool PassesFilter(string? value, string? allowList)
    {
        if (string.IsNullOrWhiteSpace(allowList)) return true;
        return allowList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(s => s.Equals(value, StringComparison.OrdinalIgnoreCase));
    }
}
