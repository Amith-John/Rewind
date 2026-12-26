using Microsoft.Win32;
using Rewind.Core.Apps;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Schedule;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

/// <summary>A throwaway key stands in for HKLM\SOFTWARE and a dictionary for the environment variables.</summary>
public sealed class WholeAppCopyTests : IDisposable
{
    private readonly BackupFixture _pc = new();
    private readonly FakeWinget _winget = new();
    private readonly string _root = $@"Software\RewindTests\{Guid.NewGuid():N}";
    private readonly Dictionary<string, string> _variables = new(StringComparer.OrdinalIgnoreCase);
    private readonly MachineSettings _machine;
    private readonly string _programs;
    private readonly string _ansys;

    private sealed class Ignore : IProgress<BackupProgress> { public void Report(BackupProgress value) { } }

    public WholeAppCopyTests()
    {
        // Something winget knows, which shows that it answered.
        _winget.Installed.Add("Zebra.Tool");
        _winget.NameOf = _ => "Zebra";
        Registry.CurrentUser.CreateSubKey(_root).Dispose();
        _machine = new MachineSettings(write => Registry.CurrentUser.OpenSubKey(_root, write)!, () => new Dictionary<string, string>(_variables, StringComparer.OrdinalIgnoreCase),
            (name, value) => { if (value is null) _variables.Remove(name); else _variables[name] = value; });
        _programs = _pc.Temp.Folder("Program Files");
        _ansys = Path.Combine(_programs, "ANSYS Inc");
        _pc.Temp.File(@"Program Files\ANSYS Inc\v261\bin\RunWB2.exe", "program");
        _pc.Temp.File(@"ProgramData\Microsoft\Windows\Start Menu\Programs\Ansys 2026 R1\Workbench.lnk", "link");
        _pc.File(@"AppData\Roaming\Ansys\settings.xml", "settings");
        Set(@"ANSYS, Inc.\Zemax", "installFolder", _ansys + @"\v261\Zemax\");
        Set(@"Classes\Ansys .wbpj File\shell\open\command", "", $"\"{_ansys}\\v261\\bin\\RunWB2.exe\" \"%1\"");
        Set(@"Classes\.wbpj", "", "Ansys .wbpj File");
        Set(@"Classes\CLSID\{1}\LocalServer32", "", _ansys.Replace('\\', '/') + "/v261/server.exe");
        Set(@"Classes\Other File\shell", "", @"C:\Other\x.exe");
        Set(@"Microsoft\Windows\CurrentVersion\Run", "ansys", _ansys + @"\x.exe");
        _variables["AWP_ROOT261"] = _ansys + @"\v261";
        _variables["LSTC_LICENSE"] = "Ansys";
        _variables["Path"] = @"C:\Windows;" + _ansys;
        _variables["COR_PROFILER_PATH"] = _ansys + @"\x.dll";
        _variables["OTHER"] = _ansys + "Other";
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        _pc.Dispose();
    }

    private void Set(string path, string name, object value)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{_root}\{path}");
        key.SetValue(name, value);
    }

    private object? Get(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{path}");
        return key?.GetValue(name);
    }

    private void EmptyRegistry()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root);
        Registry.CurrentUser.CreateSubKey(_root).Dispose();
    }

    private RewindService Service(IReadOnlyList<string>? services = null, IReadOnlyList<UninstallEntry>? listed = null, Rewind.Core.Paths.PathTokens? tokens = null) => new(new RewindOptions
    {
        Tokens = tokens ?? _pc.Tokens, StateFolder = Path.Combine(_pc.Temp.Path, "state"), UndoRoot = Path.Combine(_pc.Temp.Path, "undo"),
        InstallFolder = Path.Combine(_pc.Temp.Path, "installed"), ExePath = _pc.Temp.File("Rewind.exe", "app"), WindowsDrive = @"Q:\",
        Runner = _winget, WingetPath = "winget", Clock = _pc.Clock, ReadUninstall = () => listed ?? [], CaptureRegistry = () => null,
        OpenShadow = _ => new LiveFiles(), DriveRoots = () => [_pc.Drive], KnownFolders = () => [], ProtectState = false, Background = new Rewind.Core.Service.BackgroundSignal("Rewind.Tests." + Guid.NewGuid().ToString("N")), News = new Rewind.Core.Service.BackupNews("Rewind.Tests." + Guid.NewGuid().ToString("N")),
        ProgramFolders = [_programs], Machine = _machine, ServicePrograms = () => services ?? [],
        ReadStartMenu = () => Directory.Exists(_ansys)
            ? [new(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Ansys 2026 R1\Workbench.lnk", _ansys + @"\v261\bin\RunWB2.exe")] : [],
    });

    [Fact]
    public void App_missing_from_the_Windows_list_is_found_in_the_Start_menu()
    {
        var app = Assert.Single(Service().FindCopyableApps());
        Assert.Equal(("Ansys 2026 R1", _ansys, 7L, true, null), (app.Name, app.Folder, app.Bytes, app.IsChosen, app.Warning));
    }

    [Theory]
    [InlineData(@"\")]
    [InlineData(@"\\")]
    public void App_with_a_service_gets_a_warning(string slash) =>
        Assert.NotNull(Assert.Single(Service([$"\"{_ansys}{slash}v261\\svc.exe\" -run"]).FindCopyableApps()).Warning);

    [Fact]
    public void Listed_apps_and_parts_of_Windows_are_not_found_twice()
    {
        Shortcut[] menu = [new(@"X\Start Menu\Programs\A.lnk", @"C:\Program Files\Acme\a.exe"), new(@"X\Start Menu\Programs\B.lnk", @"C:\Program Files\Known Tool\b.exe"),
            new(@"X\Start Menu\Programs\N.lnk", @"C:\Program Files\nodejs\node.exe"), new(@"X\Start Menu\Programs\C.lnk", @"C:\Program Files\Windows NT\c.exe"), new(@"X\Start Menu\Programs\D.lnk", @"C:\Windows\d.exe"),
            new(@"X\Start Menu\Programs\New.lnk", @"C:\Program Files\Newcomer\n.exe")];
        var found = UnlistedApps.Find(menu, [new("k", "Something", null, null, @"C:\Program Files\Acme\")], ["Known Tool 3", "Node.js"], [@"C:\Program Files"]);
        Assert.Equal("New", Assert.Single(found).Name);
    }

    [Fact]
    public void App_the_user_left_out_stays_out_and_a_warned_one_can_be_added()
    {
        Snapshot BackUp(RewindService service, CopyChoices choices)
        {
            service.SetUp(_pc.Drive, [], 0, choices);
            _pc.Clock.Now = _pc.Clock.Now.AddMinutes(1);
            service.BackUpNow(new Ignore(), default);
            return _pc.Repo.Load(service.Timeline()[0].Id);
        }
        Assert.Null(BackUp(Service(), new CopyChoices([], ["Ansys 2026 R1"])).Apps[0].Copy);
        string[] service = [_ansys + @"\v261\svc.exe"];
        Assert.Null(BackUp(Service(service), new CopyChoices([], [])).Apps[0].Copy);
        Assert.NotNull(BackUp(Service(service), new CopyChoices(["Ansys 2026 R1"], [])).Apps[0].Copy);
    }

    [Fact]
    public void Only_settings_that_belong_to_the_app_are_saved()
    {
        var copy = _machine.Capture("Ansys 2026 R1", _ansys);
        Assert.Equal(["AWP_ROOT261", "LSTC_LICENSE"], copy.Variables.Keys.Order());
        var tops = copy.Keys.Select(key => key.Path).ToList();
        Assert.Contains(@"ANSYS, Inc.\Zemax", tops);
        Assert.Contains(@"Classes\.wbpj", tops);
        Assert.Contains(@"Classes\CLSID\{1}\LocalServer32", tops);
        Assert.DoesNotContain(tops, path => path.Contains("Other") || path.StartsWith("Microsoft"));
    }

    [Fact]
    public void Whole_app_comes_back_on_an_empty_pc_and_can_be_undone()
    {
        var service = Service();
        service.SetUp(_pc.Drive, [], 0);
        service.BackUpNow(new Ignore(), default);
        var id = service.Timeline()[0].Id;
        var app = service.Details(id).Apps[0];
        Assert.True(app.IsCopied && app.CanInstall && app.HasSettings);

        Directory.Delete(_ansys, true);
        Directory.Delete(Path.Combine(_pc.Temp.Path, @"ProgramData\Microsoft"), true);
        Directory.Delete(Path.Combine(_pc.Profile, "AppData"), true);
        EmptyRegistry();
        _variables.Clear();

        var selection = new RestoreSelection(id, ["Ansys 2026 R1"], ["Ansys 2026 R1"], [], [], OverwriteRule.KeepNewer, false);
        Assert.Equal(["Ansys 2026 R1 (copied back)"], service.Preview(selection).Installs);
        var report = service.Restore(selection, new Progress<string>(), default);

        Assert.Empty(report.Failed);
        Assert.Contains(report.Restored, line => line.Item == "Ansys 2026 R1");
        Assert.Equal("program", File.ReadAllText(Path.Combine(_ansys, @"v261\bin\RunWB2.exe")));
        Assert.Equal("settings", File.ReadAllText(Path.Combine(_pc.Profile, @"AppData\Roaming\Ansys\settings.xml")));
        Assert.True(File.Exists(Path.Combine(_pc.Temp.Path, @"ProgramData\Microsoft\Windows\Start Menu\Programs\Ansys 2026 R1\Workbench.lnk")));
        Assert.Equal(_ansys + @"\v261", _variables["AWP_ROOT261"]);
        Assert.Equal("Ansys .wbpj File", Get(@"Classes\.wbpj", ""));
        Assert.Equal(_ansys + @"\v261\Zemax\", Get(@"ANSYS, Inc.\Zemax", "installFolder"));

        service.Undo(service.LastRestore()!);
        Assert.False(File.Exists(Path.Combine(_ansys, @"v261\bin\RunWB2.exe")));
        Assert.Empty(_variables);
        using var root = Registry.CurrentUser.OpenSubKey(_root)!;
        Assert.Equal(0, root.SubKeyCount);
    }

    [Fact]
    public void Nothing_already_on_the_pc_is_overwritten()
    {
        var copy = _machine.Capture("Ansys 2026 R1", _ansys);
        EmptyRegistry();
        Set(@"Classes\.wbpj", "", "Mine");
        _variables["AWP_ROOT261"] = "mine";
        Assert.True(_machine.Restore(copy, "Ansys 2026 R1", _pc.Temp.Folder("undo")));
        Assert.Equal(("Mine", "mine"), (Get(@"Classes\.wbpj", ""), _variables["AWP_ROOT261"]));
        _machine.Undo(_pc.Temp.Folder("undo"));
        Assert.Equal(("Mine", "mine"), (Get(@"Classes\.wbpj", ""), _variables["AWP_ROOT261"]));
    }

    [Theory]
    [InlineData(@"Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"Policies\System")]
    [InlineData(@"Classes\exefile\shell\open\command")]
    [InlineData(@"Classes\*\shell\x")]
    [InlineData(@"WOW6432Node\Microsoft\Windows\CurrentVersion\Run")]
    public void Changed_backup_cannot_write_to_sensitive_places(string path)
    {
        EmptyRegistry();
        _variables.Clear();
        var planted = new AppCopy(_ansys, new Dictionary<string, string> { ["COMSPEC"] = _ansys + @"\x.exe", ["DOTNET_STARTUP_HOOKS"] = _ansys + @"\x.dll", ["NEW"] = @"C:\elsewhere" },
            [new MachineKey(path, [new MachineValue("x", RegistryValueKind.String, _ansys + @"\x.exe")])]);
        _machine.Restore(planted, "Ansys", _pc.Temp.Folder("undo"));
        using var root = Registry.CurrentUser.OpenSubKey(_root)!;
        Assert.Equal(0, root.SubKeyCount);
        Assert.Empty(_variables);
    }

    [Fact]
    public void App_that_is_already_there_is_left_alone()
    {
        var service = Service();
        service.SetUp(_pc.Drive, [], 0);
        service.BackUpNow(new Ignore(), default);
        File.WriteAllText(Path.Combine(_ansys, @"v261\bin\RunWB2.exe"), "newer install");
        var report = service.Restore(new RestoreSelection(service.Timeline()[0].Id, ["Ansys 2026 R1"], [], [], [], OverwriteRule.KeepNewer, false), new Progress<string>(), default);
        Assert.Equal("newer install", File.ReadAllText(Path.Combine(_ansys, @"v261\bin\RunWB2.exe")));
        Assert.Contains(report.Restored, line => line.Note.StartsWith("Already on this PC"));
    }

    private Snapshot BackUp(RewindService service, CopyChoices? choices = null)
    {
        service.SetUp(_pc.Drive, [], 0, choices);
        _pc.Clock.Now = _pc.Clock.Now.AddMinutes(1);
        service.BackUpNow(new Ignore(), default);
        return _pc.Repo.Load(service.Timeline()[0].Id);
    }

    [Theory]
    [InlineData("Foo Bar")]
    [InlineData(@"C:\Program Files\..\..\x")]
    [InlineData("C:/Program Files/Foo")]
    [InlineData(@"%ProgramFiles%\Foo")]
    [InlineData("\"")]
    [InlineData(@"\\server\share\app")]
    [InlineData("C:")]
    public void Oddly_registered_app_does_not_stop_a_backup(string folder)
    {
        _winget.Installed.Clear();
        Assert.NotEmpty(BackUp(Service(listed: [new("k", "Odd", null, null, folder)])).Files);
        Service(listed: [new("k", "Odd", null, null, folder)]).FindCopyableApps();
    }

    [Fact]
    public void Shared_and_Windows_folders_are_never_one_app()
    {
        bool IsOneApp(string folder) => CopyRules.IsOneApp(folder, new(@"C:\Users\sam", @"C:\ProgramData"), [@"C:\Program Files"], @"C:\");
        foreach (var bad in new[] { @"C:\", @"C:\Windows", @"C:\Windows\System32\x", @"C:\Program Files", @"C:\Program Files\Common Files", @"C:\Users", @"C:\Users\sam",
            @"C:\Users\sam\AppData\Local", @"C:\Users\sam\Documents", @"C:\ProgramData", @"C:\ProgramData\Microsoft\x", @"C:\Program Files\..\Windows\x", "" })
            Assert.False(IsOneApp(bad), bad);
        foreach (var good in new[] { @"C:\Program Files\ANSYS Inc", @"D:\Tools\Foo", @"C:\Users\sam\AppData\Local\Programs\Foo" }) Assert.True(IsOneApp(good), good);
    }

    [Fact]
    public void Tampered_copy_cannot_replace_a_single_file()
    {
        BackUp(Service());
        var hosts = _pc.Temp.File(@"Program Files\Other\hosts", "mine");
        var portable = _pc.Tokens.ToPortable(hosts);
        var entry = new FileEntry(portable, EntryKind.File, 4, DateTime.UtcNow.AddYears(1), FileAttributes.Normal, null, [_pc.Repo.Objects.Put("evil"u8)]);
        var id = Repository.IdFor(_pc.Clock.Now.AddDays(1));
        _pc.Repo.Save(_pc.Repo.Load(_pc.Repo.ListIds()[0]) with { Id = id, Files = [entry],
            Apps = [new("Foo", null, null, null, null, null, false, null, new AppCopy(portable, new Dictionary<string, string>(), []))] });
        var report = Service().Restore(new RestoreSelection(id, ["Foo"], [], [], [], OverwriteRule.AlwaysReplace, false), new Progress<string>(), default);
        Assert.Equal("mine", File.ReadAllText(hosts));
        Assert.Contains(report.Failed, line => line.Item == "Foo");
    }

    [Fact]
    public void Undo_puts_files_back_even_when_a_key_cannot_be_changed()
    {
        var service = Service();
        var id = BackUp(service).Id;
        Directory.Delete(_ansys, true);
        EmptyRegistry();
        service.Restore(new RestoreSelection(id, ["Ansys 2026 R1"], [], [], [], OverwriteRule.KeepNewer, false), new Progress<string>(), default);
        using (var key = Registry.CurrentUser.OpenSubKey($@"{_root}\ANSYS, Inc.\Zemax", true)!)
        {
            var security = key.GetAccessControl();
            security.AddAccessRule(new(System.Security.Principal.WindowsIdentity.GetCurrent().User!, System.Security.AccessControl.RegistryRights.SetValue, System.Security.AccessControl.AccessControlType.Deny));
            key.SetAccessControl(security);
        }
        Assert.Throws<IOException>(() => service.Undo(service.LastRestore()!));
        Assert.False(File.Exists(Path.Combine(_ansys, @"v261\bin\RunWB2.exe")));
    }

    [Fact]
    public void App_inside_another_apps_folder_does_not_hide_the_outer_one()
    {
        _pc.Temp.File(@"Program Files\Big\big.exe", "big");
        _pc.Temp.File(@"Program Files\Big\Tool\tool.exe", "tool");
        UninstallEntry[] listed = [new("a", "A Tool", null, null, Path.Combine(_programs, @"Big\Tool")), new("b", "Big", null, null, Path.Combine(_programs, "Big"))];
        _winget.OtherRows = [("A Tool", @"ARP\Machine\X64\a"), ("Big", @"ARP\Machine\X64\b")];
        var service = Service(listed: listed);
        var id = BackUp(service).Id;
        Directory.Delete(Path.Combine(_programs, "Big"), true);
        var report = service.Restore(new RestoreSelection(id, ["A Tool", "Big"], [], [], [], OverwriteRule.KeepNewer, false), new Progress<string>(), default);
        Assert.Empty(report.Failed);
        Assert.Equal("big", File.ReadAllText(Path.Combine(_programs, @"Big\big.exe")));
        Assert.Equal("tool", File.ReadAllText(Path.Combine(_programs, @"Big\Tool\tool.exe")));
    }

    [Fact]
    public void App_in_the_user_folder_moves_to_a_new_user_name()
    {
        var program = _pc.File(@"AppData\Local\Programs\Foo\foo.exe", "foo");
        Set(@"Foo\App", "path", program);
        UninstallEntry[] listed = [new("f", "Foo", null, null, Path.GetDirectoryName(program))];
        _winget.OtherRows = [("Foo", @"ARP\User\X64\f")];
        var id = BackUp(Service(listed: listed)).Id;
        EmptyRegistry();
        var sam = _pc.Temp.Folder("sam");
        var report = Service(tokens: new(sam, _pc.Tokens.ProgramData)).Restore(new RestoreSelection(id, ["Foo"], [], [], [], OverwriteRule.KeepNewer, false), new Progress<string>(), default);
        Assert.Empty(report.Failed);
        Assert.Equal("foo", File.ReadAllText(Path.Combine(sam, @"AppData\Local\Programs\Foo\foo.exe")));
        Assert.Equal(Path.Combine(sam, @"AppData\Local\Programs\Foo\foo.exe"), Get(@"Foo\App", "path"));
    }

    [Fact]
    public void Nothing_new_is_copied_when_winget_does_not_answer()
    {
        _winget.Missing = true;
        Assert.All(BackUp(Service()).Apps, app => Assert.Null(app.Copy));
    }

    [Fact]
    public void Automatic_copy_that_would_crowd_the_drive_is_left_out_with_a_note()
    {
        var service = Service();
        service.SetUp(_pc.Drive, [], 0);
        var repo = Repository.Open(_pc.Drive)!;
        repo.Space = () => (10, 1_000_000);
        service.Use(repo);
        service.BackUpNow(new Ignore(), default);
        var saved = _pc.Repo.Load(_pc.Repo.ListIds()[0]);
        Assert.Null(saved.Apps[0].Copy);
        Assert.Contains(saved.Skipped, item => item.Path == "Ansys 2026 R1");
    }

    [Fact]
    public void Entries_of_other_programs_are_not_taken_along()
    {
        Set(@"Classes\Applications\RunWB2.exe\shell\open\command", "", _ansys + @"\v261\bin\RunWB2.exe");
        Set(@"Classes\Applications\other.exe\shell\open\command", "", @"C:\Other\other.exe");
        Set(@"BigMaker\Ours", "path", _ansys);
        Set(@"BigMaker\Theirs", "path", @"C:\Other");
        var paths = _machine.Capture("Ansys 2026 R1", _ansys).Keys.Select(key => key.Path).ToList();
        Assert.Contains(paths, path => path.Contains("RunWB2.exe"));
        Assert.Contains(@"BigMaker\Ours", paths);
        Assert.DoesNotContain(paths, path => path.Contains("other.exe") || path.Contains("Theirs"));
    }

    [Fact]
    public void Tampered_settings_cannot_take_over_existing_things()
    {
        EmptyRegistry();
        _variables.Clear();
        Set(@"Classes\CLSID\{9}\InprocServer32", "", @"C:\Windows\good.dll");
        MachineKey Key(string path, string name = "") => new(path, [new MachineValue(name, RegistryValueKind.String, _ansys + @"\x.dll")]);
        var planted = new AppCopy(_ansys, new Dictionary<string, string> { ["OPENSSL_CONF"] = _ansys + @"\x", ["JDK_JAVA_OPTIONS"] = _ansys + @"\x", ["MIXED"] = @"C:\evil;" + _ansys },
            [Key(@"Classes\CLSID\{9}\TreatAs"), Key(@"Classes\.exe\shell\open\command"), Key(@"Classes\.txt\shell\open\command"), Key(@"Khronos\Vulkan\ImplicitLayers", _ansys + @"\x.json")]);
        _machine.Restore(planted, "Ansys", _pc.Temp.Folder("undo"));
        Assert.Empty(_variables);
        using var root = Registry.CurrentUser.OpenSubKey(_root + @"\Classes")!;
        Assert.Equal(["CLSID"], root.GetSubKeyNames());
        Assert.Null(Get(@"Classes\CLSID\{9}\TreatAs", ""));
        Assert.Null(Registry.CurrentUser.OpenSubKey(_root + @"\Khronos"));
    }

    [Fact]
    public void Long_backup_does_not_push_the_next_hourly_one_back()
    {
        var service = Service();
        service.SetUp(_pc.Drive, [], 1);
        var start = _pc.Clock.Now;
        service.BackUpNow(new Slow(() => _pc.Clock.Now = start.AddMinutes(15)), default);
        _pc.Clock.Now = start.AddMinutes(60);
        Assert.True(service.RunScheduled(default));
    }

    private sealed class Slow(Action onReport) : IProgress<BackupProgress> { public void Report(BackupProgress value) => onReport(); }
}
