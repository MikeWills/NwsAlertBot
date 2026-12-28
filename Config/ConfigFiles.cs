using Microsoft.Extensions.Configuration;

namespace NwsAlertBot.Config;

/// <summary>
/// The config files and the order they load in; a later file wins for any key it sets.
/// Templates first (shipped, replaced on every deploy), then the .Local.json files that hold the
/// user's own values. appsettings.Local.json loads before the two newer local files so a config
/// from before the split keeps working, while a section moved into sources.Local.json or
/// delivery.Local.json wins over any copy left behind in it. See docs/TECHNICAL.md "Config files".
/// </summary>
public static class ConfigFiles
{
    public static readonly (string File, bool Optional)[] LoadOrder =
    {
        ("appsettings.json",       false),
        ("sources.json",           true),
        ("delivery.json",          true),
        ("appsettings.Local.json", true),
        ("sources.Local.json",     true),
        ("delivery.Local.json",    true),
    };

    /// <summary>Each template and the local file the startup sync adds its new keys to.</summary>
    public static readonly (string Template, string Local)[] Pairs =
    {
        ("appsettings.json", "appsettings.Local.json"),
        ("sources.json",     "sources.Local.json"),
        ("delivery.json",    "delivery.Local.json"),
    };

    public static IConfigurationBuilder AddAll(IConfigurationBuilder builder, string? directory = null)
    {
        foreach (var (file, optional) in LoadOrder)
            builder.AddJsonFile(directory == null ? file : Path.Combine(directory, file), optional, reloadOnChange: false);
        return builder;
    }
}
