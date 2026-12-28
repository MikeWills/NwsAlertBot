using NwsAlertBot.Config;

namespace NwsAlertBot.Tests;

public sealed class ConfigCheckTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nwsalertbot-check-").FullName;

    public ConfigCheckTests() => Write("appsettings.json", "{}");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Write(string file, string json) => File.WriteAllText(Path.Combine(_dir, file), json);

    [Fact]
    public void GoodFilesHaveNoProblems()
    {
        // Comments and trailing commas are fine: the bot's loader allows both.
        Write("sources.Local.json", """
            {
              // my feeds
              "Cpc": { "Enabled": true, "Platforms": ["Discord"], },
            }
            """);

        Assert.Empty(ConfigCheck.Problems(_dir));
    }

    [Fact]
    public void AMissingCommaNamesTheFileAndTheLineAnEditorShows()
    {
        // The real mistake from 2026-12-28: no comma after the Platforms line. JsonException
        // counts lines from 0; editors count from 1.
        Write("sources.Local.json", "{\n  \"Cpc\": {\n    \"Enabled\": true,\n    \"Platforms\": [\"Discord\"]\n    \"Hazards\": \"snow\"\n  }\n}\n");

        var problem = Assert.Single(ConfigCheck.Problems(_dir));

        Assert.Contains("sources.Local.json", problem);
        Assert.Contains("line 5", problem);
        Assert.Contains("missing comma at the end of line 4", problem);
        Assert.DoesNotContain("LineNumber", problem);
    }

    [Fact]
    public void OtherSyntaxErrorsGetNoCommaHint()
    {
        Write("delivery.Local.json", "{ \"Discord\": { \"Enabled\": tru } }");

        var problem = Assert.Single(ConfigCheck.Problems(_dir));

        Assert.Contains("delivery.Local.json", problem);
        Assert.Contains("line 1", problem);
        Assert.DoesNotContain("comma", problem);
    }

    [Fact]
    public void EveryBrokenFileIsReported()
    {
        Write("sources.json", "{ \"a\": 1 \"b\": 2 }");
        Write("sources.Local.json", "{ \"a\": 1 \"b\": 2 }");

        var problems = ConfigCheck.Problems(_dir);

        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("sources.json"));
        Assert.Contains(problems, p => p.Contains("sources.Local.json"));
    }

    [Fact]
    public void ADuplicateSettingIsReportedIgnoringCase()
    {
        // The bot's settings ignore case, and the loader stops on a key that appears twice.
        Write("sources.Local.json", """{ "Cpc": { "Platforms": ["Discord"], "platforms": ["Telegram"] } }""");

        var problem = Assert.Single(ConfigCheck.Problems(_dir));

        Assert.Contains("sources.Local.json", problem);
        Assert.Contains("Cpc:Platforms", problem);
        Assert.Contains("twice", problem);
    }

    [Fact]
    public void TheSameNameInDifferentSectionsIsFine()
    {
        Write("sources.Local.json", """{ "Cpc": { "Enabled": true }, "Hwo": { "Enabled": true } }""");
        Assert.Empty(ConfigCheck.Problems(_dir));
    }

    [Fact]
    public void AMissingRequiredTemplateIsReported()
    {
        File.Delete(Path.Combine(_dir, "appsettings.json"));

        var problem = Assert.Single(ConfigCheck.Problems(_dir));

        Assert.Contains("appsettings.json", problem);
        Assert.Contains("not found", problem);
    }

    [Fact]
    public void ATopLevelValueThatIsNotAnObjectIsReported()
    {
        Write("delivery.Local.json", "[1, 2]");

        var problem = Assert.Single(ConfigCheck.Problems(_dir));

        Assert.Contains("delivery.Local.json", problem);
    }
}
