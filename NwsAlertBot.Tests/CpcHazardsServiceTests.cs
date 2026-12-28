using NwsAlertBot.Services;
using static NwsAlertBot.Services.CpcHazardsService;

namespace NwsAlertBot.Tests;

public class CpcHazardsServiceTests
{
    // Trimmed from the real snow_prob_D8_14.kml (2026-12-15): same structure (MultiGeometry, CDATA
    // description table, Start_Dt2/End_Dt2), far fewer vertices. Placemark 1 is the West Coast
    // Dec 24-29 area; placemark 2 is a box around (-94, 44) standing in for the Dec 23-26
    // Plains/Upper Midwest area, which contains Mankato (44.1636, -93.9994).
    private const string SampleKml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <kml xmlns="http://www.opengis.net/kml/2.2">
        <Document><Folder>
        <Placemark id="ID_10000">
          <name>Slight Risk of Heavy Snow</name>
          <description><![CDATA[<html><body><table>
        <tr><td>FID</td><td>0</td></tr>
        <tr bgcolor="#D4E4F3">
        <td>Label</td>
        <td>Slight Risk of Heavy Snow</td>
        </tr>
        <tr><td>Start_Date</td><td>12/24/2026</td></tr>
        <tr bgcolor="#D4E4F3"><td>End_Date</td><td>12/29/2026</td></tr>
        <tr><td>Start_Dt2</td><td>&lt;Null&gt;</td></tr>
        <tr><td>End_Dt2</td><td>&lt;Null&gt;</td></tr>
        </table></body></html>]]></description>
          <MultiGeometry>
            <Polygon><outerBoundaryIs><LinearRing><coordinates> -122,42,0 -121,45,0 -120,49,0 -122,49,0 -122,42,0 </coordinates></LinearRing></outerBoundaryIs></Polygon>
          </MultiGeometry>
        </Placemark>
        <Placemark id="ID_10001">
          <name>Slight Risk of Heavy Snow</name>
          <description><![CDATA[<table>
        <tr><td>Label</td><td>Slight Risk of Heavy Snow</td></tr>
        <tr><td>Start_Date</td><td>12/23/2026</td></tr>
        <tr><td>End_Date</td><td>12/26/2026</td></tr>
        <tr><td>Start_Dt2</td><td>&lt;Null&gt;</td></tr>
        <tr><td>End_Dt2</td><td>&lt;Null&gt;</td></tr>
        </table>]]></description>
          <MultiGeometry>
            <Polygon><outerBoundaryIs><LinearRing><coordinates> -96,42,0 -92,42,0 -92,46,0 -96,46,0 -96,42,0 </coordinates></LinearRing></outerBoundaryIs></Polygon>
            <Polygon><outerBoundaryIs><LinearRing><coordinates> -100,30,0 -99,30,0 -99,31,0 -100,31,0 -100,30,0 </coordinates></LinearRing></outerBoundaryIs></Polygon>
          </MultiGeometry>
        </Placemark>
        </Folder></Document></kml>
        """;

    // A hand-written placemark with a hole: 4-degree box with a 2-degree hole in the middle.
    // No real CPC file has an innerBoundaryIs today, so this is the only hole coverage.
    private const string HoleKml = """
        <kml xmlns="http://www.opengis.net/kml/2.2"><Document>
        <Placemark>
          <description><![CDATA[<table>
        <tr><td>Label</td><td>Moderate Risk of High Winds</td></tr>
        <tr><td>Start_Date</td><td>12/23/2026</td></tr>
        <tr><td>End_Date</td><td>12/24/2026</td></tr>
        <tr><td>Start_Dt2</td><td>12/27/2026</td></tr>
        <tr><td>End_Dt2</td><td>12/28/2026</td></tr>
        </table>]]></description>
          <MultiGeometry><Polygon>
            <outerBoundaryIs><LinearRing><coordinates> -102,40,0 -98,40,0 -98,44,0 -102,44,0 -102,40,0 </coordinates></LinearRing></outerBoundaryIs>
            <innerBoundaryIs><LinearRing><coordinates> -101,41,0 -99,41,0 -99,43,0 -101,43,0 -101,41,0 </coordinates></LinearRing></innerBoundaryIs>
          </Polygon></MultiGeometry>
        </Placemark>
        </Document></kml>
        """;

    private const double MankatoLon = -93.9994, MankatoLat = 44.1636;

    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Stamp = new(2026, 12, 15, 19, 31, 6, TimeSpan.Zero);

    private static CpcTuple Tuple(string hazard = "snow", string level = "Slight", int startDay = 23, int endDay = 26)
        => new(hazard, $"{level} Risk of Heavy Snow", level, new DateOnly(2026, 12, startDay), new DateOnly(2026, 12, endDay));

    // ── KML parsing ───────────────────────────────────────────────────────────

    [Fact]
    public void ParseKml_ReadsLabelLevelAndDatesFromCdataTable()
    {
        var areas = ParseKml(SampleKml);

        Assert.Equal(2, areas.Count);
        Assert.Equal("Slight Risk of Heavy Snow", areas[0].Label);
        Assert.Equal("Slight", areas[0].Level);
        Assert.Equal(new DateOnly(2026, 12, 24), areas[0].Start);
        Assert.Equal(new DateOnly(2026, 12, 29), areas[0].End);
        Assert.Equal(new DateOnly(2026, 12, 23), areas[1].Start);
        Assert.Equal(new DateOnly(2026, 12, 26), areas[1].End);
    }

    [Fact]
    public void ParseKml_ReadsEveryPolygonInAMultiGeometry()
    {
        var areas = ParseKml(SampleKml);

        Assert.Single(areas[0].Polygons);
        Assert.Equal(2, areas[1].Polygons.Count);
    }

    [Fact]
    public void ParseKml_NullSecondWindow_IsIgnored()
        => Assert.DoesNotContain(ParseKml(SampleKml), a => a.Start == default);

    [Fact]
    public void ParseKml_RealSecondWindow_BecomesAnExtraAreaWithSamePolygons()
    {
        var areas = ParseKml(HoleKml);

        Assert.Equal(2, areas.Count);
        Assert.Equal(new DateOnly(2026, 12, 23), areas[0].Start);
        Assert.Equal(new DateOnly(2026, 12, 27), areas[1].Start);
        Assert.Equal(new DateOnly(2026, 12, 28), areas[1].End);
        Assert.Equal("Moderate", areas[1].Level);
    }

    [Fact]
    public void ParseKml_ReadsDatesWithoutLeadingZeros()
    {
        // CPC writes "1/4/2027", not "01/04/2027" (real snow_prob_D8_14.kml, 2026-12-27). Reading
        // only two-digit months and days dropped every January area, so nothing posted.
        var kml = SampleKml
            .Replace("12/24/2026", "12/31/2026").Replace("12/29/2026", "1/4/2027")
            .Replace("12/23/2026", "1/4/2027").Replace("12/26/2026", "1/5/2027");

        var areas = ParseKml(kml);

        Assert.Equal(2, areas.Count);
        Assert.Equal(new DateOnly(2026, 12, 31), areas[0].Start);
        Assert.Equal(new DateOnly(2027, 1, 4), areas[0].End);
        Assert.Equal(new DateOnly(2027, 1, 4), areas[1].Start);
        Assert.Equal(new DateOnly(2027, 1, 5), areas[1].End);
    }

    [Fact]
    public void ParseKml_EmptyOrGarbage_ReturnsEmpty()
    {
        Assert.Empty(ParseKml(""));
        Assert.Empty(ParseKml("not xml at all"));
        Assert.Empty(ParseKml("""<kml xmlns="http://www.opengis.net/kml/2.2"><Document/></kml>"""));
    }

    [Fact]
    public void ParseKml_PlacemarkWithoutDates_IsSkipped()
    {
        const string kml = """
            <kml xmlns="http://www.opengis.net/kml/2.2"><Document><Placemark>
            <description><![CDATA[<table><tr><td>Label</td><td>Slight Risk of Heavy Snow</td></tr></table>]]></description>
            <MultiGeometry><Polygon><outerBoundaryIs><LinearRing><coordinates> 0,0,0 1,0,0 1,1,0 0,0,0 </coordinates></LinearRing></outerBoundaryIs></Polygon></MultiGeometry>
            </Placemark></Document></kml>
            """;
        Assert.Empty(ParseKml(kml));
    }

    // ── Point-in-polygon ──────────────────────────────────────────────────────

    [Fact]
    public void Covers_MankatoIsInsideDec23To26Area_AndOutsideTheWestCoastOne()
    {
        var areas = ParseKml(SampleKml);

        Assert.False(Covers(areas[0], MankatoLon, MankatoLat));
        Assert.True(Covers(areas[1], MankatoLon, MankatoLat));
    }

    [Fact]
    public void Covers_ChecksEveryPolygonOfTheArea()
    {
        var area = ParseKml(SampleKml)[1];
        Assert.True(Covers(area, -99.5, 30.5)); // second polygon of the MultiGeometry
    }

    [Fact]
    public void Covers_PointInsideAHole_IsNotCovered()
    {
        var area = ParseKml(HoleKml)[0];

        Assert.False(Covers(area, -100, 42));   // in the hole
        Assert.True(Covers(area, -101.5, 42));  // in the ring around the hole
    }

    // ── Current tuples ────────────────────────────────────────────────────────

    [Fact]
    public void CurrentTuples_OnlyAreasCoveringAMonitoredPoint()
    {
        var areas = ParseKml(SampleKml);

        var tuples = CurrentTuples("snow", areas, new[] { (MankatoLon, MankatoLat) });

        var t = Assert.Single(tuples);
        Assert.Equal(Tuple(), t);
    }

    [Fact]
    public void CurrentTuples_NothingCovered_ReturnsEmpty()
        => Assert.Empty(CurrentTuples("snow", ParseKml(SampleKml), new[] { (-80.0, 30.0) }));

    [Fact]
    public void CurrentTuples_TwoLocationsInSameArea_AreDeduplicated()
    {
        var tuples = CurrentTuples("snow", ParseKml(SampleKml), new[] { (MankatoLon, MankatoLat), (-94.5, 44.5) });
        Assert.Single(tuples);
    }

    // ── Change detection ──────────────────────────────────────────────────────

    [Fact]
    public void Diff_SameLevelAndDates_NoChange()
    {
        var change = Diff(new[] { Tuple() }, new[] { Tuple() });

        Assert.Empty(change.Added);
        Assert.False(change.Dropped);
    }

    [Fact]
    public void Diff_NewlyEntered_PostsAsNew()
    {
        var change = Diff(Array.Empty<CpcTuple>(), new[] { Tuple() });

        Assert.Equal(new[] { Tuple() }, change.Added);
        Assert.False(change.IsUpdate);
        Assert.False(change.Dropped);
    }

    [Fact]
    public void Diff_ShiftedDates_PostsOnceForTheNewWindow_AsUpdate()
    {
        var change = Diff(new[] { Tuple(startDay: 22, endDay: 24) }, new[] { Tuple(startDay: 23, endDay: 26) });

        Assert.Equal(new[] { Tuple(startDay: 23, endDay: 26) }, change.Added);
        Assert.True(change.IsUpdate);
        Assert.False(change.Dropped);
    }

    [Fact]
    public void Diff_LevelRaised_PostsAsUpdate()
    {
        var change = Diff(new[] { Tuple(level: "Slight") }, new[] { Tuple(level: "Moderate") });

        Assert.Single(change.Added);
        Assert.Equal("Moderate", change.Added[0].Level);
        Assert.True(change.IsUpdate);
    }

    [Fact]
    public void Diff_LeftTheArea_IsDropped()
    {
        var change = Diff(new[] { Tuple() }, Array.Empty<CpcTuple>());

        Assert.Empty(change.Added);
        Assert.True(change.Dropped);
    }

    [Fact]
    public void Diff_OneWindowGoneButAnotherRemains_IsSilent()
    {
        var kept = Tuple(startDay: 24, endDay: 29);
        var change = Diff(new[] { Tuple(), kept }, new[] { kept });

        Assert.Empty(change.Added);
        Assert.False(change.Dropped);
    }

    [Fact]
    public void Diff_NothingBeforeNothingNow_NoChange()
    {
        var change = Diff(Array.Empty<CpcTuple>(), Array.Empty<CpcTuple>());

        Assert.Empty(change.Added);
        Assert.False(change.Dropped);
    }

    // ── Alerts ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Slight", "Minor")]
    [InlineData("Moderate", "Moderate")]
    [InlineData("High", "Severe")]
    [InlineData("Weird", "Minor")]
    public void MapSeverity_MapsCpcLevels(string level, string expected)
        => Assert.Equal(expected, MapSeverity(level));

    [Fact]
    public void BuildAlert_FillsFieldsForNewEntry()
    {
        var alert = BuildAlert(Tuple(), isUpdate: false, Stamp, Utc);

        Assert.Equal("CPC-snow-Slight-20261223-20261226-202612151931", alert.Id);
        Assert.Equal("CPC Day 8-14 Hazards Outlook", alert.Event);
        Assert.Equal("Slight Risk of Heavy Snow, Wed Dec 23 - Sat Dec 26", alert.Headline);
        Assert.Equal("Minor", alert.Severity);
        Assert.Equal("", alert.MessageType);
        Assert.True(alert.IsCpc);
        Assert.Equal("NOAA Climate Prediction Center", alert.SenderName);
        Assert.Equal(Stamp, alert.Sent);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 23, 59, 59, TimeSpan.Zero), alert.Expires);
        Assert.Contains("early heads-up", alert.Instruction);
        Assert.Contains(alert.DetailsUrl!, alert.Instruction);
        Assert.Equal("https://www.cpc.ncep.noaa.gov/products/predictions/threats/snow_probhazards_d8_14_contours.png", alert.MapImageUrl);
    }

    [Fact]
    public void BuildAlert_Update_SetsMessageType()
        => Assert.Equal("Update", BuildAlert(Tuple(), isUpdate: true, Stamp, Utc).MessageType);

    [Fact]
    public void BuildAlert_DifferentDecisionsGetDifferentIds_EvenForTheSameWindow()
    {
        var a = BuildAlert(Tuple(), false, Stamp, Utc);
        var b = BuildAlert(Tuple(), false, Stamp.AddDays(1), Utc);
        Assert.NotEqual(a.Id, b.Id);
    }

    [Fact]
    public void BuildClearAlert_IsACancelWithLastSeenSeverity()
    {
        var alert = BuildClearAlert(Tuple(level: "Moderate"), Stamp, Utc);

        Assert.Equal("CPC-snow-CLEAR-202612151931", alert.Id);
        Assert.Equal("Cancel", alert.MessageType);
        Assert.Equal("Moderate", alert.Severity);
        Assert.Equal("No longer in the CPC heavy snow risk area", alert.Headline);
        Assert.True(alert.IsCpc);
    }

    [Theory]
    [InlineData("snow", "snow_probhazards_d8_14_contours.png")]
    [InlineData("wind", "wind_probhazards_d8_14_contours.png")]
    [InlineData("prcp", "precip_probhazards_d8_14_contours.png")]
    [InlineData("temp", "temp_probhazards_d8_14_contours.png")]
    [InlineData("heat", "hazards_d8_14_contours.png")]
    public void ImageFile_UsesVerifiedFilenames(string hazard, string expected)
        => Assert.Equal(expected, ImageFile(hazard));

    [Fact]
    public void BuildAlert_FormatsIntoAShortPlatformPost()
    {
        var post = BuildAlert(Tuple(), false, Stamp, Utc).FormatPost(1024);

        Assert.Contains("Slight Risk of Heavy Snow, Wed Dec 23 - Sat Dec 26", post);
        Assert.Contains("threats.php", post);
        Assert.DoesNotContain("Details:", post); // link is already in Instruction
    }

    // ── Settings / files ──────────────────────────────────────────────────────

    [Fact]
    public void FileName_MapsHazardKeysToProbFiles()
    {
        Assert.Equal("snow_prob_D8_14.kml", FileName("snow"));
        Assert.Equal("prcp_prob_D8_14.kml", FileName("prcp"));
        Assert.Equal("excess_heat_prob_D8_14.kml", FileName("heat"));
        Assert.Null(FileName("hail"));
    }

    [Fact]
    public void ParseHazards_TrimsLowercasesDedupesAndDropsUnknown()
    {
        var hazards = ParseHazards(" Snow, wind ,snow,hail,", out var unknown);

        Assert.Equal(new[] { "snow", "wind" }, hazards);
        Assert.Equal(new[] { "hail" }, unknown);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ParseHazards_BlankMeansAllHazards(string? configured)
    {
        var hazards = ParseHazards(configured, out var unknown);

        Assert.Equal(new[] { "snow", "wind", "prcp", "temp", "heat" }, hazards);
        Assert.Empty(unknown);
    }

    [Fact]
    public void ParseHazards_OnlyUnknownValuesChecksNothing()
    {
        // A typo must not silently widen to "everything".
        var hazards = ParseHazards("hail", out var unknown);

        Assert.Empty(hazards);
        Assert.Equal(new[] { "hail" }, unknown);
    }

    // ── State file ────────────────────────────────────────────────────────────

    [Fact]
    public void State_RoundTripsThroughFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cpc_state_{Guid.NewGuid():N}.txt");
        try
        {
            var state = new Dictionary<string, List<CpcTuple>>
            {
                ["snow"] = new() { Tuple(), Tuple(level: "Moderate", startDay: 24, endDay: 29) },
                ["wind"] = new(),
            };

            SaveState(path, state);
            var loaded = LoadState(path);

            Assert.Equal(state["snow"], loaded["snow"]);
            Assert.False(loaded.ContainsKey("wind") && loaded["wind"].Count > 0);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadState_MissingOrCorruptFile_ReturnsEmpty()
    {
        Assert.Empty(LoadState(Path.Combine(Path.GetTempPath(), $"nope_{Guid.NewGuid():N}.txt")));

        string path = Path.Combine(Path.GetTempPath(), $"cpc_state_{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(path, "garbage line\nsnow\tSlight Risk of Heavy Snow\tSlight\tnot-a-date\t2026-12-26\n");
            Assert.Empty(LoadState(path).SelectMany(kv => kv.Value));
        }
        finally { File.Delete(path); }
    }
}
