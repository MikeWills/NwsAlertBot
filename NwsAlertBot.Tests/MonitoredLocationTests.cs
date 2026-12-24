using System.Text.Json;
using NwsAlertBot.Config;
using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public class MonitoredLocationTests
{
    // A county covering lon/lat 0-10, so its center is 5,5.
    private static readonly NwsZoneService.ZoneInfo County = new(
        JsonDocument.Parse(Box(0, 0, 10, 10)).RootElement, "TST", "TS");

    private static string Box(double x1, double y1, double x2, double y2) => FormattableString.Invariant(
        $"{{\"type\":\"Polygon\",\"coordinates\":[[[{x1},{y1}],[{x2},{y1}],[{x2},{y2}],[{x1},{y2}],[{x1},{y1}]]]}}");

    private static bool Hit(string mode, string area) =>
        MonitoredLocation.Create("TSC001", County, mode)!.IsIn(PolygonGeometry.ParseArea(area));

    [Theory]
    [InlineData("Overlap", true)]
    [InlineData("overlap", true)]
    [InlineData("", true)]          // blank and typos fall back to the default, Overlap
    [InlineData("Ovrlap", true)]
    [InlineData("Center", false)]
    [InlineData(" center ", false)]
    public void RiskClippingACorner(string mode, bool expected)
        => Assert.Equal(expected, Hit(mode, Box(9, 9, 20, 20)));

    [Theory]
    [InlineData("Overlap")]
    [InlineData("Center")]
    public void CoveredAndFarAwayAgreeInBothModes(string mode)
    {
        Assert.True(Hit(mode, Box(-5, -5, 15, 15)));
        Assert.False(Hit(mode, Box(50, 50, 60, 60)));
    }

    [Fact]
    public void SharingOnlyAnEdgeIsNotOverlap() => Assert.False(Hit("Overlap", Box(10, 0, 20, 10)));

    [Fact]
    public void SelfCrossingAreaIsRepairedNotIgnored()
        => Assert.True(Hit("Overlap", """{"type":"Polygon","coordinates":[[[1,1],[9,9],[9,1],[1,9],[1,1]]]}"""));

    [Fact]
    public void EmptyNoRiskFeatureNeverMatches()
        => Assert.False(Hit("Overlap", """{"type":"GeometryCollection","geometries":[]}"""));

    [Fact]
    public void Mcd_ClippingACornerCounts()
    {
        var corner = SpcMcdService.ToPolygon([(9.0, 9.0), (9.0, 20.0), (20.0, 20.0), (20.0, 9.0)]);
        Assert.True(MonitoredLocation.Create("TSC001", County, "Overlap")!.IsIn(corner));
        Assert.False(MonitoredLocation.Create("TSC001", County, "Center")!.IsIn(corner));
    }

    [Fact]
    public void DefaultsAreOverlapAndTyposAreReported()
    {
        Assert.Equal("Overlap", new SpcSettings().AreaMatch);
        Assert.Equal("Overlap", new SpcMcdSettings().AreaMatch);
        Assert.Contains("Spc.AreaMatch", Assert.Single(ConfigReport.SpcWarnings(new SpcSettings { AreaMatch = "Ovrlap" })));
        Assert.Contains("SpcMcd.AreaMatch", Assert.Single(ConfigReport.SpcMcdWarnings(new SpcMcdSettings { AreaMatch = "x" })));
        Assert.Empty(ConfigReport.SpcMcdWarnings(new SpcMcdSettings { AreaMatch = "center" }));
    }
}
