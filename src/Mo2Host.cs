using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace BindingPoiGen;

/// <summary>Detects being started from Mod Organizer 2 (as one of its executables) and finds the instance.</summary>
public static class Mo2Host
{
    static readonly string? HookDll = FindHookDll();

    /// <summary>MO2 injects its virtual file system (usvfs) into everything it starts. Vortex does not use it.</summary>
    public static bool IsHooked => HookDll != null;

    /// <summary>The folder with the running instance's ModOrganizer.ini, picked the way MO2 does:
    /// portable.txt locks MO2 to its own folder; else the current instance from the registry; else its own folder.</summary>
    public static string? FindInstance()
    {
        if (HookDll == null) return null;
        var mo2Dir = Path.GetDirectoryName(HookDll)!;
        if (!File.Exists(Path.Combine(mo2Dir, "portable.txt")))
        {
            var name = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Mod Organizer Team\Mod Organizer", "CurrentInstance", null) as string;
            if (!string.IsNullOrWhiteSpace(name))
            {
                // a name under %LOCALAPPDATA%\ModOrganizer, or a full path (Path.Combine then keeps the path)
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModOrganizer", name);
                return HasIni(dir) ? dir : null;
            }
        }
        return HasIni(mo2Dir) ? mo2Dir : null;
    }

    static bool HasIni(string dir) => File.Exists(Path.Combine(dir, "ModOrganizer.ini"));

    static string? FindHookDll()
    {
        var module = GetModuleHandle("usvfs_x64.dll");
        if (module == 0) return null;
        var path = new StringBuilder(32768);
        return GetModuleFileName(module, path, path.Capacity) > 0 ? path.ToString() : null;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    static extern nint GetModuleHandle(string name);

    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "GetModuleFileNameW")]
    static extern int GetModuleFileName(nint module, StringBuilder path, int size);
}
