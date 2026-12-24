using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Rewind.Core.Paths;
using Rewind.Core.Restore;
using Rewind.Core.Settings;

namespace Rewind.Core.Tests;

/// <summary>
/// A throwaway key that plays the part of HKCU, so "HKCU\Environment" in a test really is
/// HKCU\Software\RewindTests\(guid)\Environment and nothing real is ever touched.
/// </summary>
public sealed class FakeUserRegistry : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _root = $@"Software\RewindTests\{Guid.NewGuid():N}";

    public FakeUserRegistry()
    {
        Registry.CurrentUser.CreateSubKey(_root).Dispose();
        Access = new RegistryAccess(_root);
    }

    internal RegistryAccess Access { get; }
    public string UndoFolder => Path.Combine(_temp.Path, "undo");
    public string RealPath => @"HKCU\" + _root;
    public PathTokens Sam { get; } = new(@"C:\Users\sam", @"C:\ProgramData");
    public const string OldProfile = @"C:\Users\alex";

    /// <summary>A new store on the same folder, as after a restart.</summary>
    public UndoStore Undo() => new(UndoFolder) { RegistryRoot = Access };

    private string Real(string path) => path == "HKCU" ? _root : _root + path["HKCU".Length..];

    public RegistryKey Key(string path) => Registry.CurrentUser.CreateSubKey(Real(path));
    public void Set(string path, string name, object value, RegistryValueKind kind = RegistryValueKind.String)
    {
        using var key = Key(path);
        key.SetValue(name, value, kind);
    }
    public object? Get(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Real(path));
        return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }
    public bool Exists(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Real(path));
        return key is not null;
    }
    public void Delete(string path) => Registry.CurrentUser.DeleteSubKeyTree(Real(path), throwOnMissingSubKey: false);

    public void SetRaw(string path, string name, int kind, byte[] data)
    {
        Key(path).Dispose();
        using var key = Access.Open(path, write: true)!;
        Access.SetValue(key, new RegistryValueDump(name, (RegistryValueKind)kind, Convert.ToBase64String(data)));
    }

    /// <summary>Everything below a key as text, for comparing whole states.</summary>
    public string State(string path = "HKCU")
    {
        var text = new StringBuilder();
        var exists = Access.Walk(path, _ => true, key =>
        {
            text.AppendLine(key.Path);
            foreach (var value in key.Values.OrderBy(value => value.Name, StringComparer.Ordinal))
                text.AppendLine($"  {string.Join(',', value.Name.Select(c => (int)c))} {(int)value.Kind} {value.Data}");
        }, _ => { });
        return exists ? text.ToString() : "missing";
    }

    public byte[] Capture(params string[] keys) => RegistryDump.Capture(keys, Access);

    public RestoreReport Restore(byte[] dump, params string[] keys)
    {
        var report = new RestoreReport();
        RegistryDump.Restore(dump, keys, Sam, OldProfile, Undo(), report);
        return report;
    }

    /// <summary>Takes a right away from this user on one key, and gives it back when disposed.</summary>
    public IDisposable Deny(string path, RegistryRights rights)
    {
        var rule = new RegistryAccessRule(WindowsIdentity.GetCurrent().User!, rights, AccessControlType.Deny);
        var key = Key(path);
        var security = key.GetAccessControl();
        security.AddAccessRule(rule);
        key.SetAccessControl(security);
        return new OnDispose(() =>
        {
            security.RemoveAccessRule(rule);
            key.SetAccessControl(security);
            key.Dispose();
        });
    }

    /// <summary>Makes a registry symbolic link inside the throwaway key, removed when disposed.</summary>
    public IDisposable Link(string path, string target)
    {
        const int createLink = 0x2, openLink = 0x8, allAccess = 0xF003F;
        var user = new SafeRegistryHandle(unchecked((int)0x80000001), ownsHandle: false);
        Assert.Equal(0, RegCreateKeyExW(user, Real(path), 0, null, createLink, allAccess, 0, out var link, out _));
        var full = Encoding.Unicode.GetBytes($@"\REGISTRY\USER\{WindowsIdentity.GetCurrent().User}\{Real(target)}");
        Assert.Equal(0, RegSetValueExW(link, "SymbolicLinkValue", 0, 6, full, full.Length));
        link.Dispose();
        return new OnDispose(() =>
        {
            Assert.Equal(0, RegOpenKeyExW(user, Real(path), openLink, allAccess, out var again));
            Assert.Equal(0, NtDeleteKey(again));
            again.Dispose();
        });
    }

    /// <summary>Adds a value whose name holds a null, which normal programs can't see or change.</summary>
    public void SetHidden(string path, string name)
    {
        using var key = Key(path);
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = new UnicodeString((ushort)(name.Length * 2), (ushort)(name.Length * 2), text);
        try { Assert.Equal(0, NtSetValueKey(key.Handle, in unicode, 0, 1, [65, 0, 0, 0], 4)); }
        finally { Marshal.FreeHGlobal(text); }
    }

    private readonly record struct UnicodeString(ushort Length, ushort MaximumLength, nint Buffer);
    [DllImport("ntdll")]
    private static extern int NtSetValueKey(SafeRegistryHandle key, in UnicodeString name, int index, int type, byte[] data, int size);

    private sealed class OnDispose(Action action) : IDisposable { public void Dispose() => action(); }

    [DllImport("advapi32", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(SafeRegistryHandle key, string name, int reserved, string? type, int options, int access, nint security, out SafeRegistryHandle result, out int disposition);
    [DllImport("advapi32", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle key, string name, int options, int access, out SafeRegistryHandle result);
    [DllImport("advapi32", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved, int type, byte[] data, int size);
    [DllImport("ntdll")]
    private static extern int NtDeleteKey(SafeRegistryHandle key);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        _temp.Dispose();
    }
}

public sealed class RegistryDumpTests : IDisposable
{
    private const string App = @"HKCU\Software\App";
    private const string CurrentVersion = @"HKCU\Software\Microsoft\Windows\CurrentVersion";
    private readonly FakeUserRegistry _pc = new();

    public void Dispose() => _pc.Dispose();

    private static byte[] Utf16(string text) => MemoryMarshal.AsBytes(text.AsSpan()).ToArray();

    [Fact]
    public void Every_value_kind_round_trips()
    {
        _pc.Set(App, "", "the default value");
        _pc.Set(App, "text", "hello தமிழ்");
        _pc.Set(App, "empty text", "");
        _pc.Set(App, "expand", @"%SystemRoot%\x", RegistryValueKind.ExpandString);
        _pc.Set(App, "number", -5, RegistryValueKind.DWord);
        _pc.Set(App, "long", long.MinValue, RegistryValueKind.QWord);
        _pc.Set(App, "binary", new byte[] { 0, 255, 1 }, RegistryValueKind.Binary);
        _pc.Set(App, "no bytes", Array.Empty<byte>(), RegistryValueKind.Binary);
        _pc.Set(App, "none", new byte[] { 7 }, RegistryValueKind.None);
        _pc.Set(App, "none empty", Array.Empty<byte>(), RegistryValueKind.None);
        _pc.Set(App, "list", new[] { "a", "b" }, RegistryValueKind.MultiString);
        _pc.Set(App, "empty list", Array.Empty<string>(), RegistryValueKind.MultiString);
        _pc.Set(App, "list with gaps", new[] { "", "a", "", "b", "" }, RegistryValueKind.MultiString);
        _pc.Set(App, "big", new byte[300_000], RegistryValueKind.Binary);
        _pc.SetRaw(App, "nulls inside", 1, Utf16("a\0b\0"));
        _pc.SetRaw(App, "not terminated", 1, Utf16("abc"));
        _pc.SetRaw(App, "odd length", 1, [65, 0, 66]);
        _pc.SetRaw(App, "broken character", 1, Utf16("x\ud800y\0"));
        _pc.SetRaw(App, "big-endian", 5, [1, 2, 3, 4]);
        _pc.SetRaw(App, "resource list", 8, [9, 9]);
        _pc.SetRaw(App, "strange kind", unchecked((int)0xFFFF0012), [1]);
        _pc.SetRaw(App, "broken name \ud800", 4, [1, 0, 0, 0]);
        _pc.SetRaw(App, "marker \ufdd0 in name", 4, [1, 0, 0, 0]);
        _pc.Key(App + @"\Empty\Deep").Dispose();
        _pc.Key(App + "\\Broken \ud800").Dispose();
        var before = _pc.State(App);

        var dump = _pc.Capture(App);
        _pc.Delete(App);
        var report = _pc.Restore(dump, App);

        Assert.Equal(before, _pc.State(App));
        Assert.Equal([new ReportLine(App, "Settings restored")], report.Restored);
        Assert.Empty(report.Failed);
        // Checked again with .NET's own reader, so a mistake shared by our reading and writing would show.
        Assert.Equal("the default value", _pc.Get(App, ""));
        Assert.Equal(@"%SystemRoot%\x", _pc.Get(App, "expand"));
        Assert.Equal(long.MinValue, _pc.Get(App, "long"));
        Assert.Equal(new byte[] { 7 }, _pc.Get(App, "none"));
        Assert.Equal(new[] { "", "a", "", "b", "" }, _pc.Get(App, "list with gaps"));
        Assert.Equal(Array.Empty<string>(), _pc.Get(App, "empty list"));
        Assert.Equal("a\0b", _pc.Get(App, "nulls inside"));
    }

    [Fact]
    public void Public_methods_work_on_the_real_path()
    {
        var key = _pc.RealPath + @"\App";
        _pc.Set(@"HKCU\App", "x", "1");
        var dump = RegistryDump.Capture([key]);
        _pc.Set(@"HKCU\App", "x", "2");
        var undo = new UndoStore(_pc.UndoFolder);
        RegistryDump.Restore(dump, [key], _pc.Sam, "", undo, new RestoreReport());
        Assert.Equal("1", _pc.Get(@"HKCU\App", "x"));
        undo.UndoAll();
        Assert.Equal("2", _pc.Get(@"HKCU\App", "x"));
    }

    [Fact]
    public void Old_profile_paths_are_rewritten_in_text_only()
    {
        var binary = Encoding.Unicode.GetBytes(@"C:\Users\alex\x");
        _pc.Set(App, "text", @"C:\Users\alex\x");
        _pc.Set(App, "whole", @"C:\Users\alex");
        _pc.Set(App, "expand", @"%PATH%;c:\users\ALEX\bin", RegistryValueKind.ExpandString);
        _pc.Set(App, "list", new[] { @"C:\Users\alex", "", @"C:\Users\alexk" }, RegistryValueKind.MultiString);
        _pc.Set(App, "binary", binary, RegistryValueKind.Binary);
        _pc.Set(App, "none", binary, RegistryValueKind.None);

        _pc.Restore(_pc.Capture(App), App);

        Assert.Equal(@"C:\Users\sam\x", _pc.Get(App, "text"));
        Assert.Equal(@"C:\Users\sam", _pc.Get(App, "whole"));
        Assert.Equal(@"%PATH%;C:\Users\sam\bin", _pc.Get(App, "expand"));
        Assert.Equal(new[] { @"C:\Users\sam", "", @"C:\Users\alexk" }, _pc.Get(App, "list"));
        Assert.Equal(binary, _pc.Get(App, "binary"));
        Assert.Equal(binary, _pc.Get(App, "none"));
    }

    [Fact]
    public void Restore_touches_only_the_requested_keys()
    {
        foreach (var key in new[] { "Foo", @"Foo\Sub", "FooBar", "Other" }) _pc.Set(@"HKCU\Software\" + key, "x", "old");
        var dump = _pc.Capture(@"HKCU\Software");
        foreach (var key in new[] { "Foo", @"Foo\Sub", "FooBar", "Other" }) _pc.Set(@"HKCU\Software\" + key, "x", "new");

        _pc.Restore(dump, @"hkcu\software\FOO");

        Assert.Equal("old", _pc.Get(@"HKCU\Software\Foo", "x"));
        Assert.Equal("old", _pc.Get(@"HKCU\Software\Foo\Sub", "x"));
        Assert.Equal("new", _pc.Get(@"HKCU\Software\FooBar", "x"));
        Assert.Equal("new", _pc.Get(@"HKCU\Software\Other", "x"));
    }

    [Fact]
    public void Values_and_subkeys_missing_from_the_backup_stay()
    {
        _pc.Set(App, "a", "1");
        var dump = _pc.Capture(App);
        _pc.Set(App, "b", "2");
        _pc.Set(App + @"\Sub", "c", "3");
        _pc.Restore(dump, App);
        Assert.Equal("2", _pc.Get(App, "b"));
        Assert.Equal("3", _pc.Get(App + @"\Sub", "c"));
    }

    [Theory]
    [InlineData(@"HKLM\Software\RewindTests\x")]
    [InlineData(@"HKEY_LOCAL_MACHINE\Software\RewindTests\x")]
    [InlineData(@"HKCR\RewindTests")]
    [InlineData(@"HKCU\\Software\App")]
    [InlineData("")]
    public void Restore_refuses_anything_but_the_users_own_settings(string key)
    {
        _pc.Set(App, "x", "1");
        var dump = _pc.Capture(App);
        var before = _pc.State();
        var report = _pc.Restore(dump, key);
        Assert.Equal([new ReportLine(key, "Only your own settings can be restored")], report.Failed);
        Assert.Empty(report.Restored);
        Assert.Equal(before, _pc.State());
    }

    [Theory]
    [InlineData(CurrentVersion + @"\Run")]
    [InlineData(CurrentVersion + @"\RunOnce")]
    [InlineData(CurrentVersion + @"\Explorer\StartupApproved")]
    [InlineData(CurrentVersion)]
    [InlineData(@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Winlogon")]
    [InlineData(@"HKCU\Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKCU\Software\Classes\.txt")]
    [InlineData(@"HKCU\Software\Policies\x")]
    [InlineData(@"HKCU\Software\Rewind")]
    [InlineData(@"HKCU\Software\Microsoft\IdentityCRL\x")]
    [InlineData(@"HKCU\Software\Microsoft\Office\16.0\Common\Identity")]
    [InlineData(@"HKCU\Control Panel\Desktop\PerMonitorSettings")]
    public void Restore_refuses_autostart_and_windows_own_places(string key)
    {
        // Written by hand: Capture would leave most of these out by itself.
        var dump = DumpOf(new RegistryKeyDump(key, [Text("x", "bad.exe")]));
        var before = _pc.State();
        var report = _pc.Restore(dump, key);
        Assert.Equal(key, Assert.Single(report.Failed).Item);
        Assert.Empty(report.Restored);

        // Asking for a parent must not let them in either.
        _pc.Restore(dump, @"HKCU\Software", @"HKCU\Software\Microsoft", @"HKCU\Control Panel");
        Assert.Equal(before, _pc.State());
    }

    private static RegistryValueDump Text(string name, string text) =>
        new(name, RegistryValueKind.String, Convert.ToBase64String(Utf16(text + "\0")));

    private static byte[] DumpOf(params RegistryKeyDump[] keys) => RegistryDump.ToBytes(keys);

    [Fact]
    public void Capture_leaves_out_what_belongs_to_this_windows()
    {
        string[] leftOut =
        [
            @"Classes\x", @"Policies\x", "Rewind", @"RewindTests\x", @"Microsoft\Windows\CurrentVersion\Run", @"Microsoft\Windows NT\x",
            @"Microsoft\IdentityCRL", @"Microsoft\OneDrive\Accounts\Personal", @"Microsoft\AuthCookies", @"Microsoft\SystemCertificates\My",
            @"Microsoft\Protected Storage System Provider", @"Microsoft\Cryptography", @"Microsoft\Office\16.0\Common\Identity",
            @"Microsoft\Office\16.0\Common\Licensing\x",
        ];
        string[] kept = [@"Valve\Steam", @"Microsoft\Office\16.0\Common\General", @"Microsoft\OneDrive\x", @"Microsoft\WindowsX", "RewindX"];
        foreach (var key in leftOut.Concat(kept)) _pc.Set(@"HKCU\Software\" + key, "x", "1");

        var paths = RegistryDump.Parse(_pc.Capture(@"HKCU\Software")).Select(key => key.Path).ToList();

        Assert.All(kept, key => Assert.Contains(@"HKCU\Software\" + key, paths));
        Assert.All(leftOut, key => Assert.DoesNotContain(@"HKCU\Software\" + key, paths));
        Assert.DoesNotContain(@"HKCU\Software\Classes", paths);
        Assert.DoesNotContain(@"HKCU\Software\Microsoft\Windows", paths);
    }

    [Fact]
    public void Longer_requests_reach_into_the_windows_key_and_nothing_is_saved_twice()
    {
        _pc.Set(CurrentVersion + @"\Themes\Personalize", "AppsUseLightTheme", 0, RegistryValueKind.DWord);
        _pc.Set(CurrentVersion + @"\Other", "x", "1");
        _pc.Set(@"HKCU\Software\RewindTests\a", "x", "1");
        _pc.Set(App, "x", "1");

        var paths = RegistryDump.Parse(_pc.Capture(App, @"HKCU\Software", CurrentVersion + @"\Themes\Personalize",
            @"HKCU\Software\RewindTests\a", @"HKCU\Software\Missing", @"HKCU\\bad")).Select(key => key.Path).ToList();

        Assert.Contains(CurrentVersion + @"\Themes\Personalize", paths);
        Assert.Contains(@"HKCU\Software\RewindTests\a", paths);
        Assert.DoesNotContain(CurrentVersion + @"\Other", paths);
        Assert.Equal(paths.Distinct(StringComparer.OrdinalIgnoreCase), paths);
    }

    [Fact]
    public void Unreadable_keys_are_skipped()
    {
        _pc.Set(App, "x", "1");
        _pc.Set(App + @"\Locked", "x", "1");
        using (_pc.Deny(App + @"\Locked", RegistryRights.ReadKey))
            Assert.Equal([App], RegistryDump.Parse(_pc.Capture(App, App + @"\Locked")).Select(key => key.Path));
    }

    [Fact]
    public void Shallow_keys_stop_two_levels_below_software()
    {
        var dump = DumpOf(new(@"HKCU\Software", []), new(@"HKCU\Software\Valve", []), new(@"HKCU\Software\Valve\Steam", []),
            new(@"HKCU\Software\Valve\Steam\Apps\1", []), new(@"HKCU\software\valve\STEAM\Apps", []), new(@"HKCU\Software\A\B\C", []),
            new(@"HKCU\Control Panel\Mouse", []), new(CurrentVersion + @"\Themes\Personalize", []));
        Assert.Equal([@"HKCU\Software\Valve", @"HKCU\Software\Valve\Steam", @"HKCU\Software\A\B"], RegistryDump.ShallowKeys(dump));
        Assert.Empty(RegistryDump.ShallowKeys([]));
    }

    [Fact]
    public void Path_is_merged_and_temp_and_logon_script_are_left_alone()
    {
        const string environment = @"HKCU\Environment";
        _pc.Set(environment, "Path", @"C:\Users\alex\bin;C:\tools\;D:\only-old", RegistryValueKind.ExpandString);
        _pc.Set(environment, "TEMP", @"X:\old");
        _pc.Set(environment, "Tmp", @"X:\old");
        _pc.Set(environment, "UserInitMprLogonScript", "bad.exe");
        _pc.Set(environment, "EDITOR", @"C:\Users\alex\vim.exe");
        var dump = DumpOf(new RegistryKeyDump(environment, _pc.Access.ReadValues(_pc.Access.Open(environment)!)));
        _pc.Delete(environment);
        _pc.Set(environment, "PATH", @"c:\users\SAM\bin\;C:\new;c:\TOOLS");
        _pc.Set(environment, "TEMP", @"X:\new");

        _pc.Restore(dump, environment);

        Assert.Equal(@"c:\users\SAM\bin\;C:\new;c:\TOOLS;D:\only-old", _pc.Get(environment, "Path"));
        using (var key = _pc.Key(environment)) Assert.Equal(RegistryValueKind.ExpandString, key.GetValueKind("Path"));
        Assert.Equal(@"X:\new", _pc.Get(environment, "TEMP"));
        Assert.Null(_pc.Get(environment, "TMP"));
        Assert.Null(_pc.Get(environment, "UserInitMprLogonScript"));
        Assert.Equal(@"C:\Users\sam\vim.exe", _pc.Get(environment, "EDITOR"));
    }

    [Theory]
    [InlineData(@"C:\a;C:\b", @"C:\B\;C:\c", @"C:\a;C:\b;C:\c")]
    [InlineData(@"C:\a;", @"C:\b", @"C:\a;C:\b")]
    [InlineData("", @"C:\b;;C:\B", @"C:\b")]
    [InlineData(@"C:\a", "", @"C:\a")]
    [InlineData(@"C:\a;;", @"C:\A", @"C:\a;;")]
    public void Path_entries_are_added_once_after_the_current_ones(string current, string backup, string expected) =>
        Assert.Equal(expected, EnvironmentPath.Merge(current, backup));

    [Fact]
    public void Damaged_dump_changes_nothing()
    {
        _pc.Set(App, "x", "1");
        _pc.Set(App + @"\Sub", "x", "1");
        var good = _pc.Capture(App);
        _pc.Set(App, "x", "2");
        var before = _pc.State();
        byte[][] damaged =
        [
            [], good[..^1], good[..(good.Length / 2)], [0, 1, 2], "null"u8.ToArray(), "{}"u8.ToArray(),
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(good).Replace("MQAAAA==", "M?AAAA==")),
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(good).Replace("\"MQAAAA==\"", "null")),
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(good).Replace(@"App\\Sub", @"App\\\\Sub")),
            DumpOf(new RegistryKeyDump(App, [Text("x", "3")]), new RegistryKeyDump("", [])),
        ];
        Assert.All(damaged, dump =>
        {
            var error = Assert.Throws<InvalidDataException>(() => _pc.Restore(dump, App));
            Assert.Equal("The saved settings in this backup are damaged.", error.Message);
        });
        Assert.Throws<InvalidDataException>(() => RegistryDump.ShallowKeys(good[..^1]));
        Assert.Equal(before, _pc.State());
        Assert.False(Directory.Exists(_pc.UndoFolder));
    }

    [Fact]
    public void Nothing_is_written_when_the_current_settings_cannot_be_saved_first()
    {
        _pc.Set(App, "x", "1");
        var dump = _pc.Capture(App);
        _pc.Set(App, "x", "2");
        File.WriteAllText(_pc.UndoFolder, "in the way");
        var report = _pc.Restore(dump, App);
        Assert.Equal(App, Assert.Single(report.Failed).Item);
        Assert.Empty(report.Restored);
        Assert.Equal("2", _pc.Get(App, "x"));
    }

    [Fact]
    public void One_locked_key_gives_one_failure_and_the_rest_is_restored()
    {
        foreach (var key in new[] { App, App + @"\Locked", App + @"\Z", @"HKCU\Software\Second" })
        {
            _pc.Set(key, "x", "old");
            _pc.Set(key, "y", "old");
        }
        var dump = _pc.Capture(@"HKCU\Software");
        foreach (var key in new[] { App, App + @"\Locked", App + @"\Z", @"HKCU\Software\Second" }) _pc.Set(key, "x", "new");
        using (_pc.Deny(App + @"\Locked", RegistryRights.SetValue))
        {
            var report = _pc.Restore(dump, App, @"HKCU\Software\Second");
            Assert.Equal(App, Assert.Single(report.Failed).Item);
            Assert.Equal(@"HKCU\Software\Second", Assert.Single(report.Restored).Item);
        }
        Assert.Equal("new", _pc.Get(App + @"\Locked", "x"));
        Assert.Equal("old", _pc.Get(App + @"\Z", "x"));
    }

    [Fact]
    public void A_key_the_backup_does_not_have_is_reported_as_kept()
    {
        _pc.Set(App, "x", "1");
        var report = _pc.Restore(_pc.Capture(App), @"HKCU\Software\Other");
        Assert.Equal(@"HKCU\Software\Other", Assert.Single(report.Kept).Item);
        Assert.Empty(report.Restored);
        Assert.False(_pc.Exists(@"HKCU\Software\Other"));
    }

    [Fact]
    public void Links_are_never_followed()
    {
        const string target = @"HKCU\Software\Target";
        const string link = App + @"\Link";
        _pc.Set(target, "x", "1");
        _pc.Set(App, "x", "1");
        using (_pc.Link(link, target))
        {
            Assert.Equal("1", _pc.Get(link, "x"));
            Assert.Equal([App], RegistryDump.Parse(_pc.Capture(App, link)).Select(key => key.Path));

            var undo = _pc.Undo();
            undo.SaveRegistry(App);
            Assert.ThrowsAny<IOException>(() => undo.SaveRegistry(link));
            var report = _pc.Restore(DumpOf(new RegistryKeyDump(link, [Text("x", "2")])), App);
            Assert.Single(report.Failed);
            Assert.Equal("1", _pc.Get(target, "x"));

            _pc.Undo().UndoAll();
            Assert.Equal("1", _pc.Get(target, "x"));
        }
    }

    [Fact]
    public void A_link_added_later_is_not_followed_by_undo()
    {
        const string target = @"HKCU\Software\Target";
        _pc.Set(target, "x", "1");
        _pc.Undo().SaveRegistry(App);
        _pc.Key(App).Dispose();
        using (_pc.Link(App + @"\Link", target))
        {
            Assert.ThrowsAny<IOException>(() => _pc.Undo().UndoAll());
            Assert.Equal("1", _pc.Get(target, "x"));
        }
    }

    [Fact]
    public void Undo_restores_previous_values_and_removes_new_ones()
    {
        _pc.Set(App, "changed", "old");
        _pc.Set(App, "added", "x");
        _pc.Set(App + @"\New\Deep", "x", "x");
        var dump = _pc.Capture(App);
        _pc.Delete(App);
        _pc.Set(App, "changed", 5, RegistryValueKind.DWord);
        _pc.SetRaw(App, "broken \ud800", 1, Utf16("not terminated"));
        _pc.Set(App + @"\Stays", "x", "x");
        var before = _pc.State();

        _pc.Restore(dump, App);
        Assert.Equal("old", _pc.Get(App, "changed"));
        // A new store on the same folder stands for a restart.
        _pc.Undo().UndoAll();
        Assert.Equal(before, _pc.State());
        _pc.Undo().UndoAll();
        Assert.Equal(before, _pc.State());
    }

    [Fact]
    public void Undo_keeps_what_was_changed_after_the_restore()
    {
        _pc.Set(@"HKCU\Environment", "Path", @"C:\backup");
        _pc.Set(App, "size", "big");
        var dump = _pc.Capture(@"HKCU\Environment", App);
        _pc.Set(@"HKCU\Environment", "Path", @"C:\old");
        _pc.Delete(App);
        _pc.Restore(dump, @"HKCU\Environment", App);

        // An installer runs, and the app saves something of its own.
        var path = _pc.Get(@"HKCU\Environment", "Path") + @";C:\installer";
        _pc.Set(@"HKCU\Environment", "Path", path);
        _pc.Set(@"HKCU\Environment", "NEW_TOOL", "1");
        _pc.Set(App, "session", "mine");

        _pc.Undo().UndoAll();
        Assert.Equal(path, _pc.Get(@"HKCU\Environment", "Path"));
        Assert.Equal("1", _pc.Get(@"HKCU\Environment", "NEW_TOOL"));
        Assert.Equal("mine", _pc.Get(App, "session"));
        Assert.Null(_pc.Get(App, "size"));
    }

    [Fact]
    public void Undo_deletes_a_key_that_did_not_exist_and_only_that_key()
    {
        _pc.Set(App, "x", "1");
        var dump = _pc.Capture(App);
        _pc.Delete(App);
        _pc.Set(App + "Bar", "x", "1");
        _pc.Restore(dump, App);
        Assert.True(_pc.Exists(App));
        _pc.Undo().UndoAll();
        Assert.False(_pc.Exists(App));
        Assert.True(_pc.Exists(App + "Bar"));
        _pc.Undo().UndoAll();
        Assert.False(_pc.Exists(App));
    }

    [Theory]
    [InlineData(App, App + @"\Sub")]
    [InlineData(App + @"\Sub", App)]
    [InlineData(App + @"\Sub", App + @"\Sub\Missing\Deep")]
    public void Undo_with_nested_saved_keys_ends_at_the_original_state(string first, string second)
    {
        _pc.Set(App, "x", "original");
        _pc.Set(App + @"\Sub", "x", "original");
        var before = _pc.State();
        _pc.Undo().SaveRegistry(first);
        _pc.Set(first, "x", "changed");
        _pc.Undo().SaveRegistry(second);
        _pc.Set(second, "x", "changed");
        _pc.Set(second + @"\New", "x", "changed");
        // The first save per key wins, whatever its case and even after a restart.
        _pc.Undo().SaveRegistry(first.ToUpperInvariant() + "\\");
        Assert.Equal(2, Directory.GetFiles(_pc.UndoFolder).Length);
        _pc.Undo().UndoAll();
        Assert.Equal(before, _pc.State());
    }

    [Fact]
    public void Undo_saves_everything_even_places_a_backup_leaves_out()
    {
        const string desktop = @"HKCU\Control Panel\Desktop";
        _pc.Set(desktop + @"\PerMonitorSettings\A", "x", "1");
        _pc.Set(desktop, "SCRNSAVE.EXE", "a.scr");
        var before = _pc.State();
        _pc.Undo().SaveRegistry(desktop);
        _pc.Delete(desktop);
        _pc.Undo().UndoAll();
        Assert.Equal(before, _pc.State());
    }

    [Fact]
    public void Undo_leaves_subkeys_it_could_not_read_alone()
    {
        _pc.Set(App + @"\Locked", "x", "1");
        using (_pc.Deny(App + @"\Locked", RegistryRights.ReadKey)) _pc.Undo().SaveRegistry(App);
        _pc.Set(App, "new", "1");
        _pc.Undo().UndoAll();
        Assert.Null(_pc.Get(App, "new"));
        Assert.Equal("1", _pc.Get(App + @"\Locked", "x"));
    }

    [Fact]
    public void Save_refuses_keys_that_are_not_the_users_own()
    {
        Assert.Throws<ArgumentException>(() => _pc.Undo().SaveRegistry(@"HKLM\Software\RewindTests"));
        Assert.Throws<ArgumentException>(() => _pc.Undo().SaveRegistry(@"HKCU\\x"));
    }

    [Theory]
    [InlineData("HKCU")]
    [InlineData(@"HKCU\Software")]
    [InlineData(@"HKCU\Control Panel")]
    [InlineData(@"HKCU\Environment")]
    [InlineData(@"HKCU\Software\Microsoft")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion")]
    public void Undo_never_deletes_the_main_keys_or_what_appeared_in_them(string key)
    {
        _pc.Undo().SaveRegistry(key);
        _pc.Set(key, "added", "1");
        _pc.Set(key + @"\InstalledLater", "x", "1");
        _pc.Undo().UndoAll();
        Assert.Null(_pc.Get(key, "added"));
        Assert.Equal("1", _pc.Get(key + @"\InstalledLater", "x"));
    }

    [Fact]
    public void Restoring_everything_below_software_can_be_undone()
    {
        _pc.Set(App, "x", "backup");
        _pc.Set(@"HKCU\Software\Gone\Sub", "x", "backup");
        _pc.Set(@"HKCU\Software\Microsoft\Office\16.0", "x", "backup");
        _pc.Set(CurrentVersion + @"\Themes\Personalize", "ColorPrevalence", 1, RegistryValueKind.DWord);
        var dump = _pc.Capture(@"HKCU\Software", CurrentVersion + @"\Themes\Personalize");
        _pc.Delete(@"HKCU\Software\Gone");
        _pc.Delete(@"HKCU\Software\Microsoft\Office");
        _pc.Set(App, "x", "now");
        _pc.Set(CurrentVersion + @"\Themes\Personalize", "ColorPrevalence", 0, RegistryValueKind.DWord);
        var before = _pc.State();

        Assert.Empty(_pc.Restore(dump, @"HKCU\Software").Failed);
        Assert.Equal("backup", _pc.Get(@"HKCU\Software\Gone\Sub", "x"));
        _pc.Set(@"HKCU\Software\InstalledLater", "x", "1");
        _pc.Undo().UndoAll();

        Assert.True(_pc.Exists(@"HKCU\Software\InstalledLater"));
        _pc.Delete(@"HKCU\Software\InstalledLater");
        Assert.Equal(before, _pc.State());
    }

    [Fact]
    public void One_damaged_undo_file_does_not_stop_the_others()
    {
        foreach (var name in new[] { "A", "B", "C" })
        {
            _pc.Undo().SaveRegistry(@"HKCU\Software\" + name);
            _pc.Set(@"HKCU\Software\" + name, "x", "1");
        }
        var files = Directory.GetFiles(_pc.UndoFolder).Order().ToList();
        Assert.Equal(3, files.Count);
        Assert.All(files, file => Assert.StartsWith("registry", Path.GetFileName(file)));
        File.WriteAllText(files[1], File.ReadAllText(files[1])[..20]);

        Assert.ThrowsAny<IOException>(() => _pc.Undo().UndoAll());

        Assert.False(_pc.Exists(@"HKCU\Software\A"));
        Assert.True(_pc.Exists(@"HKCU\Software\B"));
        Assert.False(_pc.Exists(@"HKCU\Software\C"));
    }

    [Fact]
    public void Undo_refuses_a_file_that_points_outside_the_saved_key()
    {
        _pc.Undo().SaveRegistry(App);
        _pc.Set(App, "x", "1");
        var file = Assert.Single(Directory.GetFiles(_pc.UndoFolder));
        File.WriteAllText(file, File.ReadAllText(file).Replace("HKCU", "HKLM"));
        Assert.ThrowsAny<IOException>(() => _pc.Undo().UndoAll());
        Assert.Equal("1", _pc.Get(App, "x"));
    }

    [Fact]
    public void Undo_with_nothing_saved_does_nothing() => _pc.Undo().UndoAll();

    [Fact]
    public void Values_with_hidden_names_are_not_mistaken_for_others()
    {
        _pc.Set(App, "x", "1");
        _pc.SetHidden(App, "x\0hidden");
        var before = _pc.State();
        Assert.Equal("x", Assert.Single(Assert.Single(RegistryDump.Parse(_pc.Capture(App))).Values).Name);
        _pc.Undo().SaveRegistry(App);
        _pc.Set(App, "x", "2");
        _pc.Undo().UndoAll();
        Assert.Equal(before, _pc.State());

        // One added later can not be removed. Windows would cut its name to "x" and delete that instead.
        _pc.SetHidden(App, "x\0later");
        Assert.ThrowsAny<IOException>(() => _pc.Undo().UndoAll());
        Assert.Equal("1", _pc.Get(App, "x"));
    }
}
