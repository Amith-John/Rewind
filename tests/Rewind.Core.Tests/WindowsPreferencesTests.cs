using Microsoft.Win32;
using Rewind.Core.Paths;
using Rewind.Core.Scan;
using Rewind.Core.Settings;

namespace Rewind.Core.Tests;

public sealed class WindowsPreferencesTests : IDisposable
{
    private const string Desktop = @"HKCU\Control Panel\Desktop";
    private const string Explorer = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer";
    private readonly FakeUserRegistry _pc = new();

    public void Dispose() => _pc.Dispose();

    [Fact]
    public void Groups_have_the_agreed_names() =>
        Assert.Equal(["Wallpaper and theme", "Taskbar", "File Explorer", "Mouse and keyboard", "Environment variables", "Fonts"],
            WindowsPreferences.All.Select(group => group.Name));

    [Fact]
    public void Capture_list_is_software_plus_every_group_without_duplicates()
    {
        var keys = WindowsPreferences.KeysToCapture();
        Assert.Equal(@"HKCU\Software", keys[0]);
        Assert.Equal(keys.Distinct(StringComparer.OrdinalIgnoreCase), keys);
        Assert.All(WindowsPreferences.All.SelectMany(group => group.RegistryKeys), key => Assert.Contains(key, keys));
    }

    [Fact]
    public void Every_group_key_can_be_restored_and_none_is_a_main_key()
    {
        foreach (var key in WindowsPreferences.All.SelectMany(group => group.RegistryKeys))
        {
            Assert.StartsWith(@"HKCU\", key);
            Assert.True(RegistryRules.CanRestore(key, key), key);
            // Undo puts a whole key back, so a group must never name one that holds half of Windows.
            if (key != @"HKCU\Environment") Assert.False(RegistryRules.IsMainKey(key), key);
        }
    }

    [Fact]
    public void No_group_reaches_an_autostart_place()
    {
        string[] autostart = [@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce", Explorer + @"\StartupApproved"];
        Assert.All(WindowsPreferences.All.SelectMany(group => group.RegistryKeys), key =>
            Assert.DoesNotContain(autostart, place => PathTokens.IsSameOrInside(place, key) || PathTokens.IsSameOrInside(key, place)));
    }

    [Fact]
    public void Folders_are_portable_and_really_part_of_a_backup()
    {
        var folders = WindowsPreferences.All.SelectMany(group => group.PortableFolders).ToList();
        Assert.NotEmpty(folders);
        Assert.All(folders, folder =>
        {
            Assert.StartsWith(@"%USERPROFILE%\", folder);
            Assert.False(ExclusionRules.Default().IsExcluded(folder), folder);
        });
    }

    [Theory]
    [InlineData(Desktop, "WallpaperStyle", true)]
    [InlineData(Desktop, "SCRNSAVE.EXE", false)]
    [InlineData(Desktop, "LogPixels", false)]
    [InlineData(Desktop, "TranscodedImageCache", false)]
    [InlineData(Desktop, "SomethingNew", false)]
    [InlineData(Explorer + @"\Advanced", "hidefileext", true)]
    [InlineData(Explorer + @"\Advanced", "StartMenuInit", false)]
    [InlineData(Explorer + @"\Advanced", "TaskbarDa", false)]
    [InlineData(@"HKCU\Environment", "EDITOR", true)]
    [InlineData(@"HKCU\Environment", "temp", false)]
    [InlineData(@"HKCU\Environment", "UserInitMprLogonScript", false)]
    [InlineData(@"HKCU\Environment", "windir", false)]
    [InlineData(@"HKCU\Software\Microsoft\Command Processor", "AutoRun", false)]
    public void Risky_values_are_neither_saved_nor_restored(string key, string name, bool allowed)
    {
        _pc.Set(key, name, "1");
        _pc.Set(key + @"\PerMonitorSettings", "x", "1");
        var saved = RegistryDump.Parse(_pc.Capture(key)).ToDictionary(k => k.Path, k => k.Values);
        Assert.Equal(allowed, saved[key].Any(value => value.Name == name));
        Assert.DoesNotContain(key + @"\PerMonitorSettings", saved.Keys);

        // An older or altered backup may still hold them.
        var dump = RegistryDump.ToBytes([new RegistryKeyDump(key, [new(name, RegistryValueKind.DWord, "AQAAAA==")])]);
        _pc.Delete(key);
        Assert.Empty(_pc.Restore(dump, key).Failed);
        Assert.Equal(allowed ? 1 : null, _pc.Get(key, name));
    }

    [Fact]
    public void A_group_key_below_a_filtered_key_is_still_saved()
    {
        const string developer = Explorer + @"\Advanced\TaskbarDeveloperSettings";
        _pc.Set(developer, "TaskbarEndTask", 1, RegistryValueKind.DWord);
        _pc.Set(Explorer + @"\Advanced\People", "x", "1");
        var paths = RegistryDump.Parse(_pc.Capture([.. WindowsPreferences.KeysToCapture()])).Select(key => key.Path).ToList();
        Assert.Contains(developer, paths);
        Assert.DoesNotContain(Explorer + @"\Advanced\People", paths);
    }
}
