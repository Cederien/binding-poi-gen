using System.Diagnostics;
using System.Text;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Installs;

namespace BindingPoiGen;

public static class Program
{
    const string Help = """
        BindingPoiGen - generates point-of-interest files for Binding's leash walks
        (SKSE\Plugins\StorageUtilData\bindingupdated\location_<Location>_<Worldspace>.json)
        from YOUR load order: every shop, inn, temple, palace, guild hall... door in a town,
        with the spot in front of the door as the walk target, plus the city gates.

        Usage:
          BindingPoiGen --mo2 "C:\Modding\MO2" [--profile "My Profile"] [options]
              reads an MO2 instance directly from disk (MO2 does not need to be running)
          BindingPoiGen [options]
              added to MO2 as an executable: finds the instance and the selected profile by itself
          BindingPoiGen [--data "...\Skyrim Special Edition\Data"] [--plugins "...\Plugins.txt"] [options]
              Vortex / manual installs

        Options:
          --out <folder>        output mod folder (default with MO2: the enabled mod an earlier run wrote,
                                else mods\Binding POIs - Generated; without MO2: .\Binding POIs - Generated)
          --walled-cities       only Whiterun, Solitude, Windhelm, Markarth, Riften
          --worldspaces A,B     only these worldspaces (editor IDs, e.g. WhiterunWorld,Tamriel)
          --include-houses      also private homes
          --include-barracks    also guard barracks
          --gates-use-door      walking to a city gate also goes through it (default: stop at the gate)
          --no-merge            ignore existing location files instead of merging into them
          --merge-radius <n>    a generated POI closer than this to an existing one is skipped (default 400)
          --no-pause            do not wait for Enter at the end (it waits when double-clicked or started by MO2)
          --verbose
        """;

    public static int Main(string[] args)
    {
        // double-clicked or started by MO2: the console window would close with the result still unread
        bool pause = (args.Length == 0 || Mo2Host.IsHooked) && !Console.IsInputRedirected
                     && !args.Contains("--no-pause", StringComparer.OrdinalIgnoreCase);
        try { return Run(args); }
        catch (UserError e) { Log.Warn(e.Message); Console.WriteLine(); Console.WriteLine(Help); return 2; }
        catch (Exception e) { Console.WriteLine(e); return 1; }
        finally
        {
            if (pause) { Console.WriteLine("\nPress Enter to close."); Console.ReadLine(); }
        }
    }

    static int Run(string[] args)
    {
        string? mo2 = null, profile = null, data = null, plugins = null, outDir = null;
        bool noMerge = false;
        float mergeRadius = 400;
        var opt = new GenOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new UserError($"{args[i]} needs a value");
            switch (args[i].ToLowerInvariant())
            {
                case "--mo2": mo2 = Next(); break;
                case "--profile": profile = Next(); break;
                case "--data": data = Next(); break;
                case "--plugins": plugins = Next(); break;
                case "--out": outDir = Next(); break;
                case "--walled-cities":
                    opt.WorldspaceFilter = new(StringComparer.OrdinalIgnoreCase) { "WhiterunWorld", "SolitudeWorld", "WindhelmWorld", "MarkarthWorld", "RiftenWorld" };
                    break;
                case "--worldspaces":
                    opt.WorldspaceFilter = new(Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
                    break;
                case "--include-houses": opt.IncludeHouses = true; break;
                case "--include-barracks": opt.IncludeBarracks = true; break;
                case "--gates-use-door": opt.GatesUseDoor = true; break;
                case "--no-merge": noMerge = true; break;
                case "--merge-radius": mergeRadius = float.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--no-pause": break;   // handled in Main
                case "--verbose": Log.Verbose = true; break;
                case "-h": case "--help": case "/?": Console.WriteLine(Help); return 0;
                default: throw new UserError($"unknown option {args[i]}");
            }
        }

        // started from MO2: read that instance from disk like --mo2 does. The virtual Data folder would only
        // show the winning copy of each POI file, which is this tool's own output once that mod is enabled.
        if (mo2 == null && data == null && Mo2Host.IsHooked)
            mo2 = Mo2Host.FindInstance() ?? throw new UserError(
                "Started from MO2, but could not tell which instance. Add --mo2 \"<instance folder>\" to the executable's arguments.");

        SetupSource src;
        if (mo2 != null) src = Sources.FromMo2(Path.GetFullPath(mo2), profile);
        else
        {
            if (data == null)
            {
                if (!GameLocations.TryGetDataFolder(GameRelease.SkyrimSE, out var d))
                    throw new UserError("Could not find Skyrim SE. Pass --data or --mo2.");
                data = d.Path;
            }
            src = Sources.FromDataFolder(data, plugins);
        }
        outDir = Path.GetFullPath(outDir ?? src.DefaultOutput ?? "Binding POIs - Generated");
        Log.Info(src.Description);

        var sw = Stopwatch.StartNew();
        var (lo, handles) = Loader.Load(src);
        Log.Info($"opened {lo.Count} plugins in {sw.Elapsed.TotalSeconds:F0}s");

        var groups = new Generator(lo, opt).Run();
        Log.Info($"generation done after {sw.Elapsed.TotalSeconds:F0}s");

        var report = new StringBuilder();
        report.AppendLine($"BindingPoiGen {typeof(Program).Assembly.GetName().Version} - {DateTime.Now:yyyy-MM-dd HH:mm}");
        report.AppendLine(src.Description);
        report.AppendLine();
        var poiDir = Path.Combine(outDir, Sources.PoiRelDir);
        foreach (var g in groups)
        {
            report.AppendLine($"== {g.FileName}");
            PoiFile file;
            string mergedFrom = "";
            // merge into the highest-priority copy that is not this tool's own output: an earlier run in the
            // output folder (it wins once that mod is enabled), or ESLifier's FormID-remapped copy of it.
            // In-game edits in Overwrite are the user's and are merged.
            string? existing = null;
            if (!noMerge && src.ExistingPoiFiles.TryGetValue(g.FileName, out var copies))
                foreach (var c in copies)
                {
                    if (IsUnder(c, outDir)) continue;
                    if (c.Contains(@"\ESLifier Output\", StringComparison.OrdinalIgnoreCase)) { report.AppendLine($"   (ignored ESLifier's copy {c})"); continue; }
                    existing = c; break;
                }
            if (existing != null)
            {
                file = PoiFile.Read(existing);
                mergedFrom = existing;
            }
            else file = new PoiFile();
            int before = file.PoiCount;
            file.Normalize();

            if (mergedFrom != "") report.AppendLine($"   merged into existing file ({before} POIs kept as they were): {mergedFrom}");
            int added = 0;
            foreach (var p in g.Pois)
            {
                var covered = file.Covers(p, mergeRadius, before);
                if (covered != null) { report.AppendLine($"   = {p.Name}: already there ({covered})"); continue; }
                file.AddPoi(p);
                added++;
                report.AppendLine($"   + #{file.PoiCount - 1} {p.Name}" + (p.NpcName != "" ? $"  [npc: {p.NpcName}]" : "") +
                                  $"  door {p.Door?.ToString() ?? "-"}{(p.UseDoor ? "" : " (not entered)")}  ({p.Pos.X:F0}, {p.Pos.Y:F0}, {p.Pos.Z:F0})  - {p.Why}");
            }
            foreach (var s in g.Skipped) report.AppendLine($"   - skipped {s}");
            file.Write(Path.Combine(poiDir, g.FileName));
            Log.Info($"  {g.FileName}: {before} existing + {added} new = {file.PoiCount} POIs");
            report.AppendLine();
        }
        Directory.CreateDirectory(outDir);
        var reportPath = Path.Combine(outDir, Sources.ReportName);
        File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
        Log.Info($"wrote {groups.Count} file(s) to {poiDir}");
        Log.Info($"report: {reportPath}");
        if (mo2 != null) Log.Info($"In MO2, make sure the mod '{Path.GetFileName(outDir)}' is enabled and wins over BindingUpdated.");
        foreach (var h in handles) h.Dispose();
        return 0;
    }

    static bool IsUnder(string file, string dir) =>
        Path.GetFullPath(file).StartsWith(Path.GetFullPath(dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
