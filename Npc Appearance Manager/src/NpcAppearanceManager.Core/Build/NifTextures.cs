using nifly;
using NpcAppearanceManager.Core.Scanning;

namespace NpcAppearanceManager.Core.Build;

public static class NifTextures
{
    /// <summary>
    /// Files a .nif uses: its textures, normalised to "textures\...", and the physics configs (.xml) it names,
    /// such as SMP hair settings.
    /// </summary>
    public static HashSet<string> Read(string nifPath)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var nif = new NifFile();
            if (nif.Load(nifPath) != 0) return result;
            var header = nif.GetHeader();
            var blockCount = header.GetNumBlocks();
            for (uint id = 0; id < blockCount; id++)
            {
                if (header.GetBlockById(id) is not BSShaderTextureSet textureSet) continue;
                using var array = textureSet.textures;
                using var items = array.items();
                foreach (NiString tex in items)
                {
                    var path = tex?.get();
                    if (!string.IsNullOrWhiteSpace(path)) result.Add(Normalize(path));
                }
            }
            // Physics configs are named in string extra data, which lives in the file's string table.
            for (uint i = 0; i < header.GetStringCount(); i++)
            {
                var s = header.GetStringById(i);
                if (s != null && s.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) result.Add(NormalizeDataPath(s));
            }
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure);
            // A broken or unusual .nif shouldn't stop Save; its files just aren't followed.
        }
        return result;
    }

    /// <summary>
    /// The body shape files (.tri) a mesh names, as paths under Data: read from its list of texts alone, at its start, so
    /// looking for them costs next to nothing.
    /// </summary>
    internal static string[] Morphs(byte[] nif)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(nif), System.Text.Encoding.Latin1);
            string Text() => System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())).TrimEnd('\0');
            r.BaseStream.Position = Array.IndexOf(nif, (byte)'\n') + 1;
            if (r.ReadUInt32() != 0x14020007) return []; // not a mesh of Skyrim's
            r.ReadBytes(5);
            var blocks = r.ReadInt32();
            if (r.ReadUInt32() is not (83 or 100)) return [];
            for (var i = 0; i < 3; i++) r.ReadBytes(r.ReadByte()); // author and export notes
            for (var types = r.ReadUInt16(); types > 0; types--) r.ReadBytes(r.ReadInt32());
            r.BaseStream.Position += blocks * 6L;
            var texts = r.ReadInt32();
            r.ReadInt32();
            return Enumerable.Range(0, texts).Select(_ => Text()).Where(t => t.EndsWith(".tri", StringComparison.OrdinalIgnoreCase))
                .Select(MorphPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception failure) when (failure is IOException or ArgumentException) { Core.Logging.NamLog.Failed(failure); return []; }
    }

    /// <summary>A body shape file as a mesh names it (from the meshes folder) -> its path under Data.</summary>
    internal static string MorphPath(string named)
    {
        var path = NormalizeDataPath(named);
        return path.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase) ? path : @"meshes\" + path;
    }

    /// <summary>Same as <see cref="Read(string)"/> for a .nif inside an archive.</summary>
    public static HashSet<string> ReadFromArchive(string archivePath, string relativePath)
    {
        var entry = ArchiveHelper.Find(archivePath, relativePath);
        if (entry == null) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var temp = Path.Combine(Path.GetTempPath(), "NAM faces", Guid.NewGuid().ToString("N") + ".nif");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
            using (var src = entry.AsStream())
            using (var dst = File.Create(temp))
                src.CopyTo(dst);
            return Read(temp);
        }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        finally
        {
            try { File.Delete(temp); } catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
        }
    }

    internal static string Normalize(string texturePath)
    {
        var p = NormalizeDataPath(texturePath);
        return p.StartsWith(@"textures\", StringComparison.OrdinalIgnoreCase) ? p : @"textures\" + p;
    }

    /// <summary>A path relative to the Data folder, with backslashes ("C:\...\Data\meshes\x.nif" → "meshes\x.nif").</summary>
    public static string NormalizeDataPath(string path)
    {
        var p = path.Replace('/', '\\').TrimStart('\\');
        var dataIdx = p.IndexOf(@"data\", StringComparison.OrdinalIgnoreCase);
        if (dataIdx >= 0 && (dataIdx == 0 || p[dataIdx - 1] == '\\')) p = p[(dataIdx + 5)..];
        return p;
    }
}
