using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NpcAppearanceManager.Core.Environment;

/// <summary>A Vortex profile for Skyrim: its name and the folders of the mods that are on in it.</summary>
public sealed record VortexProfile(string Id, string Name, IReadOnlySet<string> ModsOn)
{
    /// <summary>Its own plugin list, which Vortex keeps for each profile it has switched to.</summary>
    public string Folder => VortexProfiles.ProfileFolder(Id);
}

/// <summary>
/// Vortex's Skyrim profiles, only ever read. Vortex's logs say which one is active and what's on in it, also while Vortex is
/// open. The others come from Vortex's saved state, or its hourly backup of it.
/// </summary>
public static partial class VortexProfiles
{
    private const string Game = "skyrimse";

    /// <summary>Tests read a folder of their own.</summary>
    internal static string? FolderOverride { get; set; }

    private static string Home => FolderOverride ??
        Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "Vortex");

    internal static string ProfileFolder(string id) => Path.Combine(Home, Game, "profiles", id);

    /// <summary>Every Skyrim profile, by name, and the active one's id (null: NAM can't tell).</summary>
    public static (IReadOnlyList<VortexProfile> All, string? Active) Read()
    {
        var found = new Dictionary<string, VortexProfile>();
        string? active = null;
        try
        {
            if (!Directory.Exists(Home)) return ([], null);
            if (ReadState() is { } state) (found, active) = state;
            else if (ReadBackup() is { } backup) (found, active) = backup;
            if (ReadLogs() is { } logged)
            {
                active = logged.Id;
                if (logged.Profile is { } profile) found[profile.Id] = profile;
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Logging.NamLog.Failed(failure, "reading Vortex's profiles");
        }
        return (found.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), active);
    }

    // Vortex writes a line about the profile each time it opens one, switches to one or deploys one.
    [GeneratedRegex(@"""(?:gameId|game)"":""skyrimse"",""(?:current|profile|id)"":""([^""]+)""")]
    private static partial Regex ActivePattern();

    /// <summary>The active profile as the newest log that names one has it: its id, and all of it when the log has that too.</summary>
    private static (string Id, VortexProfile? Profile)? ReadLogs()
    {
        foreach (var log in new DirectoryInfo(Home).GetFiles("vortex*.log").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            string? id = null, whole = null;
            using var stream = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains(Game, StringComparison.Ordinal) || ActivePattern().Match(line) is not { Success: true } match) continue;
                id = match.Groups[1].Value;
                if (line.Contains("] refresh profile {", StringComparison.Ordinal)) whole = line;
            }
            if (id == null) continue;
            VortexProfile? profile = null;
            if (whole != null)
                try
                {
                    using var json = JsonDocument.Parse(whole[whole.IndexOf('{')..]);
                    profile = FromJson(json.RootElement.GetProperty("profile"), null);
                }
                catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException) { Logging.NamLog.Failed(failure); }
            return (id, profile?.Id == id ? profile : null);
        }
        Logging.NamLog.Once("Vortex's logs don't say which profile is active.");
        return null;
    }

    private static VortexProfile FromJson(JsonElement profile, string? id)
    {
        id ??= profile.GetProperty("id").GetString()!;
        var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (profile.TryGetProperty("modState", out var mods) && mods.ValueKind == JsonValueKind.Object)
            foreach (var mod in mods.EnumerateObject())
                if (mod.Value.ValueKind == JsonValueKind.Object && mod.Value.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True) on.Add(mod.Name);
        return new(id, profile.TryGetProperty("name", out var name) ? name.GetString() ?? id : id, on);
    }

    /// <summary>Vortex's hourly backup of its state.</summary>
    private static (Dictionary<string, VortexProfile>, string?)? ReadBackup()
    {
        var folder = new DirectoryInfo(Path.Combine(Home, "temp", "state_backups_full"));
        if (!folder.Exists || folder.GetFiles("*.json").MaxBy(f => f.LastWriteTimeUtc) is not { } file)
        {
            Logging.NamLog.Once("Vortex has no backup of its profiles to read.");
            return null;
        }
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var json = JsonDocument.Parse(stream);
        var found = new Dictionary<string, VortexProfile>();
        if (json.RootElement.TryGetProperty("persistent", out var kept) && kept.TryGetProperty("profiles", out var profiles))
            foreach (var profile in profiles.EnumerateObject())
                if (profile.Value.TryGetProperty("gameId", out var game) && game.GetString() == Game) found[profile.Name] = FromJson(profile.Value, profile.Name);
        string? active = json.RootElement.TryGetProperty("settings", out var settings) && settings.TryGetProperty("profiles", out var s)
            && s.TryGetProperty("lastActiveProfile", out var last) && last.TryGetProperty(Game, out var id) ? id.GetString() : null;
        return (found, active);
    }

    /// <summary>
    /// Vortex's saved state (null: can't be read). With Vortex open its newest changes are in a file only Vortex can open; that
    /// file is left alone then, so NAM is never in Vortex's way.
    /// </summary>
    private static (Dictionary<string, VortexProfile>, string?)? ReadState()
    {
        var folder = Path.Combine(Home, "state.v2");
        if (!Directory.Exists(folder))
        {
            Logging.NamLog.Once($"Vortex's saved profiles aren't there: {folder}");
            return null;
        }
        var vortexOpen = FolderOverride == null && Process.GetProcessesByName("Vortex").Length > 0;
        Dictionary<string, string> state;
        try { state = LevelDb.Read(folder, withLog: !vortexOpen, key => key.StartsWith("persistent###profiles###"u8) || key.StartsWith("settings###profiles###"u8)
                  || key.StartsWith("persistent###mods###skyrimse###"u8) && key.EndsWith("###installationPath"u8)); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException or IndexOutOfRangeException or ArgumentException)
        {
            Logging.NamLog.Failed(failure, "reading Vortex's saved state");
            return null;
        }
        static string? Text(string? json) { try { return json == null ? null : JsonSerializer.Deserialize<string>(json); } catch (JsonException) { return null; /* expected: not a text */ } }

        var found = new Dictionary<string, VortexProfile>();
        foreach (var (key, value) in state)
        {
            var parts = key.Split("###");
            if (parts.Length == 4 && parts[1] == "profiles" && parts[3] == "gameId" && Text(value) == Game)
                found[parts[2]] = new(parts[2], Text(state.GetValueOrDefault($"persistent###profiles###{parts[2]}###name")) ?? parts[2], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
        foreach (var (key, value) in state)
        {
            var parts = key.Split("###");
            if (parts.Length != 6 || parts[1] != "profiles" || parts[3] != "modState" || parts[5] != "enabled" || value != "true" || !found.TryGetValue(parts[2], out var profile)) continue;
            // A mod's folder is its id, unless Vortex says otherwise.
            ((HashSet<string>)profile.ModsOn).Add(Text(state.GetValueOrDefault($"persistent###mods###{Game}###{parts[4]}###installationPath")) ?? parts[4]);
        }
        if (found.Count == 0)
        {
            Logging.NamLog.Once("Vortex's saved state has no Skyrim profile.");
            return null;
        }
        return (found, Text(state.GetValueOrDefault($"settings###profiles###lastActiveProfile###{Game}")));
    }
}

/// <summary>Reads a LevelDB folder (what Vortex keeps its state in) without opening it as a database: nothing in it is locked or changed.</summary>
internal static class LevelDb
{
    /// <param name="withLog">Also the newest changes, not yet sorted into the database's files.</param>
    public static Dictionary<string, string> Read(string folder, bool withLog, Wanted wanted)
    {
        var newest = new Dictionary<string, (ulong Order, string? Value)>();
        void Put(ReadOnlySpan<byte> key, ulong order, bool deleted, ReadOnlySpan<byte> value)
        {
            if (!wanted(key)) return;
            var name = Encoding.UTF8.GetString(key);
            if (newest.TryGetValue(name, out var had) && had.Order > order) return;
            newest[name] = (order, deleted ? null : Encoding.UTF8.GetString(value));
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*.ldb")) ReadTable(Bytes(file), Put);
        if (withLog)
            foreach (var file in Directory.EnumerateFiles(folder, "*.log")) ReadLog(Bytes(file), Put);
        return newest.Where(p => p.Value.Value != null).ToDictionary(p => p.Key, p => p.Value.Value!);
    }

    public delegate bool Wanted(ReadOnlySpan<byte> key);
    private delegate void Entry(ReadOnlySpan<byte> key, ulong order, bool deleted, ReadOnlySpan<byte> value);

    // Read whole and closed at once.
    private static byte[] Bytes(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static int Number(ReadOnlySpan<byte> data, ref int at)
    {
        uint result = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var b = data[at++];
            result |= (uint)(b & 127) << shift;
            if (b < 128) return checked((int)result);
        }
        throw new InvalidDataException("A number in Vortex's saved state is too long.");
    }

    private static void ReadTable(byte[] data, Entry put)
    {
        if (data.Length < 48) throw new InvalidDataException("A file of Vortex's saved state is cut off.");
        var footer = data.AsSpan(data.Length - 48);
        var at = 0;
        Number(footer, ref at); Number(footer, ref at);
        int start = Number(footer, ref at), size = Number(footer, ref at);
        foreach (var (_, handle) in Entries(Block(data, start, size)))
        {
            at = 0;
            int from = Number(handle, ref at), length = Number(handle, ref at);
            foreach (var (key, value) in Entries(Block(data, from, length)))
            {
                var tag = BitConverter.ToUInt64(key, key.Length - 8);
                put(key.AsSpan(0, key.Length - 8), tag >> 8, (tag & 255) == 0, value);
            }
        }
    }

    private static byte[] Block(byte[] data, int start, int size) => data[start + size] switch
    {
        0 => data.AsSpan(start, size).ToArray(),
        1 => Unpack(data.AsSpan(start, size)),
        var kind => throw new InvalidDataException($"Vortex's saved state is packed in a way NAM can't read ({kind})."),
    };

    private static IEnumerable<(byte[] Key, byte[] Value)> Entries(byte[] block)
    {
        var end = block.Length - 4 - 4 * BitConverter.ToInt32(block, block.Length - 4);
        var key = Array.Empty<byte>();
        for (var at = 0; at < end;)
        {
            int shared = Number(block, ref at), own = Number(block, ref at), length = Number(block, ref at);
            key = [.. key.AsSpan(0, shared), .. block.AsSpan(at, own)];
            at += own;
            yield return (key, block.AsSpan(at, length).ToArray());
            at += length;
        }
    }

    /// <summary>Snappy, the packing LevelDB uses.</summary>
    private static byte[] Unpack(ReadOnlySpan<byte> data)
    {
        var at = 0;
        var result = new byte[Number(data, ref at)];
        var to = 0;
        while (at < data.Length)
        {
            int tag = data[at++], length, back;
            if ((tag & 3) == 0)
            {
                length = tag >> 2;
                if (length >= 60)
                {
                    var bytes = length - 59;
                    length = 0;
                    for (var i = 0; i < bytes; i++) length |= data[at++] << (8 * i);
                }
                length++;
                data.Slice(at, length).CopyTo(result.AsSpan(to));
                at += length;
                to += length;
                continue;
            }
            if ((tag & 3) == 1) { length = ((tag >> 2) & 7) + 4; back = (tag >> 5) << 8 | data[at++]; }
            else
            {
                length = (tag >> 2) + 1;
                back = data[at++] | data[at++] << 8;
                if ((tag & 3) == 3) back |= data[at++] << 16 | data[at++] << 24;
            }
            for (var i = 0; i < length; i++, to++) result[to] = result[to - back]; // may copy what it just wrote
        }
        return result;
    }

    private static void ReadLog(byte[] data, Entry put)
    {
        const int page = 32768;
        var record = new List<byte>();
        for (var at = 0; at + 7 <= data.Length;)
        {
            var left = page - at % page;
            if (left < 7) { at += left; continue; }
            int length = BitConverter.ToUInt16(data, at + 4), kind = data[at + 6];
            at += 7;
            if (at + length > data.Length) return; // still being written
            if (kind is 1 or 2) record.Clear();
            if (kind != 0) record.AddRange(data.AsSpan(at, length));
            at += length;
            if (kind is 1 or 4 && record.Count >= 12) Batch([.. record], put);
        }
    }

    private static void Batch(byte[] batch, Entry put)
    {
        var order = BitConverter.ToUInt64(batch, 0);
        var count = BitConverter.ToInt32(batch, 8);
        for (int i = 0, at = 12; i < count; i++)
        {
            var deleted = batch[at++] == 0;
            var length = Number(batch, ref at);
            var key = batch.AsSpan(at, length);
            at += length;
            var value = ReadOnlySpan<byte>.Empty;
            if (!deleted)
            {
                length = Number(batch, ref at);
                value = batch.AsSpan(at, length);
                at += length;
            }
            put(key, order + (ulong)i, deleted, value);
        }
    }
}
