using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Rewind.Core.Apps;

/// <summary>Finds the real winget. Starting it by name alone could run a look-alike as administrator.</summary>
public static partial class WingetLocator
{
    private const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    /// <summary>Null when App Installer isn't on this PC.</summary>
    public static string? Find()
    {
        using var packages = Registry.CurrentUser.OpenSubKey(Packages);
        if (packages is null) return null;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var name in packages.GetSubKeyNames().Where(name => name.StartsWith("Microsoft.DesktopAppInstaller_", StringComparison.OrdinalIgnoreCase)))
        {
            using var package = packages.OpenSubKey(name);
            if (package?.GetValue("PackageRootFolder") is string folder && IsProtected(folder, programFiles)
                && File.Exists(Path.Combine(folder, "winget.exe"))) return Path.Combine(folder, "winget.exe");
        }
        return null;
    }

    /// <summary>The registry value could be changed by any program, but this folder can only be written by Windows.</summary>
    internal static bool IsProtected(string folder, string programFiles) =>
        string.Equals(Path.GetDirectoryName(folder), Path.Combine(programFiles, "WindowsApps"), StringComparison.OrdinalIgnoreCase)
        && PackageName().IsMatch(Path.GetFileName(folder));

    [GeneratedRegex(@"^Microsoft\.DesktopAppInstaller_[0-9.]+_(x64|x86|arm64)__8wekyb3d8bbwe$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageName();
}
