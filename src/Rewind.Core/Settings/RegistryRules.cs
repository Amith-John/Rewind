using Rewind.Core.Paths;

namespace Rewind.Core.Settings;

/// <summary>Decides which parts of the registry may be saved and put back.</summary>
internal static class RegistryRules
{
    public const string Software = @"HKCU\Software";
    public const string Environment = @"HKCU\Environment";
    private const string Tests = Software + @"\RewindTests";
    private const string Microsoft = Software + @"\Microsoft";
    private const string CurrentVersion = Microsoft + @"\Windows\CurrentVersion";
    private const string Explorer = CurrentVersion + @"\Explorer";
    private const string NtCurrentVersion = Microsoft + @"\Windows NT\CurrentVersion";

    // Tied to one installation of Windows or to its accounts. "*" stands for any one name.
    private static readonly string[][] NeverSaved = Split(
        Software + @"\Classes", Software + @"\Policies", Software + @"\Rewind",
        Microsoft + @"\IdentityCRL", Microsoft + @"\OneDrive\Accounts", Microsoft + @"\AuthCookies", Microsoft + @"\SystemCertificates",
        Microsoft + @"\Protected Storage System Provider", Microsoft + @"\Cryptography",
        Microsoft + @"\Office\*\Common\Identity", Microsoft + @"\Office\*\Common\Licensing",
        // Records which first-run steps Windows has done. Copied over, the new Windows would skip its own.
        Microsoft + @"\Active Setup");

    // Only saved when a longer path is asked for, as the preference groups do.
    private static readonly string[] WindowsAreas = [Microsoft + @"\Windows", Microsoft + @"\Windows NT"];

    // Already out of reach because no preference group covers them. Listed as well, so a careless new group can't open them.
    private static readonly string[][] Autostart = Split(
        CurrentVersion + @"\Run", CurrentVersion + @"\RunOnce", CurrentVersion + @"\RunOnceEx",
        CurrentVersion + @"\RunServices", CurrentVersion + @"\RunServicesOnce", CurrentVersion + @"\Policies",
        Explorer + @"\StartupApproved", NtCurrentVersion + @"\Windows", NtCurrentVersion + @"\Winlogon");

    // Undo must never delete these, whatever it was told about them.
    private static readonly HashSet<string> MainKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "HKCU", Software, @"HKCU\Control Panel", Environment, Microsoft, Software + @"\Classes", Software + @"\Policies",
        Software + @"\Wow6432Node", Software + @"\Wow6432Node\Microsoft", Software + @"\AppDataLow", Software + @"\AppDataLow\Software",
        Microsoft + @"\Windows", CurrentVersion, Explorer, Microsoft + @"\Windows NT", NtCurrentVersion,
    };

    /// <summary>
    /// Keys that mix what a user chose with what Windows keeps for itself. Only their values are saved, not their subkeys
    /// (unless a preference group names one). <c>Only</c> lists the allowed values, <c>Never</c> the forbidden ones.
    /// </summary>
    private record KeyRule(string[]? Only = null, string[]? Never = null)
    {
        public bool Allows(string value) => Only?.Contains(value, StringComparer.OrdinalIgnoreCase)
            ?? Never?.Contains(value, StringComparer.OrdinalIgnoreCase) != true;
    }

    private static readonly Dictionary<string, KeyRule> Rules = new(StringComparer.OrdinalIgnoreCase)
    {
        // The rest is screen scaling, font smoothing, cached pictures and SCRNSAVE.EXE, which starts a program.
        [@"HKCU\Control Panel\Desktop"] = new(Only:
        [
            "Wallpaper", "WallpaperStyle", "TileWallpaper", "AutoColorization", "JPEGImportQuality",
            "ScreenSaveActive", "ScreenSaveTimeOut", "ScreenSaverIsSecure",
            "WheelScrollLines", "WheelScrollChars", "MouseWheelRouting", "CursorBlinkRate", "CaretWidth", "MenuShowDelay",
            "DragFullWindows", "WindowArrangementActive", "SnapSizing", "DockMoving", "DragFromMaximize",
        ]),
        // The other colours belong to the high-contrast theme in use.
        [@"HKCU\Control Panel\Colors"] = new(Only: ["Background"]),
        [CurrentVersion + @"\Themes\Personalize"] = new(Only: ["AppsUseLightTheme", "SystemUsesLightTheme", "ColorPrevalence", "EnableTransparency"]),
        [Microsoft + @"\Windows\DWM"] = new(Only:
        [
            "AccentColor", "AccentColorInactive", "ColorPrevalence", "EnableWindowColorization", "ColorizationColor", "ColorizationColorBalance",
            "ColorizationAfterglow", "ColorizationAfterglowBalance", "ColorizationBlurBalance", "EnableAeroPeek", "AlwaysHibernateThumbnails",
        ]),
        [Explorer + @"\Taskband"] = new(Only: ["Favorites", "FavoritesResolve", "FavoritesChanges", "FavoritesRemovedChanges", "FavoritesVersion"]),
        // Notes Windows keeps about its own upgrades. Windows itself blocks other programs from writing TaskbarDa.
        [Explorer + @"\Advanced"] = new(Never:
        [
            "ShellMigrationLevel", "WinXMigrationLevel", "StartMigratedBrowserPin", "ReindexedProfile", "ProgrammableTaskbarStatus",
            "StartMenuInit", "StartShownOnUpgrade", "TaskbarStateLastRun", "ServerAdminUI", "TaskbarDa",
        ]),
        [CurrentVersion + @"\PrecisionTouchPad"] = new(),
        [NtCurrentVersion + @"\Fonts"] = new(),
        [Environment] = new(Never:
        [
            "TEMP", "TMP", "OneDrive", "OneDriveConsumer", "OneDriveCommercial",
            // Starts a program at sign-in, or loads one into others.
            "UserInitMprLogonScript", "COR_ENABLE_PROFILING", "COR_PROFILER", "COR_PROFILER_PATH",
            "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "CORECLR_PROFILER_PATH", "DOTNET_STARTUP_HOOKS",
            // Set by Windows. A stale copy here would override the right one.
            "windir", "SystemRoot", "SystemDrive", "ComSpec", "USERPROFILE", "USERNAME", "APPDATA", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH",
        ]),
        [Microsoft + @"\Command Processor"] = new(Never: ["AutoRun"]),
    };

    /// <summary>The usual spelling of a key path, or null when it isn't one.</summary>
    public static string? Normalise(string path)
    {
        var parts = path.TrimEnd('\\').Split('\\');
        if (parts.Any(part => part.Length is 0 or > 255 || part.Contains('\0'))) return null;
        parts[0] = parts[0].ToUpperInvariant() switch
        {
            "HKEY_CURRENT_USER" => "HKCU",
            "HKEY_LOCAL_MACHINE" => "HKLM",
            var root => root,
        };
        return string.Join('\\', parts);
    }

    public static bool IsUserKey(string path) => PathTokens.IsSameOrInside(path, "HKCU");

    public static bool IsMainKey(string path) => MainKeys.Contains(path);

    /// <param name="requested">Every key path the caller asked for.</param>
    public static bool CanCapture(string path, IReadOnlyList<string> requested)
    {
        var plain = WithoutWow(path);
        if (Matches(plain, NeverSaved)) return false;
        if (PathTokens.IsSameOrInside(path, Tests) && !requested.Any(key => PathTokens.IsSameOrInside(key, Tests))) return false;
        foreach (var area in WindowsAreas)
        {
            if (PathTokens.IsSameOrInside(plain, area)
                && !requested.Any(key => key.Length > area.Length && PathTokens.IsSameOrInside(key, area) && PathTokens.IsSameOrInside(plain, key)))
                return false;
        }
        return !IsDroppedSubkey(path);
    }

    /// <param name="requested">The key the user chose, which <paramref name="path"/> is or lies below.</param>
    public static bool CanRestore(string path, string requested) =>
        IsUserKey(path) && !Matches(WithoutWow(path), Autostart)
        // The Windows areas open only for the preference groups, not because somebody asked for a path in them.
        && CanCapture(path, PathTokens.IsSameOrInside(requested, Tests) ? [.. WindowsPreferences.GroupKeys, requested] : WindowsPreferences.GroupKeys);

    public static bool AllowsValue(string path, string value) => !Rules.TryGetValue(path, out var rule) || rule.Allows(value);

    private static bool IsDroppedSubkey(string path)
    {
        for (var cut = path.LastIndexOf('\\'); cut > 0; cut = path.LastIndexOf('\\', cut - 1))
        {
            var parent = path[..cut];
            if (Rules.ContainsKey(parent))
                return !WindowsPreferences.GroupKeys.Any(key => key.Length > parent.Length && PathTokens.IsSameOrInside(key, parent) && PathTokens.IsSameOrInside(path, key));
        }
        return false;
    }

    // Some 32-bit programs keep a second copy of these places here, and Windows honours its autostart entries too.
    private static string WithoutWow(string path) =>
        path.StartsWith(Software + @"\Wow6432Node\", StringComparison.OrdinalIgnoreCase) ? Software + path[(Software.Length + @"\Wow6432Node".Length)..] : path;

    private static string[][] Split(params string[] patterns) => [.. patterns.Select(pattern => pattern.Split('\\'))];

    private static bool Matches(string path, string[][] patterns)
    {
        var parts = path.Split('\\');
        return patterns.Any(pattern => pattern.Length <= parts.Length
            && pattern.Zip(parts).All(pair => pair.First == "*" || pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase)));
    }
}
