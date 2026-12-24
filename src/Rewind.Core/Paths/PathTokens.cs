namespace Rewind.Core.Paths;

/// <summary>
/// Turns paths on this PC into portable ones ("%USERPROFILE%\Documents") and back, so a backup
/// works on a PC where the user name is different.
/// </summary>
public sealed class PathTokens(string userProfile, string programData)
{
    private const string Profile = "%USERPROFILE%";
    private const string Data = "%PROGRAMDATA%";

    public string UserProfile { get; } = Path.TrimEndingDirectorySeparator(userProfile);
    public string ProgramData { get; } = Path.TrimEndingDirectorySeparator(programData);

    public static PathTokens ForThisPc() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

    public string ToPortable(string path) =>
        IsSameOrInside(path, UserProfile) ? Profile + path[UserProfile.Length..]
        : IsSameOrInside(path, ProgramData) ? Data + path[ProgramData.Length..]
        : path;

    public string ToLocal(string portable)
    {
        if (portable.Split('\\', '/').Any(part => part is "." or ".."))
            throw new InvalidDataException($"Unsafe path in backup: {portable}");
        if (IsSameOrInside(portable, Profile)) return UserProfile + portable[Profile.Length..];
        if (IsSameOrInside(portable, Data)) return ProgramData + portable[Data.Length..];
        if (portable.StartsWith(@"\\", StringComparison.Ordinal) && portable.Split('\\') is [_, _, { Length: > 0 } server, { Length: > 0 }, ..]
            && server is not ("?" or ".")) return portable;
        if (portable.Length >= 3 && char.IsAsciiLetter(portable[0]) && portable[1] == ':' && portable[2] == '\\') return portable;
        throw new InvalidDataException($"Unknown path in backup: {portable}");
    }

    /// <summary>Replaces the old profile folder inside a longer text, such as a PATH value.</summary>
    public string RewriteText(string text, string oldProfile)
    {
        if (oldProfile.Length == 0 || oldProfile.Equals(UserProfile, StringComparison.OrdinalIgnoreCase)) return text;
        for (var at = 0; (at = text.IndexOf(oldProfile, at, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            var end = at + oldProfile.Length;
            var isWholeFolder = end == text.Length || "\\/;\",'|<>".Contains(text[end]);
            if (!isWholeFolder) { at = end; continue; }
            text = text[..at] + UserProfile + text[end..];
            at += UserProfile.Length;
        }
        return text;
    }

    public static bool IsSameOrInside(string path, string folder) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
        && (path.Length == folder.Length || path[folder.Length] == '\\' || folder.EndsWith('\\'));
}
