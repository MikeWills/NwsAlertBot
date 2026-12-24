using NwsAlertBot.Config;
using NwsAlertBot.Services;
using static NwsAlertBot.Services.SpcOutlookService;

namespace NwsAlertBot.Tests;

public class SpcOutlookHistoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Expire = new(2026, 6, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly SpcSettings Skip = new() { SkipUnchanged = true };

    private static OutlookRisk Risk(int hour, string? label = "SLGT", double? torn = 0.05, int day = 1, bool tornAvailable = true) => new(
        day, 0, label, label switch { "TSTM" => "General Thunderstorms Risk", "MRGL" => "Marginal Risk", "SLGT" => "Slight Risk", "ENH" => "Enhanced Risk", _ => null },
        new(tornAvailable, torn, null), new(true, 0.15, null), new(true, null, null),
        T0.AddHours(hour), T0, Expire, "TST", "TS");

    /// <summary>Runs outlooks in order, remembering each as the service does, and returns the last decision.</summary>
    private static SpcOutlookHistory.Decision Last(SpcSettings settings, params OutlookRisk[] risks)
    {
        var history = new SpcOutlookHistory();
        SpcOutlookHistory.Decision decision = null!;
        foreach (var risk in risks)
        {
            decision = history.Decide(risk, settings);
            if (decision.Next != null) history.Remember(decision.Next);
        }
        return decision;
    }

    [Fact]
    public void Defaults_PostEveryNewIssuanceLikeBefore()
    {
        Assert.Equal(SpcOutlookHistory.Action.Post, Last(new SpcSettings(), Risk(0), Risk(1)).Action);
        Assert.Equal(SpcOutlookHistory.Action.None, Last(new SpcSettings(), Risk(0), Risk(1, label: null, torn: null)).Action);
    }

    [Fact]
    public void SkipUnchanged_SkipsSameNumbersIncludingDay2BecomingDay1()
        => Assert.Equal(SpcOutlookHistory.Action.None, Last(Skip, Risk(0, day: 2), Risk(13, day: 1)).Action);

    [Theory]
    [InlineData("SLGT", 0.02)] // decreases count as changes too
    [InlineData("SLGT", 0.10)]
    [InlineData("ENH", 0.05)]
    public void SkipUnchanged_PostsAnyChange(string label, double torn)
        => Assert.Equal(SpcOutlookHistory.Action.Post, Last(Skip, Risk(0), Risk(1, label, torn)).Action);

    [Fact]
    public void SkipUnchanged_AnnouncesADropToNoneOnce()
    {
        var gone = Last(Skip, Risk(0), Risk(1, null, null));
        Assert.Equal(SpcOutlookHistory.Action.Dropped, gone.Action);
        Assert.Equal(SpcOutlookHistory.Action.None, Last(Skip, Risk(0), Risk(1, null, null), Risk(2, null, null)).Action);
    }

    [Fact]
    public void SameOrOlderIssuanceIsIgnored()
    {
        // Between 06Z and 07Z the Day 2 file still holds yesterday's outlook for the day Day 1 now covers.
        var decision = Last(new SpcSettings(), Risk(5, day: 1), Risk(0, "MRGL", 0.02, day: 2));
        Assert.Equal(SpcOutlookHistory.Action.None, decision.Action);
        Assert.Null(decision.Next);
    }

    [Fact]
    public void MinRisk_FiltersButTornadoFocusOverridesIt()
    {
        var settings = new SpcSettings { MinRisk = "ENH", TornadoFocusPercent = 5 };
        Assert.Equal(SpcOutlookHistory.Action.None, Last(settings, Risk(0, "SLGT", 0.02)).Action);
        Assert.Equal(SpcOutlookHistory.Action.Post, Last(settings, Risk(0, "SLGT", 0.05)).Action);
        Assert.Equal(SpcOutlookHistory.Action.Post, Last(settings, Risk(0, "ENH", 0.02)).Action);

        settings.TornadoFocusPercent = 0;
        Assert.Equal(SpcOutlookHistory.Action.None, Last(settings, Risk(0, "SLGT", 0.05)).Action);
    }

    [Fact]
    public void MinRisk_AnnouncesFallingBelowIt()
        => Assert.Equal(SpcOutlookHistory.Action.Dropped,
            Last(new SpcSettings { MinRisk = "SLGT" }, Risk(0), Risk(1, "MRGL", 0.02)).Action);

    [Fact]
    public void MinRisk_TrendIncludesOutlooksThatWereNotPosted()
    {
        var decision = Last(new SpcSettings { MinRisk = "SLGT" }, Risk(0, "MRGL", 0.02), Risk(1));
        Assert.Equal(SpcOutlookHistory.Action.Post, decision.Action);
        Assert.Equal(0.02, decision.Previous!.Risk.Tornado.Probability);
    }

    [Fact]
    public void UnknownMinRisk_IsNoRestriction()
        => Assert.Equal(SpcOutlookHistory.Action.Post, Last(new SpcSettings { MinRisk = "Slite" }, Risk(0, "TSTM", null)).Action);

    [Fact]
    public void UnavailableTornado_KeepsTheLastKnownValueAndMakesNoFalseTrend()
    {
        var decision = Last(Skip, Risk(0), Risk(1, torn: null, tornAvailable: false), Risk(2));
        Assert.Equal(SpcOutlookHistory.Action.None, decision.Action);
        Assert.Equal(SpcOutlookHistory.Action.Post, Last(Skip, Risk(0, torn: null, tornAvailable: false), Risk(1)).Action);
    }

    [Theory]
    [InlineData("SLGT", 0.02, "TODAY: Tornado 5% (was 2%), Slight Risk")]
    [InlineData("MRGL", 0.05, "TODAY: Tornado 5%, Slight Risk (was Marginal)")]
    [InlineData("SLGT", null, "TODAY: Tornado 5% (was < 2%), Slight Risk")]
    [InlineData(null, null, "TODAY: Tornado 5% (was < 2%), Slight Risk (was none)")]
    [InlineData("SLGT", 0.05, "TODAY: Tornado 5%, Slight Risk")]
    public void Headline_ShowsWhatChanged(string? label, double? torn, string expected)
        => Assert.Equal(expected, BuildAlert(Risk(6), TimeZoneInfo.Utc, Risk(0, label, torn))!.Headline);

    [Fact]
    public void Headline_ShowsTornadoFallingBelow2Percent()
        => Assert.Equal("TODAY: Tornado < 2% (was 5%), Slight Risk",
            BuildAlert(Risk(6, torn: null), TimeZoneInfo.Utc, Risk(0))!.Headline);

    [Fact]
    public void Headline_NoTrendFromAnUnavailableValue()
        => Assert.Equal("TODAY: Tornado 5%, Slight Risk",
            BuildAlert(Risk(6), TimeZoneInfo.Utc, Risk(0, torn: null, tornAvailable: false))!.Headline);

    [Fact]
    public void DroppedAlert_ReachesThePlatformsThatGotTheOriginal()
    {
        var alert = BuildDroppedAlert(Risk(6, null, null), Risk(0), TimeZoneInfo.Utc);
        Assert.Equal("TODAY: Risk dropped to none (was Slight)", alert.Headline);
        Assert.Equal("Moderate", alert.Severity);
        Assert.StartsWith("✅ TODAY", alert.FormatPost(500));
        Assert.Equal("TODAY: Risk dropped to Marginal (was Slight)",
            BuildDroppedAlert(Risk(6, "MRGL", 0.02), Risk(0), TimeZoneInfo.Utc).Headline);
    }

    [Fact]
    public void State_SurvivesARestartAndResetsWhenTheAreaChanges()
    {
        string path = Path.Combine(Path.GetTempPath(), $"spc_state_{Guid.NewGuid():N}.json");
        try
        {
            var history = new SpcOutlookHistory(path, "MNC109");
            history.Remember(history.Decide(Risk(0), Skip).Next!);
            Assert.True(history.Save(T0));

            Assert.Equal(SpcOutlookHistory.Action.None, new SpcOutlookHistory(path, "MNC109").Decide(Risk(1), Skip).Action);
            Assert.Null(new SpcOutlookHistory(path, "MNC109,MNC039").Decide(Risk(1), Skip).Previous);

            // Long-expired days are dropped so the file can't grow forever.
            history.Save(Expire.AddDays(8));
            Assert.Null(new SpcOutlookHistory(path, "MNC109").Decide(Risk(1), Skip).Previous);

            File.WriteAllText(path, "not json");
            Assert.Equal(SpcOutlookHistory.Action.Post, new SpcOutlookHistory(path, "MNC109").Decide(Risk(1), Skip).Action);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ConfigReport_FlagsUnknownMinRisk()
    {
        Assert.Contains("Spc.MinRisk", Assert.Single(ConfigReport.SpcWarnings(new SpcSettings { MinRisk = "Slite" })));
        Assert.Empty(ConfigReport.SpcWarnings(new SpcSettings { MinRisk = "slgt" }));
        Assert.Empty(ConfigReport.SpcWarnings(new SpcSettings()));
    }
}
