using System.Text;
using Microsoft.Extensions.Configuration;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Tests;

public class FeedRoutingTests
{
    private static PlatformInfo Platform(string name, bool enabled = true, bool cpc = false, string minSeverity = "") =>
        new(name, enabled, new DiscordSettings { Enabled = enabled, IncludeCpc = cpc, MinSeverity = minSeverity });

    private static FeedInfo Cpc(params string[] platforms) =>
        new("Cpc", true, f => f.IncludeCpc, platforms.ToList(), "Cpc");

    private static readonly NwsAlert CpcAlert = new() { IsCpc = true, Severity = "Minor", Event = "CPC Day 8-14 Hazards Outlook" };

    [Fact]
    public void AListedPlatformGetsTheFeedEvenWithItsIncludeFlagOff()
        => Assert.True(FeedRouting.Accepts(CpcAlert, Platform("Telegram"), [Cpc("Telegram")]));

    [Fact]
    public void APlatformNotListedDoesNotGetTheFeedEvenWithItsIncludeFlagOn()
        => Assert.False(FeedRouting.Accepts(CpcAlert, Platform("Facebook", cpc: true), [Cpc("Telegram")]));

    [Fact]
    public void PlatformNamesIgnoreCaseAndSpaces()
        => Assert.True(FeedRouting.Accepts(CpcAlert, Platform("DiscordDm"), [Cpc(" discorddm ")]));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ABlankListFallsBackToTheIncludeFlag(bool includeCpc, bool expected)
        => Assert.Equal(expected, FeedRouting.Accepts(CpcAlert, Platform("Telegram", cpc: includeCpc), [Cpc()]));

    [Fact]
    public void MinSeverityStillApplies()
        => Assert.False(FeedRouting.Accepts(CpcAlert, Platform("Telegram", minSeverity: "Severe"), [Cpc("Telegram")]));

    [Fact]
    public void ADisabledPlatformGetsNothing()
        => Assert.False(FeedRouting.Accepts(CpcAlert, Platform("Telegram", enabled: false), [Cpc("Telegram")]));

    [Fact]
    public void NwsAlertsIgnoreFeedLists()
        => Assert.True(FeedRouting.Accepts(new NwsAlert { Event = "Tornado Warning", Severity = "Extreme" },
            Platform("Facebook"), [Cpc("Telegram")]));

    [Fact]
    public void TheFeedWarningCountsAFeedListedPlatform()
        => Assert.Empty(ConfigReport.FeedWarnings([Cpc("Telegram")], [Platform("Telegram")]));

    [Fact]
    public void TheFeedWarningNamesBothWaysToFixIt()
    {
        var w = Assert.Single(ConfigReport.FeedWarnings([Cpc()], [Platform("Telegram")]));
        Assert.Contains("Cpc.Platforms", w);
        Assert.Contains("IncludeCpc", w);
    }

    [Fact]
    public void AnUnknownPlatformNameIsReported()
    {
        var w = Assert.Single(ConfigReport.FeedPlatformWarnings([Cpc("Telegram", "Telegarm")], [Platform("Telegram")]));
        Assert.Contains("Cpc.Platforms", w);
        Assert.Contains("Telegarm", w);
    }

    [Fact]
    public void AListedPlatformThatIsOffIsReported()
    {
        var w = Assert.Single(ConfigReport.FeedPlatformWarnings([Cpc("Telegram")], [Platform("Telegram", enabled: false)]));
        Assert.Contains("Telegram", w);
        Assert.Contains("not enabled", w);
    }

    [Fact]
    public void ADisabledFeedIsNotChecked()
    {
        var feed = new FeedInfo("Cpc", false, f => f.IncludeCpc, ["Telegarm"], "Cpc");
        Assert.Empty(ConfigReport.FeedPlatformWarnings([feed], [Platform("Telegram")]));
    }

    [Theory]
    [InlineData("""{ "Cpc": { "Platforms": ["Discord", "Telegram"] } }""", 2)]
    [InlineData("""{ "Cpc": { "Platforms": [] } }""", 0)]
    [InlineData("""{ "Cpc": { } }""", 0)]
    public void PlatformsLoadsFromJson(string json, int count)
    {
        var config = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        Assert.Equal(count, (config.GetSection("Cpc").Get<CpcSettings>() ?? new()).Platforms.Count);
    }

    [Fact]
    public void TheSummaryShowsWhatEachPlatformGets()
    {
        var lines = ConfigReport.Summary([Cpc("Telegram")], [Platform("Telegram"), Platform("Facebook", cpc: true)]);
        Assert.Contains(lines, l => l.StartsWith("Telegram: accepts Cpc"));
        Assert.Contains(lines, l => l.StartsWith("Facebook: accepts none"));
    }
}
