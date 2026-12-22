using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using nifly;

namespace NpcAppearanceManager.Core.Build;

/// <summary>
/// Which record a face mesh was made for. The Creation Kit names every shape in a face mesh after the head part it
/// came from (hair, brows, eyes, the head and their extra parts), so the record whose head parts are the mesh's
/// shapes is the one the face belongs to. Placeholders without a model (an empty scar) leave no shape and don't count; the best
/// match wins rather than requiring every part.
/// </summary>
public static class FaceMeshParts
{
    /// <summary>The shape names in a face mesh, or null if it can't be read.</summary>
    public static HashSet<string>? ShapeNames(string nifPath)
    {
        try
        {
            if (!File.Exists(nifPath)) return null;
            using var nif = new NifFile();
            if (nif.Load(nifPath) != 0) return null;
            var names = nif.GetShapes().Select(s => s.name.get()).Where(n => !string.IsNullOrEmpty(n));
            return new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure);
            return null;
        }
    }

    /// <summary>
    /// The hair colour a face mesh was made with: the Creation Kit stores the NPC's hair colour in each hair shape of
    /// its face mesh. Null when the mesh has no hair shape or can't be read.
    /// </summary>
    public static System.Drawing.Color? HairTint(string nifPath)
    {
        try
        {
            using var nif = new NifFile();
            if (nif.Load(nifPath) != 0) return null;
            var header = nif.GetHeader();
            for (uint id = 0; id < header.GetNumBlocks(); id++)
            {
                if (header.GetBlockById(id) is not BSLightingShaderProperty shader || shader.bslspShaderType != HairTintShader) continue;
                using var tint = shader.hairTintColor;
                static int Byte(float value) => (int)Math.Round(Math.Clamp(value, 0f, 1f) * 255);
                return System.Drawing.Color.FromArgb(Byte(tint.x), Byte(tint.y), Byte(tint.z));
            }
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure);
            // An unusual mesh: no colour from it.
        }
        return null;
    }

    private const uint HairTintShader = 6;

    /// <summary>
    /// The hair colour each hair-tinted shape of a face mesh is drawn with (shape name -> colour): the game paints the
    /// colour stored in the mesh, shape by shape. Null when the mesh can't be read.
    /// </summary>
    public static Dictionary<string, System.Drawing.Color>? ShapeHairTints(string nifPath)
    {
        try
        {
            using var nif = new NifFile();
            if (nif.Load(nifPath) != 0) return null;
            var tints = new Dictionary<string, System.Drawing.Color>(StringComparer.OrdinalIgnoreCase);
            var header = nif.GetHeader();
            foreach (var shape in nif.GetShapes())
            {
                var name = shape.name.get();
                using var reference = shape.ShaderPropertyRef();
                if (string.IsNullOrEmpty(name) || header.GetBlockById(reference.index) is not BSLightingShaderProperty shader || shader.bslspShaderType != HairTintShader) continue;
                using var tint = shader.hairTintColor;
                static int Byte(float value) => (int)Math.Round(Math.Clamp(value, 0f, 1f) * 255);
                tints[name] = System.Drawing.Color.FromArgb(Byte(tint.x), Byte(tint.y), Byte(tint.z));
            }
            return tints;
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure);
            return null;
        }
    }

    /// <summary>How well a record fits a face mesh: its head parts that are shapes, minus those that aren't.</summary>
    public static int Score(INpcGetter npc, IReadOnlySet<string> shapes, ILinkCache linkCache) =>
        Score(npc, shapes, key => linkCache.TryResolve<IHeadPartGetter>(key, out var part) ? part : null);

    /// <inheritdoc cref="Score(INpcGetter, IReadOnlySet{string}, ILinkCache)"/>
    public static int Score(INpcGetter npc, IReadOnlySet<string> shapes, Func<FormKey, IHeadPartGetter?> headPart)
    {
        int score = 0;
        foreach (var link in npc.HeadParts)
        {
            if (link.IsNull) continue;
            if (headPart(link.FormKey) is not { } part) { score--; continue; }
            // Placeholders like "no scar" or "no beard" have no model, so they never become a shape.
            if (string.IsNullOrEmpty(part.Model?.File.DataRelativePath.Path)) continue;
            score += part.EditorID is { } id && shapes.Contains(id) ? 1 : -1;
        }
        return score;
    }

    /// <summary>
    /// The candidate that fits the face best (the first one on a tie, so put the preferred versions first), or
    /// default when every one has more head parts missing from the face than in it. A record with no head parts
    /// of its own (it uses its race's) fits a face made from those defaults.
    /// </summary>
    public static T? Best<T>(IEnumerable<T> candidates, Func<T, INpcGetter> record, IReadOnlySet<string> shapes, ILinkCache linkCache) =>
        Best(candidates, record, shapes, key => linkCache.TryResolve<IHeadPartGetter>(key, out var part) ? part : null);

    /// <inheritdoc cref="Best{T}(IEnumerable{T}, Func{T, INpcGetter}, IReadOnlySet{string}, ILinkCache)"/>
    public static T? Best<T>(IEnumerable<T> candidates, Func<T, INpcGetter> record, IReadOnlySet<string> shapes, Func<FormKey, IHeadPartGetter?> headPart)
    {
        T? best = default;
        int bestScore = -1;
        foreach (var c in candidates)
        {
            var score = Score(record(c), shapes, headPart);
            if (score > bestScore) { best = c; bestScore = score; }
        }
        return best;
    }
}
