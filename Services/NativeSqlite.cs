using System.Reflection;

namespace NwsAlertBot.Services;

/// <summary>
/// Puts SQLite's native library next to the executable. Deploys and update.ps1 copy only the executable, so
/// the library travels inside it (see the EmbedNativeSqlite target in NwsAlertBot.csproj). .NET's own
/// IncludeNativeLibrariesForSelfExtract isn't used: it unpacks to the user's home folder, and a service
/// account without one could then not start the bot at all.
/// </summary>
internal static class NativeSqlite
{
    private const string Prefix = "native/";

    /// <summary>Does nothing in a normal build, where the library is a separate file already.</summary>
    internal static void EnsureExtracted()
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using var resource = assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            resource.CopyTo(buffer);
            var wanted = buffer.ToArray();

            string path = Path.Combine(AppContext.BaseDirectory, name[Prefix.Length..]);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(wanted)) continue;

            // Write then rename, so a crash can't leave half a library behind.
            string temp = path + ".new";
            File.WriteAllBytes(temp, wanted);
            File.Move(temp, path, overwrite: true);
        }
    }
}
