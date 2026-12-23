namespace Rewind.Core.Settings;

/// <param name="RegistryKeys">Keys such as "HKCU\Control Panel\Mouse".</param>
/// <param name="PortableFolders">Folders or files, as portable paths.</param>
public record PreferenceGroup(string Name, IReadOnlyList<string> RegistryKeys, IReadOnlyList<string> PortableFolders);

/// <summary>Windows settings worth moving. <see cref="RegistryRules"/> filters the values inside some of these keys.</summary>
public static class WindowsPreferences
{
    private const string ControlPanel = @"HKCU\Control Panel";
    private const string CurrentVersion = @"HKCU\Software\Microsoft\Windows\CurrentVersion";
    private const string Explorer = CurrentVersion + @"\Explorer";
    private const string AppData = @"%USERPROFILE%\AppData";

    public static IReadOnlyList<PreferenceGroup> All { get; } =
    [
        new("Wallpaper and theme",
            [
                ControlPanel + @"\Desktop", ControlPanel + @"\Colors", CurrentVersion + @"\Themes\Personalize",
                Explorer + @"\Accent", @"HKCU\Software\Microsoft\Windows\DWM",
            ],
            [AppData + @"\Roaming\Microsoft\Windows\Themes"]),
        // Windows keeps taskbar and File Explorer choices together in "Advanced", so both groups need it.
        new("Taskbar",
            [Explorer + @"\Taskband", Explorer + @"\Advanced", Explorer + @"\Advanced\TaskbarDeveloperSettings"],
            [AppData + @"\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"]),
        new("File Explorer",
            [Explorer + @"\Advanced", Explorer + @"\CabinetState", Explorer + @"\HideDesktopIcons\NewStartPanel"], []),
        new("Mouse and keyboard",
            [
                ControlPanel + @"\Mouse", ControlPanel + @"\Keyboard", ControlPanel + @"\Cursors", CurrentVersion + @"\PrecisionTouchPad",
                ControlPanel + @"\Accessibility\StickyKeys", ControlPanel + @"\Accessibility\Keyboard Response",
                ControlPanel + @"\Accessibility\ToggleKeys", ControlPanel + @"\Accessibility\MouseKeys",
                ControlPanel + @"\Accessibility\Keyboard Preference",
            ], []),
        new("Environment variables", [RegistryRules.Environment], []),
        new("Fonts", [@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Fonts"], [AppData + @"\Local\Microsoft\Windows\Fonts"]),
    ];

    internal static IReadOnlyList<string> GroupKeys { get; } =
        [.. All.SelectMany(group => group.RegistryKeys).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Every registry key a backup should capture: app settings and all the groups above.</summary>
    public static IReadOnlyList<string> KeysToCapture() => [RegistryRules.Software, .. GroupKeys];
}
