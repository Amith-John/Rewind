using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Rewind.Core.Service;

namespace Rewind.App.Shell;

/// <summary>Gives .rewind files Rewind's icon, and opens them with Rewind. Only for the signed-in person.</summary>
internal static class FileType
{
    private const string Kind = "Rewind.Backup";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int what, int flags, nint item1, nint item2);

    public static void Register()
    {
        try
        {
            using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
            // The copy on this PC, because one on a backup drive or in Downloads may be gone tomorrow.
            var installed = Path.Combine(new RewindOptions().InstallFolder, "Rewind.exe");
            if (!Register(classes, File.Exists(installed) ? installed : Environment.ProcessPath!)) return;
            const int associationsChanged = 0x08000000;
            SHChangeNotify(associationsChanged, 0, 0, 0);
        }
        // Rewind works without it.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    /// <returns>False when everything was in place already.</returns>
    internal static bool Register(RegistryKey classes, string exe)
    {
        var changed = Set(classes, ".rewind", Kind);
        changed |= Set(classes, Kind, "Rewind backup");
        changed |= Set(classes, Kind + @"\DefaultIcon", $"\"{exe}\",0");
        changed |= Set(classes, Kind + @"\shell\open\command", $"\"{exe}\" \"%1\"");
        return changed;
    }

    private static bool Set(RegistryKey classes, string path, string value)
    {
        using var key = classes.CreateSubKey(path);
        if (key.GetValue(null) as string == value) return false;
        key.SetValue(null, value);
        return true;
    }
}
