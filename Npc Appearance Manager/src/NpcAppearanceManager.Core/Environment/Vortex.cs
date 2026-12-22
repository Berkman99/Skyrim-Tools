using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NpcAppearanceManager.Core.Environment;

/// <summary>
/// What NAM can learn about Vortex without its (locked) database: Vortex writes vortex.deployment.json into the game's
/// Data folder every time it deploys. It names Vortex's mods folder and, for every deployed file, the mod it came from.
/// That's always the active Vortex profile, as Vortex redeploys when you switch.
/// </summary>
public static partial class Vortex
{
    public const string DeploymentFile = "vortex.deployment.json";

    /// <summary>Vortex's mods folder and each deployed file (Data-relative, lower case) with the mod folder it came from.</summary>
    public sealed record Deployment(string StagingPath, IReadOnlyDictionary<string, string> Files);

    public static bool HasDeployed(string gameFolder) => File.Exists(Path.Combine(gameFolder, "Data", DeploymentFile));

    public static Deployment? ReadDeployment(string gameFolder)
    {
        var path = Path.Combine(gameFolder, "Data", DeploymentFile);
        if (!File.Exists(path)) return null; // expected: Vortex deployed nothing there
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var staging = root.GetProperty("stagingPath").GetString();
            if (string.IsNullOrWhiteSpace(staging) || !Directory.Exists(staging))
            {
                Core.Logging.NamLog.Once($"Vortex's mods folder, as its deployed files name it, isn't there: {staging}");
                return null;
            }
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("files", out var list))
                foreach (var f in list.EnumerateArray())
                    if (f.TryGetProperty("relPath", out var rel) && f.TryGetProperty("source", out var src) &&
                        rel.GetString() is { } r && src.GetString() is { } s)
                        files[r.Replace('/', '\\')] = s;
            return new Deployment(staging, files);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { Core.Logging.NamLog.Failed(ex);
            return null;
        }
    }

    private static string VortexAppData => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "Vortex");

    /// <summary>Whether Vortex manages Skyrim Special Edition on this PC.</summary>
    public static bool IsInstalledForSkyrim => Directory.Exists(Path.Combine(VortexAppData, "skyrimse"));

    /// <summary>
    /// Skyrim's game folder as Vortex knows it (also for installs Steam doesn't know about), from Vortex's own logs:
    /// they record the game path whenever Vortex checks its mods folder.
    /// </summary>
    public static string? FindGameFolder() => FromLogs(GamePathPattern());

    /// <summary>Vortex.exe, from Vortex's logs, or where it's normally installed.</summary>
    public static string? FindExecutable()
    {
        if (FromLogs(VortexPathPattern()) is { } dir && File.Exists(Path.Combine(dir, "Vortex.exe"))) return Path.Combine(dir, "Vortex.exe");
        var standard = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "Vortex", "Vortex.exe");
        return File.Exists(standard) ? standard : null;
    }

    private static string? FromLogs(Regex pattern)
    {
        try
        {
            if (!Directory.Exists(VortexAppData)) return null; // expected: no Vortex
            foreach (var log in new DirectoryInfo(VortexAppData).GetFiles("vortex*.log").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                string? last = null;
                using var stream = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (!line.Contains("skyrimse", StringComparison.OrdinalIgnoreCase) && !line.Contains("Skyrim Special Edition", StringComparison.OrdinalIgnoreCase)) continue;
                    if (pattern.Match(line) is { Success: true } m) last = JsonSerializer.Deserialize<string>($"\"{m.Groups[1].Value}\"");
                }
                if (last != null && Directory.Exists(last)) return last;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { Core.Logging.NamLog.Failed(ex); }
        Core.Logging.NamLog.Once("Vortex's logs don't say where Skyrim or Vortex is.");
        return null;
    }

    [GeneratedRegex("\"gamePath\":\"((?:[^\"\\\\]|\\\\.)*Skyrim Special Edition[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex GamePathPattern();

    [GeneratedRegex("\"vortexPath\":\"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex VortexPathPattern();

    /// <summary>
    /// A mod's name from its Vortex folder name, plus the Nexus mod number in it. Vortex names the folder after the
    /// downloaded file: "The Ordinary Women-12376-4-1-1637004719" (Nexus file name) or
    /// "Unofficial Skyrim Special Edition Patch 266 4.3.9c 2026-09-05T22-22Z lNkz9LChN" (newer Vortex).
    /// </summary>
    public static (string Name, int? NexusId) CleanName(string folder)
    {
        if (NexusFilePattern().Match(folder) is { Success: true } a) return (a.Groups[1].Value.Trim(), int.Parse(a.Groups[2].Value));
        if (NewVortexPattern().Match(folder) is { Success: true } b) return (b.Groups[1].Value.Trim(), int.Parse(b.Groups[2].Value));
        return (folder, null);
    }

    [GeneratedRegex(@"^(.+?)-(\d+)-[0-9A-Za-z.-]*?-(\d{9,11})$")]
    private static partial Regex NexusFilePattern();

    [GeneratedRegex(@"^(.+) (\d+) \S+ \d{4}-\d{2}-\d{2}T\d{2}-\d{2}Z \S+$")]
    private static partial Regex NewVortexPattern();
}
