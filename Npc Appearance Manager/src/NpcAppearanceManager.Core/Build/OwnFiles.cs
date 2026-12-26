using System.Text;

namespace NpcAppearanceManager.Core.Build;

/// <summary>
/// The files only the NPCs you picked a face for get. A file of a face mod at a path others use too (Skyrim's own skin, a
/// body's textures, another mod's hair) is served at a path of NAM's own, and the picked NPC's face, body and head parts
/// name it there (the game part
/// changes the names in a mesh as the game opens it; the mod's own file stays as it is): your character and every other NPC keep what your mod list gives them.
/// </summary>
internal static class OwnFiles
{
    /// <summary>The folder those paths are in, under meshes\ and textures\.</summary>
    public const string Folder = "NAM";

    /// <summary>"textures\actors\x.dds" -> "textures\NAM\1a2b3c4d\actors\x.dds" (the file keeps its name).</summary>
    public static string PathFor(string path, string from)
    {
        var root = path.IndexOf('\\');
        var first = root < 0 ? "" : path[..root];
        // Only files under these two folders are asked of NAM in game (a physics file may be named anywhere).
        var known = first.Equals("textures", StringComparison.OrdinalIgnoreCase) || first.Equals("meshes", StringComparison.OrdinalIgnoreCase);
        return known ? $@"{first}\{Folder}\{Id(from)}{path[root..]}" : $@"meshes\{Folder}\{Id(from)}\{path}";
    }

    /// <summary>A short name for a text, the same every Save.</summary>
    public static string Id(string text) => Hash(text)[..8].ToLowerInvariant();

    private static string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Whether two files are the same, byte for byte.</summary>
    public static bool Same(PicksWriter.Source a, PicksWriter.Source b)
    {
        if (a == b) return true;
        if (a.Loose != null && b.Loose != null)
        {
            if (new FileInfo(a.Loose).Length != new FileInfo(b.Loose).Length) return false;
            using var x = File.OpenRead(a.Loose);
            using var y = File.OpenRead(b.Loose);
            byte[] p = new byte[1 << 16], q = new byte[1 << 16];
            while (true)
            {
                var n = x.ReadAtLeast(p, p.Length, throwOnEndOfStream: false);
                var m = y.ReadAtLeast(q, q.Length, throwOnEndOfStream: false);
                if (!p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
                if (n == 0) return true;
            }
        }
        return a.Bytes() is { } one && b.Bytes() is { } two && one.AsSpan().SequenceEqual(two);
    }
}
