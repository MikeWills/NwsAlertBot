using System.Text.Json;
using NwsAlertBot.Models;
using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public class SpcOutlookServiceTests
{
    private const string Issue = "2026-06-10T16:30:00+00:00";
    private static readonly TimeZoneInfo Central = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    // Square covering lon/lat 0-10; the monitored point sits inside it.
    private const string Square = """{"type":"Polygon","coordinates":[[[0,0],[10,0],[10,10],[0,10],[0,0]]]}""";
    private const string Empty = """{"type":"GeometryCollection","geometries":[]}""";
    private static readonly List<SpcOutlookService.MonitoredLocation> Inside = [new("TSC001", 5, 5, "TST", "TS")];

    private static JsonDocument Layer(string issue, params (int Dn, string Label, string Label2, string Geometry)[] features)
    {
        var items = features.Select(f => $$"""
            {"type":"Feature","geometry":{{f.Geometry}},"properties":{"DN":{{f.Dn}},"LABEL":"{{f.Label}}","LABEL2":"{{f.Label2}}",
             "ISSUE_ISO":"{{issue}}","VALID_ISO":"{{issue}}","EXPIRE_ISO":"2026-06-11T12:00:00+00:00" } }
            """);
        return JsonDocument.Parse("{\"type\":\"FeatureCollection\",\"features\":[" + string.Join(",", items) + "]}");
    }

    private static JsonDocument Slight() => Layer(Issue, (4, "SLGT", "Slight Risk", Square));
    private static JsonDocument NoRisk(string label) => Layer(Issue, (0, label, "", Empty));

    private static SpcOutlookService.OutlookRisk Risk(double? torn = 0.05, string? cig = "CIG1", int day = 1) => new(
        day, 4, "SLGT", "Slight Risk", new(true, torn, cig), new(true, 0.15, null), new(true, null, null),
        new DateTimeOffset(2026, 6, 10, 16, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 6, 10, 16, 30, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 6, 11, 12, 0, 0, TimeSpan.Zero), "TST", "TS");

    [Fact]
    public void Evaluate_ReadsCategoryProbabilityAndCig()
    {
        using var torn = Layer(Issue, (2, "0.02", "", Square), (5, "0.05", "", Square), (2, "CIG1", "", Square));
        var risk = SpcOutlookService.Evaluate(1, Slight(), torn, NoRisk("Less Than 5% All Areas"), NoRisk("Less Than 5% All Areas"), Inside)!;

        Assert.Equal("SLGT", risk.Label);
        Assert.Equal(new SpcOutlookService.HazardRisk(true, 0.05, "CIG1"), risk.Tornado);
        Assert.Equal(new SpcOutlookService.HazardRisk(true, null, null), risk.Wind);
        Assert.True(risk.IsComplete);
    }

    [Fact]
    public void Evaluate_FailedTornadoDownloadIsUnavailableNotLowRisk()
    {
        var risk = SpcOutlookService.Evaluate(1, Slight(), null, NoRisk("x"), NoRisk("x"), Inside)!;

        Assert.False(risk.Tornado.Available);
        Assert.False(risk.IsComplete);
        var alert = SpcOutlookService.BuildAlert(risk, Central)!;
        Assert.Contains("Tornado unavailable", alert.Instruction);
        Assert.DoesNotContain("< 2%", alert.Instruction);
    }

    [Fact]
    public void Evaluate_LayerFromAnotherIssuanceIsUnavailable()
    {
        using var stale = Layer("2026-06-10T13:00:00+00:00", (2, "0.02", "", Square));
        Assert.False(SpcOutlookService.Evaluate(1, Slight(), stale, NoRisk("x"), NoRisk("x"), Inside)!.Tornado.Available);
    }

    [Fact]
    public void BuildAlert_LeadsWithDayAndTornado()
    {
        var alert = SpcOutlookService.BuildAlert(Risk(), Central)!;

        Assert.Equal("TODAY: Tornado 5%, Slight Risk", alert.Headline);
        Assert.Equal("Tornado CIG1 | Wind 15% | Hail < 5%", alert.Instruction);
        Assert.Equal("SPC-Day1-202606101630", alert.Id); // unchanged, so upgrading doesn't re-post
        Assert.Equal("Moderate", alert.Severity);
    }

    [Fact]
    public void BuildAlert_NoTornadoRiskLeadsWithCategory()
    {
        var alert = SpcOutlookService.BuildAlert(Risk(torn: null, cig: null), Central)!;

        Assert.Equal("TODAY: Slight Risk", alert.Headline);
        Assert.Equal("Tornado < 2% | Wind 15% | Hail < 5%", alert.Instruction);
    }

    [Theory]
    [InlineData("2026-06-10T16:30Z", "2026-06-11T12:00Z", "TODAY")]
    [InlineData("2026-06-10T16:30Z", "2026-06-12T12:00Z", "TOMORROW (Thu)")]
    [InlineData("2026-06-11T01:00Z", "2026-06-11T12:00Z", "TODAY")]          // evening update, still Wednesday locally
    [InlineData("2026-06-10T04:00Z", "2026-06-11T12:00Z", "TOMORROW (Wed)")] // issued late Tuesday local time
    public void DayName_IsRelativeToTheLocalIssueDate(string issue, string expire, string expected)
        => Assert.Equal(expected, SpcOutlookService.DayName(DateTimeOffset.Parse(issue), DateTimeOffset.Parse(expire), Central));

    [Fact]
    public void FormatPost_ShowsTheAnswerInTheFirstTwoLines()
    {
        var lines = SpcOutlookService.BuildAlert(Risk(), Central)!.FormatPost(1024).Split('\n');

        Assert.Equal("⚠️ TODAY: Tornado 5%, Slight Risk", lines[0]);
        Assert.Equal("Tornado CIG1 | Wind 15% | Hail < 5%", lines[1]);
        Assert.Equal("Until Thu 7:00 AM", lines[2]);
        Assert.Contains("SPC Day 1 Convective Outlook, issued Wed 11:30 AM", lines);
    }

    [Fact]
    public void FormatPost_Day2ShowsTheRealValidPeriodNotTheIssueTime()
    {
        var risk = Risk(day: 2) with
        {
            Valid = new DateTimeOffset(2026, 6, 11, 12, 0, 0, TimeSpan.Zero),
            Expire = new DateTimeOffset(2026, 6, 12, 12, 0, 0, TimeSpan.Zero),
        };
        Assert.Contains("\nValid Thu 7:00 AM to Fri 7:00 AM\n", SpcOutlookService.BuildAlert(risk, Central)!.FormatPost(1024));
    }

    [Fact]
    public void FormatPost_KeepsNumbersAndLinkWithinXLimit()
    {
        var post = SpcOutlookService.BuildAlert(Risk(), Central)!.FormatPost(280);

        Assert.True(post.Length <= 280);
        Assert.Contains("Wind 15%", post);
        Assert.Contains("day1otlk.html", post);
    }

    [Fact]
    public void Titles_CarryTheHeadlineWithoutRepeatingItInTheBody()
    {
        var alert = SpcOutlookService.BuildAlert(Risk(), Central)!;

        Assert.Equal(alert.Headline, PlatformHelpers.EmbedTitle(alert));
        Assert.DoesNotContain(alert.Headline, alert.FormatPost(4096, headlineInTitle: true));
        Assert.DoesNotContain(alert.Headline, PushoverService.BuildBody(alert));
        Assert.StartsWith("Tornado CIG1", PushoverService.BuildBody(alert));
        Assert.Equal("⚠️ TODAY: Tornado 5%, Slight Risk", PushoverService.BuildTitle(alert));
    }

    [Fact]
    public void EmbedTitle_IsUnchangedForNwsAlerts()
        => Assert.Equal("Tornado Warning — Example County",
            PlatformHelpers.EmbedTitle(new NwsAlert { Event = "Tornado Warning", AreaDesc = "Example County", Headline = "x" }));

    [Fact]
    public void Sms_FitsTheNumbersIn160Characters()
    {
        var sms = PlatformHelpers.BuildSmsText(SpcOutlookService.BuildAlert(Risk(), Central)!, 160);

        Assert.StartsWith("TODAY: Tornado 5%, Slight Risk\nTornado CIG1 | Wind 15% | Hail < 5%", sms);
        Assert.Contains("day1otlk.html", sms);
        Assert.True(sms.Length <= 160);
    }
}
