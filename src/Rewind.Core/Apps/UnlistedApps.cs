using System.Runtime.InteropServices;
using Rewind.Core.Paths;
using Rewind.Core.Storage;

namespace Rewind.Core.Apps;

/// <summary>A Start menu entry and the program it opens.</summary>
public record Shortcut(string File, string Target);

/// <summary>Finds programs that don't tell Windows they are installed, through their Start menu entries.</summary>
public static class UnlistedApps
{
    private static readonly string[] PartsOfWindows =
        ["Common Files", "WindowsApps", "ModifiableWindowsApps", "Internet Explorer", "dotnet", "Reference Assemblies", "MSBuild", "Rewind", "NVIDIA Corporation"];

    public static IReadOnlyList<InstalledApp> Find(IEnumerable<Shortcut> shortcuts, IReadOnlyList<UninstallEntry> listed,
        IReadOnlyList<string> knownNames, IReadOnlyList<string> programFolders)
    {
        var byFolder = new Dictionary<string, List<Shortcut>>(StringComparer.OrdinalIgnoreCase);
        foreach (var shortcut in shortcuts)
        {
            var home = programFolders.FirstOrDefault(folder => shortcut.Target.Length > folder.Length && PathTokens.IsSameOrInside(shortcut.Target, folder));
            if (home is null) continue;
            var name = shortcut.Target[(home.Length + 1)..].Split('\\')[0];
            if (PartsOfWindows.Contains(name, StringComparer.OrdinalIgnoreCase)
                || name.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)) continue;
            var folder = $@"{home}\{name}";
            if (Directory.Exists(shortcut.Target) || folder.Equals(shortcut.Target, StringComparison.OrdinalIgnoreCase)) continue;
            if (!byFolder.TryGetValue(folder, out var found)) byFolder[folder] = found = [];
            found.Add(shortcut);
        }

        return [.. byFolder
            .Where(item => !listed.Any(app => app.InstallFolder is { Length: > 3 } place
                && (PathTokens.IsSameOrInside(place.TrimEnd('\\'), item.Key) || PathTokens.IsSameOrInside(item.Key, place.TrimEnd('\\')))))
            .Where(item => !listed.Select(app => app.Name).Concat(knownNames).Any(name => SharesFirstWord(name, Path.GetFileName(item.Key))))
            .Select(item => new InstalledApp(NameFor(item.Value), null, null, item.Key, null, null, false))
            .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>"Ansys 2026 R1" and "ANSYS Inc" are the same maker.</summary>
    private static bool SharesFirstWord(string a, string b) =>
        Letters(a) == Letters(b) || MachineSettings.FirstWord(a) is { Length: >= 3 } word && word.Equals(MachineSettings.FirstWord(b), StringComparison.OrdinalIgnoreCase);

    private static string Letters(string name) => new([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // The Start menu folder names the whole product; a single entry only names itself.
    private static string NameFor(List<Shortcut> shortcuts)
    {
        const string programs = @"\Start Menu\Programs\";
        var folders = shortcuts.Select(shortcut =>
        {
            var at = shortcut.File.IndexOf(programs, StringComparison.OrdinalIgnoreCase);
            var inside = at < 0 ? [] : shortcut.File[(at + programs.Length)..].Split('\\');
            return inside.Length > 1 ? inside[0] : null;
        }).OfType<string>().ToList();
        return folders.Count > 0 ? folders.GroupBy(name => name).MaxBy(group => group.Count())!.Key
            : Path.GetFileNameWithoutExtension(shortcuts[0].File);
    }

    public static IReadOnlyList<Shortcut> ReadStartMenu()
    {
        var found = new List<Shortcut>();
        if (Type.GetTypeFromProgID("WScript.Shell") is not { } type) return found;
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            foreach (var place in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs })
            {
                var folder = Environment.GetFolderPath(place);
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    try
                    {
                        string target = shell.CreateShortcut(file).TargetPath;
                        if (target.Length > 0) found.Add(new Shortcut(file, target));
                    }
                    catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException) { }
                }
            }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
        return found;
    }

    public static IReadOnlyList<string> ProgramFolders() =>
        [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
}
