using NwsAlertBot.Models;
using NwsAlertBot.Services;
using static NwsAlertBot.Services.SpcOutlookService;

namespace NwsAlertBot.Tests;

public class SpcMcdGlanceTests
{
    // Layout of real June 2026 MCDs #1405 and #1390, discussion text shortened.
    private const string Potential = """
        Mesoscale Discussion 1405
        NWS Storm Prediction Center Norman OK
        0635 PM CDT Tue Jun 30 2026

        Areas affected...portions of the Michigan Upper Peninsula

        Concerning...Severe potential...Watch possible

        Valid 302335Z - 010100Z

        Probability of Watch Issuance...40 percent

        SUMMARY...An isolated supercell.

        LAT...LON   46408696 46538675 46568632 46488573 46408696

        MOST PROBABLE PEAK TORNADO INTENSITY...85-110 MPH
        MOST PROBABLE PEAK WIND GUST...55-70 MPH
        MOST PROBABLE PEAK HAIL SIZE...1.50-2.50 IN

        """;

    private const string ExistingWatch = """
        Mesoscale Discussion 1390

        Areas affected...parts of north central into northeastern
        Minnesota

        Concerning...Tornado Watch 419...

        Valid 300304Z - 300500Z

        MOST PROBABLE PEAK TORNADO INTENSITY...UP TO 90 MPH

        """;

    private const string Snow = """
        Mesoscale Discussion 2583

        Areas affected...portions of eastern Minnesota

        Concerning...Heavy snow

        Valid 231707Z - 232200Z

        """;

    private static NwsAlert Build(string text)
    {
        var issue = new DateTimeOffset(2026, 6, 30, 23, 35, 0, TimeSpan.Zero);
        return SpcMcdService.BuildAlert(text.Replace("\r\n", "\n"), 1405, issue, issue.AddMinutes(85),
            [(46.4, -86.9), (46.5, -86.7), (46.5, -86.3)], TimeZoneInfo.Utc);
    }

    [Fact]
    public void Headline_LeadsWithWatchChanceAndTornadoStrength()
    {
        var alert = Build(Potential);
        Assert.Equal("MCD: Watch chance 40%, Peak tornado 85-110 mph", alert.Headline);
        Assert.Equal("Severe potential, Watch possible | Wind 55-70 mph | Hail 1.50-2.50 in\n" +
                     "portions of the Michigan Upper Peninsula", alert.Instruction);
    }

    [Fact]
    public void Headline_NamesTheWatchAlreadyInEffect()
    {
        var alert = Build(ExistingWatch);
        Assert.Equal("MCD: Tornado Watch 419, Peak tornado up to 90 mph", alert.Headline);
        Assert.Equal("parts of north central into northeastern Minnesota", alert.Instruction);
    }

    [Fact]
    public void Headline_NonSevereDiscussionShowsItsTopic() => Assert.Equal("MCD: Heavy snow", Build(Snow).Headline);

    [Fact]
    public void Headline_FallsBackToTheNumberWhenNothingParses()
        => Assert.Equal("MCD: SPC Mesoscale Discussion 1405", Build("no fields here").Headline);

    [Fact]
    public void FormatPost_UsesTheGlanceLayout()
    {
        var alert = Build(Potential);
        var lines = alert.FormatPost(1024).Split('\n');

        Assert.Equal("⚠️ MCD: Watch chance 40%, Peak tornado 85-110 mph", lines[0]);
        Assert.Equal("Until Wed 1:00 AM", lines[3]);
        Assert.Contains("https://www.spc.noaa.gov/products/md/2026/md1405.html", lines);
        Assert.Contains("SPC Mesoscale Discussion 1405, issued Tue 11:35 PM", lines);
        Assert.Equal("SPC Mesoscale Discussion", alert.Event); // EventTypes filters depend on this
        Assert.Equal("SPC-MCD-2026-1405", alert.Id);
        Assert.Equal(alert.Headline, PlatformHelpers.EmbedTitle(alert));
        Assert.DoesNotContain("Iowa State", alert.FormatPost(1024));
    }

    [Theory]
    [InlineData(0.05, 5, "cat:tornado")]
    [InlineData(0.02, 5, "cat:categorical")]
    [InlineData(null, 5, "cat:categorical")]
    [InlineData(0.30, 0, "cat:categorical")] // focus off
    public void OutlookMap_ShowsTornadoRiskAtTheFocus(double? torn, int focus, string expected)
    {
        var risk = new OutlookRisk(2, 4, "SLGT", "Slight Risk",
            new(true, torn, null), new(true, null, null), new(true, null, null),
            DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch.AddDays(1), "MPX", "MN");

        var url = BuildAlert(risk, TimeZoneInfo.Utc, null, focus)!.MapImageUrl!;
        Assert.Contains(expected, url);
        Assert.Contains("which:2C", url);
    }
}
