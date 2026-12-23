using System.Text;
using System.Text.RegularExpressions;

namespace BindingPoiGen;

/// <summary>One active plugin: where its file is and which folder holds its Strings/BSAs.</summary>
public sealed record PluginFile(string FileName, string Path, string AssetFolder);

/// <summary>What the generator needs from a mod setup: the active plugins in load order,
/// and the existing Binding POI files (to merge with) by file name.</summary>
public sealed class SetupSource
{
    public required string Description { get; init; }
    public required List<PluginFile> Plugins { get; init; }
    public required Dictionary<string, List<string>> ExistingPoiFiles { get; init; }   // "location_X_Y.json" -> every copy, highest priority first
    public required string GameDataFolder { get; init; }
    public string? DefaultOutput { get; init; }   // MO2 only: the mod folder to write when --out is not given
}

public static class Sources
{
    public const string PoiRelDir = @"SKSE\Plugins\StorageUtilData\bindingupdated";

    public const string ReportName = "BindingPoiGen_report.txt";
    const string DefaultModName = "Binding POIs - Generated";

    static readonly string[] BaseMasters =
        { "Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm" };

    static bool IsPluginName(string n) =>
        n.EndsWith(".esp", StringComparison.OrdinalIgnoreCase) ||
        n.EndsWith(".esm", StringComparison.OrdinalIgnoreCase) ||
        n.EndsWith(".esl", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- MO2

    /// <summary>Reads an MO2 instance straight from disk (no VFS needed): modlist.txt priority,
    /// loadorder.txt/plugins.txt, mod folders, overwrite, game Data.</summary>
    public static SetupSource FromMo2(string instanceDir, string? profileName)
    {
        var ini = Path.Combine(instanceDir, "ModOrganizer.ini");
        if (!File.Exists(ini)) throw new UserError($"No ModOrganizer.ini in {instanceDir}");
        var settings = ReadMo2Ini(ini);

        string Get(string key, string def)
        {
            if (!settings.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v)) return def;
            return v;
        }
        string baseDir = Get("base_directory", instanceDir).Replace("%BASE_DIR%", instanceDir);
        string Expand(string p) => Path.GetFullPath(p.Replace("%BASE_DIR%", baseDir), baseDir);

        string gamePath = Get("gamePath", "");
        if (gamePath == "") throw new UserError("ModOrganizer.ini has no gamePath");
        string modsDir = Expand(Get("mod_directory", Path.Combine(baseDir, "mods")));
        string profilesDir = Expand(Get("profiles_directory", Path.Combine(baseDir, "profiles")));
        string overwriteDir = Expand(Get("overwrite_directory", Path.Combine(baseDir, "overwrite")));
        profileName ??= Get("selected_profile", "Default");
        string profileDir = Path.Combine(profilesDir, profileName);
        if (!Directory.Exists(profileDir)) throw new UserError($"MO2 profile not found: {profileDir}");
        string gameData = Path.Combine(gamePath, "Data");

        // modlist.txt: first line = highest priority. '+' enabled, '-' disabled, '*' unmanaged.
        var enabledMods = new List<string>();
        foreach (var raw in File.ReadAllLines(Path.Combine(profileDir, "modlist.txt")))
        {
            if (raw.Length < 2 || raw[0] == '#') continue;
            if (raw[0] != '+') continue;
            var name = raw[1..];
            if (name.EndsWith("_separator")) continue;
            var dir = Path.Combine(modsDir, name);
            if (Directory.Exists(dir)) enabledMods.Add(dir);
        }
        // highest priority first: overwrite, then mods top→bottom, then game Data
        var roots = new List<string> { overwriteDir };
        roots.AddRange(enabledMods);
        roots.Add(gameData);

        var pluginIndex = new Dictionary<string, (string path, string folder)>(StringComparer.OrdinalIgnoreCase);
        var poiIndex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var f in Directory.EnumerateFiles(root))
            {
                var n = Path.GetFileName(f);
                if (IsPluginName(n) && !pluginIndex.ContainsKey(n)) pluginIndex[n] = (f, root);
            }
            var poiDir = Path.Combine(root, PoiRelDir);
            if (Directory.Exists(poiDir))
                foreach (var f in Directory.EnumerateFiles(poiDir, "location_*.json"))
                {
                    // inside MO2's virtual file system the game's Data folder shows the mods' files again
                    if (root == gameData && Mo2Host.IsHooked && poiIndex.ContainsKey(Path.GetFileName(f))) continue;
                    (poiIndex.TryGetValue(Path.GetFileName(f), out var l) ? l : poiIndex[Path.GetFileName(f)] = new()).Add(f);
                }
        }

        // active plugins: plugins.txt '*' lines + implicit base masters + Creation Club list
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in File.ReadAllLines(Path.Combine(profileDir, "plugins.txt")))
            if (l.StartsWith('*')) active.Add(l[1..].Trim());
        foreach (var m in BaseMasters) active.Add(m);
        foreach (var cc in ReadCcList(gamePath)) active.Add(cc);

        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loPath = Path.Combine(profileDir, "loadorder.txt");
        IEnumerable<string> loLines = File.Exists(loPath) ? File.ReadAllLines(loPath) : Array.Empty<string>();
        var plLines = File.ReadAllLines(Path.Combine(profileDir, "plugins.txt")).Select(l => l.TrimStart('*'));
        foreach (var raw in BaseMasters.Concat(loLines).Concat(plLines))
        {
            var n = raw.Trim();
            if (n.Length == 0 || n.StartsWith('#')) continue;
            if (!active.Contains(n) || !seen.Add(n)) continue;
            order.Add(n);
        }

        var plugins = new List<PluginFile>();
        foreach (var n in order)
        {
            if (!pluginIndex.TryGetValue(n, out var hit))
            {
                if (BaseMasters.Contains(n, StringComparer.OrdinalIgnoreCase) || plLines.Contains(n, StringComparer.OrdinalIgnoreCase))
                    Log.Warn($"active plugin not found in any enabled mod: {n}");
                continue;
            }
            plugins.Add(new PluginFile(Path.GetFileName(hit.path), hit.path, hit.folder));
        }
        // ESM/ESL-flagged and .esm files load before regular ones; MO2's loadorder.txt already respects that.

        return new SetupSource
        {
            Description = $"MO2 instance {instanceDir}, profile '{profileName}' ({plugins.Count} active plugins, {enabledMods.Count} enabled mods)",
            Plugins = plugins,
            ExistingPoiFiles = poiIndex,
            GameDataFolder = gameData,
            // the report marks the mod an earlier run wrote, whatever the user called it
            DefaultOutput = enabledMods.FirstOrDefault(m => File.Exists(Path.Combine(m, ReportName)))
                            ?? Path.Combine(modsDir, DefaultModName),
        };
    }

    static IEnumerable<string> ReadCcList(string gamePath)
    {
        var ccc = Path.Combine(gamePath, "Skyrim.ccc");
        if (!File.Exists(ccc)) yield break;
        foreach (var l in File.ReadAllLines(ccc))
            if (l.Trim().Length > 0) yield return l.Trim();
    }

    /// <summary>Minimal reader for the keys we need; handles MO2's @ByteArray(...) and doubled backslashes.</summary>
    static Dictionary<string, string> ReadMo2Ini(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var l = raw.Trim();
            if (l.StartsWith('[')) { section = l.Trim('[', ']'); continue; }
            int eq = l.IndexOf('=');
            if (eq <= 0) continue;
            if (section != "General" && section != "Settings") continue;
            var key = l[..eq];
            var val = l[(eq + 1)..];
            var m = Regex.Match(val, @"^@ByteArray\((.*)\)$");
            if (m.Success) val = m.Groups[1].Value;
            val = val.Replace(@"\\", @"\");
            d.TryAdd(key, val);
        }
        return d;
    }

    // ---------------------------------------------------------------- plain Data folder (Vortex, manual)

    public static SetupSource FromDataFolder(string dataFolder, string? pluginsTxt)
    {
        if (!Directory.Exists(dataFolder)) throw new UserError($"Data folder not found: {dataFolder}");
        pluginsTxt ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Skyrim Special Edition", "Plugins.txt");
        if (!File.Exists(pluginsTxt)) throw new UserError($"plugins.txt not found: {pluginsTxt} (pass --plugins)");

        var gameDir = Directory.GetParent(dataFolder)!.FullName;
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string n) { if (seen.Add(n)) order.Add(n); }
        foreach (var m in BaseMasters) Add(m);
        foreach (var cc in ReadCcList(gameDir)) Add(cc);
        foreach (var l in File.ReadAllLines(pluginsTxt))
            if (l.StartsWith('*')) Add(l[1..].Trim());

        var plugins = new List<PluginFile>();
        foreach (var n in order)
        {
            var p = Path.Combine(dataFolder, n);
            if (File.Exists(p)) plugins.Add(new PluginFile(n, p, dataFolder));
        }
        // the game loads masters (ESM flag / .esm / .esl) before regular plugins; plugins.txt order is the
        // user's order inside each class, which is what LOOT/Vortex write, so keep it.

        var poi = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var poiDir = Path.Combine(dataFolder, PoiRelDir);
        if (Directory.Exists(poiDir))
            foreach (var f in Directory.EnumerateFiles(poiDir, "location_*.json"))
                poi[Path.GetFileName(f)] = new() { f };

        return new SetupSource
        {
            Description = $"Data folder {dataFolder} with {pluginsTxt} ({plugins.Count} active plugins)",
            Plugins = plugins,
            ExistingPoiFiles = poi,
            GameDataFolder = dataFolder,
        };
    }
}

public sealed class UserError(string msg) : Exception(msg);

public static class Log
{
    public static bool Verbose;
    public static void Info(string s) => Console.WriteLine(s);
    public static void Warn(string s) { Console.ForegroundColor = ConsoleColor.Yellow; Console.WriteLine("WARN: " + s); Console.ResetColor(); }
    public static void Debug(string s) { if (Verbose) Console.WriteLine("  " + s); }
}
