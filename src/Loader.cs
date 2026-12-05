using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;

namespace BindingPoiGen;

public static class Loader
{
    /// <summary>TES4 header flags: 0x1 = ESM, 0x200 = ESL (light).</summary>
    static MasterStyle ReadMasterStyle(string path)
    {
        using var fs = File.OpenRead(path);
        Span<byte> buf = stackalloc byte[12];
        if (fs.Read(buf) < 12) throw new UserError($"Not a plugin: {path}");
        if (buf[0] != 'T' || buf[1] != 'E' || buf[2] != 'S' || buf[3] != '4') throw new UserError($"Not a TES4 plugin: {path}");
        uint flags = BitConverter.ToUInt32(buf.Slice(8, 4));
        bool light = (flags & 0x200) != 0 || path.EndsWith(".esl", StringComparison.OrdinalIgnoreCase);
        return light ? MasterStyle.Small : MasterStyle.Full;
    }

    public static (LoadOrder<IModListingGetter<ISkyrimModGetter>> lo, List<IDisposable> handles) Load(SetupSource src)
    {
        var styles = new List<KeyedMasterStyle>();
        foreach (var p in src.Plugins)
            styles.Add(new KeyedMasterStyle(ModKey.FromFileName(p.FileName), ReadMasterStyle(p.Path)));
        var stylesArr = styles.ToArray();

        var listings = new List<IModListingGetter<ISkyrimModGetter>>();
        var handles = new List<IDisposable>();
        int i = 0;
        foreach (var p in src.Plugins)
        {
            i++;
            if (i % 250 == 0) Log.Info($"  opened {i}/{src.Plugins.Count} plugins");
            try
            {
                var modPath = new ModPath(ModKey.FromFileName(p.FileName), p.Path);
                var mod = SkyrimMod.Create(SkyrimRelease.SkyrimSE)
                    .FromPath(modPath)
                    .WithKnownMasters(stylesArr)
                    .WithStringsFolder(Path.Combine(p.AssetFolder, "Strings"))
                    .WithBsaFolder(p.AssetFolder)
                    .Construct();
                handles.Add(mod);
                listings.Add(new ModListing<ISkyrimModGetter>(mod, true, null));
            }
            catch (Exception e)
            {
                Log.Warn($"could not read {p.FileName}: {e.Message}");
            }
        }
        return (new LoadOrder<IModListingGetter<ISkyrimModGetter>>(listings), handles);
    }
}
