using System.Security;
using Microsoft.Win32;

namespace Rewind.Core.Apps;

/// <summary>Reads the programs Windows lists under "Installed apps".</summary>
public static class UninstallReader
{
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static IReadOnlyList<UninstallEntry> Read()
    {
        var entries = new List<UninstallEntry>();
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Default),
        })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(Uninstall);
            if (key is not null) entries.AddRange(Read(key));
        }
        return entries;
    }

    /// <param name="parent">A key whose subkeys are one program each.</param>
    public static IReadOnlyList<UninstallEntry> Read(RegistryKey parent)
    {
        var entries = new List<UninstallEntry>();
        foreach (var name in parent.GetSubKeyNames())
        {
            try
            {
                using var key = parent.OpenSubKey(name);
                if (key is null || Convert.ToString(key.GetValue("SystemComponent")) == "1"
                    || key.GetValue("ParentKeyName") is not null || Text(key, "DisplayName") is not { } display) continue;
                var folder = Text(key, "InstallLocation")?.Trim('"');
                entries.Add(new(name, display, Text(key, "DisplayVersion"), Text(key, "Publisher"),
                    string.IsNullOrWhiteSpace(folder) ? null : Path.TrimEndingDirectorySeparator(folder)));
            }
            // A locked or half-removed entry shouldn't stop the list
            catch (Exception e) when (e is SecurityException or IOException or UnauthorizedAccessException) { }
        }
        return entries;
    }

    private static string? Text(RegistryKey key, string name) =>
        key.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
