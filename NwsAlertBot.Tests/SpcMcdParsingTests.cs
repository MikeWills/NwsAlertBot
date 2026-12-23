using System.Net;
using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public class SpcMcdParsingTests
{
    [Fact]
    public void ParseMcdNumber_ExtractsNumberCaseInsensitively()
    {
        Assert.Equal(1234, SpcMcdService.ParseMcdNumber("Mesoscale Discussion 1234"));
        Assert.Equal(7, SpcMcdService.ParseMcdNumber("mesoscale discussion 7"));
    }

    [Fact]
    public void ParseMcdNumber_ReturnsNullWhenNotPresent()
    {
        Assert.Null(SpcMcdService.ParseMcdNumber("No discussion number here."));
    }

    [Fact]
    public void ParseValidWindow_ParsesIssueAndExpireWithinSameDay()
    {
        var now = new DateTimeOffset(2026, 6, 1, 18, 30, 0, TimeSpan.Zero);
        var (issue, expire) = SpcMcdService.ParseValidWindow("Valid 011800Z - 012000Z", now);

        Assert.Equal(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero), issue);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 20, 0, 0, TimeSpan.Zero), expire);
    }

    [Fact]
    public void ParseValidWindow_HandlesMidnightCrossoverBySettingExpireAfterIssue()
    {
        // Issue at 23:50 on day 01, expire at 00:10 "day 01" (product text uses the same day
        // label near the boundary) -- naive parsing would put expire chronologically before
        // issue; ParseValidWindow must correct this so expire always ends up after issue.
        var now = new DateTimeOffset(2026, 6, 1, 23, 0, 0, TimeSpan.Zero);
        var (issue, expire) = SpcMcdService.ParseValidWindow("Valid 012350Z - 010010Z", now);

        Assert.NotNull(issue);
        Assert.NotNull(expire);
        Assert.True(expire > issue, $"Expected expire ({expire}) to be after issue ({issue}).");
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 23, 50, 0, TimeSpan.Zero), issue);
        Assert.Equal(new DateTimeOffset(2026, 6, 2, 0, 10, 0, TimeSpan.Zero), expire);
    }

    [Fact]
    public void ParseValidWindow_ReturnsNullTupleWhenNoMatch()
    {
        var (issue, expire) = SpcMcdService.ParseValidWindow("No valid window here.", DateTimeOffset.UtcNow);
        Assert.Null(issue);
        Assert.Null(expire);
    }

    [Fact]
    public void ParseLatLon_ParsesUnwrappedLongitudeToken()
    {
        // 42769694 -> lat 42.76N, lon 9694 (>= 5000, no wrap) -> 96.94W -> -96.94.
        // A real MCD polygon always has >= 3 points, so pad with two more valid tokens --
        // ParseLatLon requires at least 3 to return a polygon at all (see the dedicated test below).
        var result = SpcMcdService.ParseLatLon("LAT...LON 42769694 43009500 42509300");

        Assert.NotNull(result);
        Assert.Equal((42.76, -96.94), result[0]);
    }

    [Fact]
    public void ParseLatLon_UnwrapsLongitudeAtOrPast100DegreesWest()
    {
        // SPC drops the leading "1" for lon >= 100.00W: 0173 (< 5000) means the real value is
        // 10173 -> 101.73W -> -101.73. This is the specific wrap-around case flagged as fragile.
        var result = SpcMcdService.ParseLatLon("LAT...LON 42760173 43009500 42509300");

        Assert.NotNull(result);
        Assert.Equal((42.76, -101.73), result[0]);
    }

    [Fact]
    public void ParseLatLon_ParsesMultipleTokensInOrder()
    {
        // 43009500 -> lat 43.00, lon 9500 (>= 5000, no wrap) -> 95.00W -> -95.00
        // 42509300 -> lat 42.50, lon 9300 (>= 5000, no wrap) -> 93.00W -> -93.00
        var result = SpcMcdService.ParseLatLon("LAT...LON 42769694 43009500 42509300");

        Assert.NotNull(result);
        Assert.Equal(3, result.Count);
        Assert.Equal((42.76, -96.94), result[0]);
        Assert.Equal((43.00, -95.00), result[1]);
        Assert.Equal((42.50, -93.00), result[2]);
    }

    [Fact]
    public void ParseLatLon_SkipsMalformedTokensWithoutThrowing()
    {
        // "123" is not 8 chars -- should be silently skipped, not throw, leaving the 3 valid tokens.
        var result = SpcMcdService.ParseLatLon("LAT...LON 123 42769694 43009500 42509300");

        Assert.NotNull(result);
        Assert.Equal(3, result.Count);
        Assert.Equal((42.76, -96.94), result[0]);
    }

    [Fact]
    public void ParseLatLon_ReturnsNullWhenFewerThanThreeValidPoints()
    {
        // A polygon needs at least 3 points; 1 or 2 valid tokens isn't a shape SPC could have
        // meant, so ParseLatLon treats it the same as "no polygon" rather than returning a
        // degenerate 1- or 2-point list.
        Assert.Null(SpcMcdService.ParseLatLon("LAT...LON 42769694"));
        Assert.Null(SpcMcdService.ParseLatLon("LAT...LON 42769694 43009500"));
    }

    [Fact]
    public void ParseLatLon_ReturnsNullWhenBlockNotPresent()
    {
        Assert.Null(SpcMcdService.ParseLatLon("No polygon block here."));
    }

    // Real MCD #2583 (2026-12-23), which posted with a bare map because the outline was dropped.
    private const string Mcd2583 = """
        Mesoscale Discussion 2583
        NWS Storm Prediction Center Norman OK
        1107 AM CST Wed Dec 23 2026

        Areas affected...portions of eastern Minnesota into western
        Wisconsin

        Concerning...Heavy snow

        Valid 231707Z - 232200Z

        LAT...LON   44179374 46109376 47469315 48429176 48169093 46889091
                    45139126 44329154 43599171 43519241 43569330 44179374


        """;

    [Fact]
    public void BuildAlert_SetsGeometryJsonToTheMcdOutline()
    {
        var polygon = SpcMcdService.ParseLatLon(Mcd2583)!;
        var issue = new DateTimeOffset(2026, 12, 23, 17, 7, 0, TimeSpan.Zero);

        var alert = SpcMcdService.BuildAlert(Mcd2583, 2583, issue, issue.AddHours(5), polygon, TimeZoneInfo.Utc);

        Assert.NotNull(alert.GeometryJson);
        var env = PolygonGeometry.Parse(alert.GeometryJson!)!.EnvelopeInternal;
        Assert.Equal(-93.76, env.MinX, 2);
        Assert.Equal(-90.91, env.MaxX, 2);
        Assert.Equal(43.51, env.MinY, 2);
        Assert.Equal(48.42, env.MaxY, 2);
    }

    [Fact]
    public void ToGeoJson_ClosesAnUnclosedRing()
    {
        var json = SpcMcdService.ToGeoJson([(43.0, -94.0), (44.0, -94.0), (44.0, -93.0)]);

        var polygon = Assert.IsType<NetTopologySuite.Geometries.Polygon>(PolygonGeometry.Parse(json!));
        Assert.Equal(4, polygon.ExteriorRing.NumPoints);
    }

    private static readonly DateTimeOffset FirstSeen = new(2026, 12, 23, 17, 8, 45, TimeSpan.Zero);

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 0, true)]     // text published before the image
    [InlineData(HttpStatusCode.NotFound, 299, true)]
    [InlineData(HttpStatusCode.NotFound, 300, false)]  // waited long enough; use the fallback map
    [InlineData(HttpStatusCode.InternalServerError, 0, false)]
    [InlineData(null, 0, false)]                       // timeout / connection failure
    public void ShouldWaitForImage_OnlyWaitsOn404WithinTheLimit(HttpStatusCode? status, int elapsedSeconds, bool expected)
    {
        Assert.Equal(expected, SpcMcdService.ShouldWaitForImage(
            status, FirstSeen, FirstSeen.AddSeconds(elapsedSeconds), FirstSeen.AddHours(2)));
    }

    [Fact]
    public void ShouldWaitForImage_StopsWhenTheMcdExpires()
    {
        Assert.False(SpcMcdService.ShouldWaitForImage(
            HttpStatusCode.NotFound, FirstSeen, FirstSeen.AddSeconds(60), FirstSeen.AddSeconds(60)));
    }
}
