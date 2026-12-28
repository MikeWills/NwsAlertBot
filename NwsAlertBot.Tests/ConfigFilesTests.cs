using Microsoft.Extensions.Configuration;
using NwsAlertBot.Config;

namespace NwsAlertBot.Tests;

public sealed class ConfigFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nwsalertbot-config-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Write(string file, string json) => File.WriteAllText(Path.Combine(_dir, file), json);
    private string Read(string file) => File.ReadAllText(Path.Combine(_dir, file));

    private IConfiguration Load() => ConfigFiles.AddAll(new ConfigurationBuilder(), _dir).Build();

    [Fact]
    public void TheTemplatesLoadTogether()
    {
        Write("appsettings.json", """{ "History": { "Enabled": false } }""");
        Write("sources.json", """{ "Cpc": { "Enabled": false } }""");
        Write("delivery.json", """{ "Telegram": { "Enabled": false } }""");

        var config = Load();

        Assert.Equal("False", config["History:Enabled"]);
        Assert.Equal("False", config["Cpc:Enabled"]);
        Assert.Equal("False", config["Telegram:Enabled"]);
    }

    [Fact]
    public void AnOldStyleLocalFileStillOverridesEverything()
    {
        Write("appsettings.json", "{}");
        Write("sources.json", """{ "Cpc": { "Enabled": false } }""");
        Write("delivery.json", """{ "Telegram": { "Enabled": false } }""");
        Write("appsettings.Local.json", """{ "Cpc": { "Enabled": true }, "Telegram": { "Enabled": true } }""");

        var config = Load();

        Assert.Equal("True", config["Cpc:Enabled"]);
        Assert.Equal("True", config["Telegram:Enabled"]);
    }

    [Fact]
    public void TheNewLocalFilesWinOverAnOldStyleLocalFile()
    {
        // A section moved to delivery.Local.json wins over a leftover copy in appsettings.Local.json,
        // such as the disabled blocks the startup sync used to add there.
        Write("appsettings.json", "{}");
        Write("appsettings.Local.json", """{ "Telegram": { "Enabled": false }, "Cpc": { "Enabled": false } }""");
        Write("delivery.Local.json", """{ "Telegram": { "Enabled": true } }""");
        Write("sources.Local.json", """{ "Cpc": { "Enabled": true } }""");

        var config = Load();

        Assert.Equal("True", config["Telegram:Enabled"]);
        Assert.Equal("True", config["Cpc:Enabled"]);
    }

    [Fact]
    public void OnlyAppsettingsJsonIsRequired()
    {
        Write("appsettings.json", """{ "History": { "Enabled": true } }""");
        Assert.Equal("True", Load()["History:Enabled"]);
    }

    [Fact]
    public void SyncAddsNewKeysToASectionTheNewLocalFileHas()
    {
        Write("sources.json", """{ "Cpc": { "Enabled": false, "Platforms": [] } }""");
        Write("sources.Local.json", """{ "Cpc": { "Enabled": true } }""");

        LocalConfigSync.Run(Path.Combine(_dir, "sources.json"), Path.Combine(_dir, "sources.Local.json"), addSections: false);

        Assert.Contains("Platforms", Read("sources.Local.json"));
    }

    [Fact]
    public void SyncNeverAddsWholeSectionsToTheNewLocalFiles()
    {
        // A disabled block added here would load after appsettings.Local.json and switch off a
        // platform that is still set up there.
        Write("delivery.json", """{ "Telegram": { "Enabled": false }, "Discord": { "Enabled": false } }""");
        Write("delivery.Local.json", """{ "Discord": { "Enabled": true } }""");

        LocalConfigSync.Run(Path.Combine(_dir, "delivery.json"), Path.Combine(_dir, "delivery.Local.json"), addSections: false);

        Assert.DoesNotContain("Telegram", Read("delivery.Local.json"));
    }

    [Fact]
    public void SyncStillAddsSectionsToAppsettingsLocal()
    {
        Write("appsettings.json", """{ "History": { "Enabled": false } }""");
        Write("appsettings.Local.json", "{}");

        LocalConfigSync.Run(Path.Combine(_dir, "appsettings.json"), Path.Combine(_dir, "appsettings.Local.json"));

        Assert.Contains("History", Read("appsettings.Local.json"));
    }

    [Fact]
    public void SyncDoesNotAddBackASectionMovedToANewLocalFile()
    {
        // A self-updated install keeps its old full appsettings.json template. After a split, the
        // sync must not put a disabled copy of every moved section back into appsettings.Local.json.
        Write("appsettings.json", """{ "History": { "Enabled": false }, "Telegram": { "Enabled": false }, "Cpc": { "Enabled": false } }""");
        Write("appsettings.Local.json", "{}");
        Write("delivery.Local.json", """{ "telegram": { "Enabled": true } }""");
        Write("sources.Local.json", """{ "Cpc": { "Enabled": true } }""");

        LocalConfigSync.RunAll(_dir);

        var local = Read("appsettings.Local.json");
        Assert.Contains("History", local);
        Assert.DoesNotContain("Telegram", local);
        Assert.DoesNotContain("Cpc", local);
    }
}
