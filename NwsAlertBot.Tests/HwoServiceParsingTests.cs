using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public class HwoServiceParsingTests
{
    private const string NoHazardsProduct = """
        Hazardous Weather Outlook
        National Weather Service Twin Cities/Chanhassen MN
        319 PM CDT Wed Aug 5 2026

        This Hazardous Weather Outlook is for portions of central and southern
        Minnesota, and west central Wisconsin.

        .DAY ONE...Tonight.

        No hazardous weather is expected at this time.

        .DAYS TWO THROUGH SEVEN...Thursday through Tuesday.

        No hazardous weather is expected at this time.

        .SPOTTER INFORMATION STATEMENT...

        SKYWARN spotter activation will not be needed.

        $$
        """;

    private const string HazardOnDayOneProduct = """
        Hazardous Weather Outlook
        National Weather Service Twin Cities/Chanhassen MN
        319 PM CDT Wed Aug 5 2026

        .DAY ONE...Tonight.

        Severe thunderstorms are possible this evening with damaging winds
        and large hail.

        .DAYS TWO THROUGH SEVEN...Thursday through Tuesday.

        No hazardous weather is expected at this time.

        $$
        """;

    private const string HazardInExtendedProduct = """
        Hazardous Weather Outlook
        National Weather Service Twin Cities/Chanhassen MN
        319 PM CDT Wed Aug 5 2026

        .DAY ONE...Tonight.

        No hazardous weather is expected at this time.

        .DAYS TWO THROUGH SEVEN...Thursday through Tuesday.

        Excessive heat is possible Friday into Saturday.

        $$
        """;

    private const string MissingSectionProduct = """
        Hazardous Weather Outlook
        National Weather Service Twin Cities/Chanhassen MN
        319 PM CDT Wed Aug 5 2026

        No hazardous weather is expected at this time.

        $$
        """;

    private const string RawWithUgcBlock = """
        000
        FLUS43 KMPX 212227
        HWOMPX

        Hazardous Weather Outlook
        National Weather Service Twin Cities/Chanhassen MN
        427 PM CST Mon Dec 21 2026

        MNZ044-045-051>053-059>063-066>070-074>078-082>085-091>093-
        WIZ014>016-023>028-222230-
        Mille Lacs-Kanabec-Sherburne-Isanti-Chisago-Wright-Hennepin-Anoka-
        Ramsey-Washington-McLeod-St. Croix-Pierce-Dunn-
        Pepin-Chippewa-Eau Claire-
        427 PM CST Mon Dec 21 2026

        This Hazardous Weather Outlook is for portions of central
        Minnesota and west central
        Wisconsin.

        .DAY ONE...Tonight.

        No hazardous weather is expected at this time.

        $$
        """;

    [Fact]
    public void CleanHwoText_KeepsCountyNamesAsAList()
    {
        var cleaned = HwoService.CleanHwoText(RawWithUgcBlock);

        Assert.Contains(
            "Counties: Mille Lacs, Kanabec, Sherburne, Isanti, Chisago, Wright, Hennepin, Anoka, " +
            "Ramsey, Washington, McLeod, St. Croix, Pierce, Dunn, Pepin, Chippewa, Eau Claire",
            cleaned);
    }

    [Fact]
    public void CleanHwoText_StillDropsHeaderCodesUgcCodesAndTerminator()
    {
        var cleaned = HwoService.CleanHwoText(RawWithUgcBlock);

        Assert.DoesNotContain("FLUS43", cleaned);
        Assert.DoesNotContain("HWOMPX", cleaned);
        Assert.DoesNotContain("MNZ044", cleaned);
        Assert.DoesNotContain("WIZ014", cleaned);
        Assert.DoesNotContain("222230", cleaned);
        Assert.DoesNotContain("$$", cleaned);
        // the repeated timestamp inside the UGC block must not become a second copy
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(cleaned, "427 PM CST"));
    }

    [Fact]
    public void CleanHwoText_UgcBlockWithoutNamesAddsNoCountiesLine()
    {
        var raw = "Hazardous Weather Outlook\nNWS Test\n\nMNZ044-045-222230-\n427 PM CST Mon Dec 21 2026\n\nBody text.\n\n$$";
        var cleaned = HwoService.CleanHwoText(raw);

        Assert.DoesNotContain("Counties:", cleaned);
        Assert.Contains("Body text.", cleaned);
    }

    [Fact]
    public void ReportsNoHazards_TrueWhenBothSectionsAreClear()
    {
        Assert.True(HwoService.ReportsNoHazards(NoHazardsProduct));
    }

    [Fact]
    public void ReportsNoHazards_FalseWhenDayOneHasAHazard()
    {
        Assert.False(HwoService.ReportsNoHazards(HazardOnDayOneProduct));
    }

    [Fact]
    public void ReportsNoHazards_FalseWhenExtendedPeriodHasAHazard()
    {
        Assert.False(HwoService.ReportsNoHazards(HazardInExtendedProduct));
    }

    [Fact]
    public void ReportsNoHazards_FalseWhenSectionsCannotBeLocated()
    {
        Assert.False(HwoService.ReportsNoHazards(MissingSectionProduct));
    }
}
