using Rewind.Core.Paths;
using Rewind.Core.Storage;

namespace Rewind.Core.Restore;

/// <summary>Sorts a backup's files into the folders the user can choose from.</summary>
public static class SnapshotFolders
{
    private const string Profile = "%USERPROFILE%";
    private const string AppData = @"%USERPROFILE%\AppData";
    private const string ProgramData = "%PROGRAMDATA%";

    /// <summary>Files directly in the user folder.</summary>
    public const string LooseFiles = @"%USERPROFILE%\*";
    /// <summary>Settings that couldn't be linked to an installed app.</summary>
    public const string OtherAppSettings = AppData;

    // Belongs to Windows or Store apps. Putting it back in bulk could upset a new Windows.
    private static readonly string[] TiedToWindows =
    [
        AppData + @"\Roaming\Microsoft", AppData + @"\Local\Microsoft", AppData + @"\LocalLow\Microsoft",
        AppData + @"\Local\Packages", AppData + @"\Local\Programs",
    ];

    /// <summary>The choice a file belongs to, or null when it can only be copied out by hand.</summary>
    public static string? ChoiceFor(string portablePath)
    {
        if (PathTokens.IsSameOrInside(portablePath, AppData))
            return TiedToWindows.Any(folder => PathTokens.IsSameOrInside(portablePath, folder)) ? null : OtherAppSettings;
        if (PathTokens.IsSameOrInside(portablePath, ProgramData)) return null;
        if (!PathTokens.IsSameOrInside(portablePath, Profile)) return TopFolder(portablePath, 2);
        return portablePath.Count(c => c == '\\') == 1 ? LooseFiles : TopFolder(portablePath, 2);
    }

    public static string LabelFor(string choice) => choice switch
    {
        LooseFiles => "Loose files in your user folder",
        OtherAppSettings => "Settings of other apps",
        _ when choice.StartsWith(Profile + "\\", StringComparison.Ordinal) => choice[(Profile.Length + 1)..],
        _ => choice,
    };

    private static string TopFolder(string path, int parts)
    {
        var split = path.Split('\\');
        return string.Join('\\', split.Take(Math.Min(parts, split.Length)));
    }
}
