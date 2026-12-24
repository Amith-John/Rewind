using Rewind.Core.Paths;

namespace Rewind.Core.Apps;

/// <summary>Which folders may be copied as an app, and put back as one. Backups are checked again, because a drive can be tampered with.</summary>
public static class CopyRules
{
    private static readonly string[] SharedFolders =
        [@"AppData", @"AppData\Local", @"AppData\LocalLow", @"AppData\Roaming", @"AppData\Local\Programs", @"AppData\Local\Packages", @"AppData\Local\Temp",
         "Documents", "Desktop", "Downloads", "Pictures", "Videos", "Music", "OneDrive"];

    private static readonly (string Part, string Reason)[] Launchers =
    [
        (@"\steamapps\", "Steam can download it again."), (@"\Epic Games\", "Epic Games can download it again."),
        (@"\GOG Games\", GameLauncher), (@"\GOG Galaxy\Games\", GameLauncher), (@"\Riot Games\", GameLauncher), (@"\EA Games\", GameLauncher),
        (@"\Origin Games\", GameLauncher), (@"\Ubisoft Game Launcher\", GameLauncher), (@"\Battle.net\", GameLauncher), (@"\XboxGames\", GameLauncher),
    ];

    private const string GameLauncher = "Its game launcher can download it again.";

    /// <summary>A tidy full path, or null when an installer registered something unusable.</summary>
    public static string? Tidy(string? registered)
    {
        if (string.IsNullOrWhiteSpace(registered)) return null;
        var path = Environment.ExpandEnvironmentVariables(registered.Trim().Trim('"')).Replace('/', '\\');
        if (!Path.IsPathFullyQualified(path) || path[0] == '\\') return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    /// <summary>False for Windows' own places and for folders that hold more than one program.</summary>
    public static bool IsOneApp(string folder, PathTokens tokens, IReadOnlyList<string> programFolders, string windowsDrive)
    {
        if (Tidy(folder) != folder || folder.Length < 4) return false;
        string[] windows = [Path.Combine(windowsDrive, "Windows"), Environment.GetFolderPath(Environment.SpecialFolder.Windows), Path.Combine(tokens.ProgramData, "Microsoft")];
        if (windows.Any(place => PathTokens.IsSameOrInside(folder, place))) return false;
        // Nothing that is, or contains, a place shared by many programs.
        return !programFolders.SelectMany(place => new[] { place, Path.Combine(place, "Common Files"), Path.Combine(place, "WindowsApps") })
            .Concat(SharedFolders.Select(name => Path.Combine(tokens.UserProfile, name)))
            .Concat([tokens.UserProfile, tokens.ProgramData])
            .Any(place => PathTokens.IsSameOrInside(place, folder));
    }

    /// <summary>Why a game doesn't need copying, or null.</summary>
    public static string? DownloadableAgain(string folder) =>
        Launchers.FirstOrDefault(launcher => (folder + "\\").Contains(launcher.Part, StringComparison.OrdinalIgnoreCase)).Reason;
}
