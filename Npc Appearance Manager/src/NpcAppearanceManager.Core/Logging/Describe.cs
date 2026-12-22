using System.Collections;
using System.Globalization;
using System.Reflection;

namespace NpcAppearanceManager.Core.Logging;

/// <summary>
/// Everything an object holds, as one line for NAM.log: each of its public values that isn't empty (false, none, 0, ""),
/// by name. Read from the object itself, so a value added to NAM later is written without changing the logger.
/// Values NAM decided (the face the game shows and why, a tile's border, "In use") are kept on these objects, so writing
/// them writes the decisions.
/// </summary>
public static class Describe
{
    private const int MaxItems = 12;

    /// <summary>The object's values, leaving out <paramref name="skip"/> (written on their own lines).</summary>
    /// <summary>
    /// The object's values, leaving out <paramref name="skip"/>: its own by name ("Entry"), or any object's by type and name
    /// ("FaceFiles.HasNif"), for what's written elsewhere or is only on-screen wording.
    /// </summary>
    public static string Of(object? value, params string[] skip) => value == null ? "none" : Object(value, depth: 2, skip, top: true);

    // How a NAM object inside another is named (a face by its mod): its first value of these.
    private static readonly string[] NameProperties = ["Name", "ModName", "DisplayName"];

    /// <summary>Whether a value of this type is written (false: left out, like pictures, commands and actions).</summary>
    public static bool Writes(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (typeof(Delegate).IsAssignableFrom(type) || typeof(Task).IsAssignableFrom(type)) return false;
        if (type.GetInterfaces().Any(i => i.FullName == "System.Windows.Input.ICommand") || type.FullName == "System.Windows.Input.ICommand") return false;
        for (var t = type; t != null; t = t.BaseType)
            if (t.FullName is "System.Windows.Media.ImageSource" or "System.Windows.DependencyObject" or "System.Threading.CancellationTokenSource") return false;
        return true;
    }

    private static string? Value(object? value, int depth, string[] skip)
    {
        switch (value)
        {
            case null: return null;
            case string s: return s.Length == 0 ? null : "\"" + Short(s) + "\"";
            case bool b: return b ? "yes" : null;
            case Enum e: return Convert.ToInt64(e, CultureInfo.InvariantCulture) == 0 ? null : e.ToString();  // the first one is "none"
            case IFormattable f when value.GetType().IsPrimitive || value is decimal:
                return f.ToString(null, CultureInfo.InvariantCulture) is "0" ? null : f.ToString(null, CultureInfo.InvariantCulture);
            case IDictionary map:
                var pairs = new List<string>();
                foreach (DictionaryEntry pair in map)
                    if (pairs.Count < MaxItems) pairs.Add($"{Short(pair.Key.ToString() ?? "")}: {Value(pair.Value, depth - 1, skip) ?? "none"}");
                return map.Count == 0 ? null : "{" + string.Join(", ", pairs) + (map.Count > MaxItems ? $", +{map.Count - MaxItems} more" : "") + "}";
            case IEnumerable list:
                var items = new List<string>();
                var count = 0;
                string? kind = null;
                var allBare = true;
                foreach (var item in list)
                {
                    count++;
                    var text = Value(item, depth - 1, skip) ?? "none";
                    kind ??= item?.GetType().Name;
                    allBare &= item != null && text == item.GetType().Name;
                    if (count <= MaxItems) items.Add(text);
                }
                if (count == 0) return null;
                // Items with nothing to say but their kind: how many.
                if (allBare) return $"{count} × {kind}";
                return "[" + string.Join(", ", items) + (count > MaxItems ? $", +{count - MaxItems} more" : "") + "]";
        }
        if (!Writes(value.GetType())) return null;
        var type = value.GetType();
        var isRecord = type.GetMethod("<Clone>$") != null;
        // A value that says how it's written (a form ID, a mod by its name) is written that way; a NAM object inside
        // another by its name (a face by its mod); the rest with their own values.
        if (!isRecord && type.GetMethod("ToString", Type.EmptyTypes)?.DeclaringType != typeof(object)) return value.ToString();
        if (IsNams(type) && (!isRecord || depth <= 0))
            foreach (var name in NameProperties)
                if (type.GetProperty(name)?.GetValue(value) is string { Length: > 0 } text) return "\"" + text + "\"";
        if (!IsNams(type) || depth <= 0) return type.Name;
        return "{" + Object(value, depth, skip, top: false) + "}";
    }

    // A file in a mod by its place from the mods folder ("mods\Some Mod\facegeom\..."), or the game's Data folder.
    private static string Short(string text)
    {
        if (text.Length < 3 || text[1] != ':' || text[2] != '\\') return text;
        var at = text.LastIndexOf(@"\mods\", StringComparison.OrdinalIgnoreCase);
        if (at < 0) at = text.LastIndexOf(@"\Data\", StringComparison.OrdinalIgnoreCase);
        if (at >= 0) text = text[(at + 1)..];
        return text.Replace(@"meshes\actors\character\facegendata\", "", StringComparison.OrdinalIgnoreCase)
            .Replace(@"textures\actors\character\facegendata\", "", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNams(Type type) => type.Namespace?.StartsWith("NpcAppearanceManager", StringComparison.Ordinal) == true;

    private static string Object(object value, int depth, string[] skip, bool top)
    {
        var parts = new List<string>();
        var written = new HashSet<string>();
        var type = value.GetType();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || !Writes(property.PropertyType)) continue;
            if (top && skip.Contains(property.Name) || skip.Contains(type.Name + "." + property.Name)) continue;
            string? text;
            try { text = Value(property.GetValue(value), depth - 1, skip); }
            catch (Exception failure) { text = "(can't be read: " + (failure.InnerException ?? failure).Message + ")"; /* expected: written in its place */ }
            // A name or text already on the line (a key that's the mod's name again) isn't written twice; short values
            // ("yes", a number) always are.
            if (text != null && (text.Length < 12 || written.Add(text))) parts.Add(property.Name + " " + text);
        }
        return string.Join("; ", parts);
    }
}
