using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mutagen.Bethesda.Plugins;
using Noggog;

namespace BindingPoiGen;

/// <summary>Reads, merges and writes Binding's PapyrusUtil JsonUtil files (sections float/form/int/string).</summary>
public sealed class PoiFile
{
    public SortedDictionary<string, double> Float = new(StringComparer.Ordinal);
    public SortedDictionary<string, string> Form = new(StringComparer.Ordinal);
    public SortedDictionary<string, long> Int = new(StringComparer.Ordinal);
    public SortedDictionary<string, string> String = new(StringComparer.Ordinal);
    public JsonObject Other = new();   // any other section (lists etc.) is kept as-is

    public int PoiCount => (int)Int.GetValueOrDefault("poi_count");

    public static PoiFile Read(string path)
    {
        var f = new PoiFile();
        var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })!.AsObject();
        foreach (var (section, node) in root)
        {
            if (node is not JsonObject o) { f.Other[section] = node?.DeepClone(); continue; }
            switch (section)
            {
                case "float": foreach (var (k, v) in o) f.Float[k] = v!.GetValue<double>(); break;
                case "form": foreach (var (k, v) in o) f.Form[k] = v!.ToString(); break;
                case "int": foreach (var (k, v) in o) f.Int[k] = (long)v!.GetValue<double>(); break;
                case "string": foreach (var (k, v) in o) f.String[k] = v!.ToString(); break;
                default: f.Other[section] = o.DeepClone(); break;
            }
        }
        return f;
    }

    /// <summary>"0x01a700|Skyrim.esm" -> (0x1A700, "skyrim.esm"); "0" or junk -> null</summary>
    public static (uint id, string plugin)? ParseForm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var bar = s.IndexOf('|');
        if (bar < 0) return null;
        var hex = s[..bar].Trim();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)) return null;
        return (id & 0xFFFFFF, s[(bar + 1)..].Trim().ToLowerInvariant());
    }

    public static string FormString(FormKey fk) => $"0x{fk.ID:x}|{fk.ModKey.FileName}";

    /// <summary>Fill in the per-POI keys Binding's own editor writes, so hand-written/older files look the same.</summary>
    public void Normalize()
    {
        for (int i = 0; i < PoiCount; i++)
        {
            Int.TryAdd($"{i}_deleted", 0);
            Int.TryAdd($"{i}_fixed_leash", 0);
            Int.TryAdd($"{i}_use_door", 0);
            Int.TryAdd($"{i}_use_exit", 0);
            String.TryAdd($"{i}_npc_name", "");
            String.TryAdd($"{i}_poi_name", $"Point {i}");
            Form.TryAdd($"{i}_door_ref", "0");
        }
    }

    public void AddPoi(Poi p)
    {
        int i = PoiCount;
        Float[$"{i}_x_pos"] = p.Pos.X;
        Float[$"{i}_y_pos"] = p.Pos.Y;
        Float[$"{i}_z_pos"] = p.Pos.Z;
        Form[$"{i}_door_ref"] = p.Door is { } d ? FormString(d) : "0";
        Int[$"{i}_deleted"] = 0;
        Int[$"{i}_fixed_leash"] = 0;
        Int[$"{i}_use_door"] = p.UseDoor ? 1 : 0;
        Int[$"{i}_use_exit"] = 0;
        String[$"{i}_npc_name"] = p.NpcName;
        String[$"{i}_poi_name"] = p.Name;
        Int["poi_count"] = i + 1;
    }

    /// <summary>Is a generated POI already covered by an existing entry (same door, or within radius — deleted ones
    /// included, so a POI the user deleted in-game is not brought back)?</summary>
    public string? Covers(Poi p, float radius, int existingCount)
    {
        var door = p.Door is { } d ? ((uint)d.ID, d.ModKey.FileName.String.ToLowerInvariant()) : ((uint, string)?)null;
        for (int i = 0; i < PoiCount; i++)
        {
            var name = String.GetValueOrDefault($"{i}_poi_name", $"#{i}");
            bool old = i < existingCount;   // the radius test only applies to entries that were there before this run
            if (door != null && ParseForm(Form.GetValueOrDefault($"{i}_door_ref")) is { } ex && ex == door.Value)
                return $"same door as existing #{i} \"{name}\"";
            if (Float.TryGetValue($"{i}_x_pos", out var x) && Float.TryGetValue($"{i}_y_pos", out var y))
            {
                var dist = Math.Sqrt((x - p.Pos.X) * (x - p.Pos.X) + (y - p.Pos.Y) * (y - p.Pos.Y));
                if (old && dist < radius) return $"{dist:F0} units from existing #{i} \"{name}\"";
            }
        }
        return null;
    }

    public void Write(string path)
    {
        // PapyrusUtil-like layout: tabs, " : ", keys sorted
        var sb = new StringBuilder();
        sb.Append("{\n");
        var parts = new List<string>();
        static string Q(string s) => JsonSerializer.Serialize(s, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        string Section<T>(string name, SortedDictionary<string, T> d, Func<T, string> fmt) =>
            $"\t{Q(name)} : \n\t{{\n" + string.Join(",\n", d.Select(kv => $"\t\t{Q(kv.Key)} : {fmt(kv.Value)}")) + "\n\t}";
        if (Float.Count > 0) parts.Add(Section("float", Float, v => v.ToString("R", CultureInfo.InvariantCulture)));
        if (Form.Count > 0) parts.Add(Section("form", Form, Q));
        if (Int.Count > 0) parts.Add(Section("int", Int, v => v.ToString(CultureInfo.InvariantCulture)));
        if (String.Count > 0) parts.Add(Section("string", String, Q));
        foreach (var (k, v) in Other)
            parts.Add($"\t{Q(k)} : " + (v?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "null"));
        sb.Append(string.Join(",\n", parts));
        sb.Append("\n}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
