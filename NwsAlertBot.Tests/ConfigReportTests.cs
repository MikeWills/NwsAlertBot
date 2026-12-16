using NwsAlertBot.Config;

namespace NwsAlertBot.Tests;

public class ConfigReportTests
{
    private static BlueskySettings Bsky(string minSeverity = "", bool cpc = false) =>
        new() { Enabled = true, MinSeverity = minSeverity, IncludeCpc = cpc };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Severe,Extreme")]
    [InlineData(" severe , EXTREME ,Unknown,Minor,Moderate")]
    public void UnknownSeverities_NoneForBlankOrValid(string? list)
        => Assert.Empty(ConfigReport.UnknownSeverities(list));

    [Fact]
    public void UnknownSeverities_ReturnsTyposTrimmed()
        => Assert.Equal(new[] { "Sever", "High" }, ConfigReport.UnknownSeverities("Extreme, Sever ,High"));

    [Fact]
    public void GlobalWarnings_FlagsBadNwsAndActiveSeverity()
    {
        var warnings = ConfigReport.GlobalWarnings(
            new NwsSettings { FilterSeverity = "Sever" },
            new PollingSettings { ActiveAlertMinSeverity = "Extremee" });

        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("Nws.FilterSeverity") && w.Contains("Sever"));
        Assert.Contains(warnings, w => w.Contains("Polling.ActiveAlertMinSeverity") && w.Contains("Extremee"));
    }

    [Fact]
    public void GlobalWarnings_NoneForDefaults()
        => Assert.Empty(ConfigReport.GlobalWarnings(new NwsSettings(), new PollingSettings()));

    [Fact]
    public void PlatformWarnings_FlagsUnknownMinSeverity()
    {
        var warnings = ConfigReport.PlatformWarnings(new PlatformInfo("Bluesky", true, Bsky("Sever")));

        var w = Assert.Single(warnings);
        Assert.Contains("Bluesky", w);
        Assert.Contains("MinSeverity", w);
        Assert.Contains("Sever", w);
    }

    [Fact]
    public void PlatformWarnings_SkipsDisabledPlatforms()
        => Assert.Empty(ConfigReport.PlatformWarnings(new PlatformInfo("Bluesky", false, Bsky("Sever"))));

    [Fact]
    public void FeedWarnings_EnabledFeedNoPlatformIncludesIt()
    {
        var feeds = new[] { new FeedInfo("Cpc", true, f => f.IncludeCpc), new FeedInfo("Ero", true, f => f.IncludeEro) };
        var platforms = new[] { new PlatformInfo("Bluesky", true, Bsky(cpc: false)) };

        var warnings = ConfigReport.FeedWarnings(feeds, platforms);

        var w = Assert.Single(warnings); // Ero is included by default; only Cpc is stranded
        Assert.Contains("Cpc", w);
        Assert.Contains("IncludeCpc", w);
    }

    [Fact]
    public void FeedWarnings_NoneWhenAnEnabledPlatformIncludesIt()
    {
        var feeds = new[] { new FeedInfo("Cpc", true, f => f.IncludeCpc) };
        var platforms = new[]
        {
            new PlatformInfo("Bluesky", true, Bsky(cpc: false)),
            new PlatformInfo("Pushover", true, new PushoverSettings { Enabled = true, IncludeCpc = true }),
        };

        Assert.Empty(ConfigReport.FeedWarnings(feeds, platforms));
    }

    [Fact]
    public void FeedWarnings_IgnoresDisabledFeedsAndDisabledPlatforms()
    {
        var feeds = new[] { new FeedInfo("Cpc", false, f => f.IncludeCpc), new FeedInfo("Ero", true, f => f.IncludeEro) };
        var platforms = new[] { new PlatformInfo("Bluesky", false, Bsky()) };

        // Cpc is off so nothing to warn; Ero is on but the only platform is disabled.
        var w = Assert.Single(ConfigReport.FeedWarnings(feeds, platforms));
        Assert.Contains("Ero", w);
    }

    [Fact]
    public void Summary_ListsEnabledFeedsAndPlatformFilters()
    {
        var feeds = new[]
        {
            new FeedInfo("Cpc", true, f => f.IncludeCpc),
            new FeedInfo("Ero", false, f => f.IncludeEro),
        };
        var platforms = new[]
        {
            new PlatformInfo("Bluesky", true, new BlueskySettings { Enabled = true, MinSeverity = "Severe,Extreme", IncludeCpc = true }),
            new PlatformInfo("Pushover", false, new PushoverSettings()),
        };

        var lines = ConfigReport.Summary(feeds, platforms);

        Assert.Contains(lines, l => l.Contains("Feeds enabled") && l.Contains("Cpc") && !l.Contains("Ero"));
        var bsky = Assert.Single(lines, l => l.StartsWith("Bluesky"));
        Assert.Contains("Cpc", bsky);
        Assert.Contains("Severe,Extreme", bsky);
        Assert.DoesNotContain(lines, l => l.StartsWith("Pushover")); // disabled platforms aren't listed
        Assert.Contains(lines, l => l.Contains("Platforms enabled") && l.Contains("Bluesky"));
    }

    [Fact]
    public void Summary_BlankFiltersReadAsAny()
    {
        var feeds = new[] { new FeedInfo("Ero", true, f => f.IncludeEro) };
        var platforms = new[] { new PlatformInfo("Bluesky", true, Bsky()) };

        var bsky = Assert.Single(ConfigReport.Summary(feeds, platforms), l => l.StartsWith("Bluesky"));
        Assert.Contains("MinSeverity=any", bsky);
        Assert.Contains("EventTypes=any", bsky);
    }
}
