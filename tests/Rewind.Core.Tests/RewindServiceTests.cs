using Rewind.Core.Apps;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Schedule;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class RewindServiceTests : IDisposable
{
    private readonly BackupFixture _pc = new();
    private readonly FakeWinget _winget = new();
    private readonly RewindOptions _options;
    private readonly RewindService _service;

    private sealed class Ignore : IProgress<BackupProgress> { public void Report(BackupProgress value) { } }

    public RewindServiceTests()
    {
        _pc.File(@"Documents\Work\letter.txt", "letter");
        _pc.File("loose.txt", "loose");
        _pc.File(@"AppData\Roaming\discord\settings.json", "settings");
        _winget.Installed.Add("Discord.Discord");
        _options = new RewindOptions
        {
            Tokens = _pc.Tokens,
            StateFolder = Path.Combine(_pc.Temp.Path, "state"),
            UndoRoot = Path.Combine(_pc.Temp.Path, "undo"),
            InstallFolder = Path.Combine(_pc.Temp.Path, "installed"),
            ExePath = _pc.Temp.File("Rewind.exe", "app"),
            WindowsDrive = @"Q:\",
            Runner = _winget,
            Clock = _pc.Clock,
            ReadUninstall = () => [],
            CaptureRegistry = () => null,
            OpenShadow = _ => new LiveFiles(),
            DriveRoots = () => [_pc.Drive],
            KnownFolders = () => [],
            WingetPath = "winget",
            ProtectState = false,
        };
        _service = new RewindService(_options);
    }

    public void Dispose() => _pc.Dispose();

    private string BackUp()
    {
        _pc.Clock.Now = _pc.Clock.Now.AddMinutes(1);
        _service.BackUpNow(new Ignore(), default);
        return _service.Timeline()[0].Id;
    }

    private void SetUp(bool daily = false) => _service.SetUp(_pc.Drive, [], daily);

    [Fact]
    public void Fresh_pc_has_no_destination() => Assert.Null(_service.Status().Destination);

    [Fact]
    public void Windows_drive_is_refused() =>
        Assert.Equal("Choose a drive other than the one Windows is on.", _service.WhyNotUsable(@"Q:\Backups"));

    [Fact]
    public void Missing_folder_is_refused() => Assert.NotNull(_service.WhyNotUsable(Path.Combine(_pc.Temp.Path, "nope")));

    [Fact]
    public void Usable_folder_leaves_nothing_behind_when_checked()
    {
        var folder = _pc.Temp.Folder("usb");
        Assert.Null(_service.WhyNotUsable(folder));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void Backup_then_status_and_timeline()
    {
        SetUp();
        BackUp();
        var status = _service.Status();
        Assert.True(status.Connected);
        Assert.Equal(_service.Timeline()[0].TakenUtc, status.LastBackupUtc);
        Assert.True(File.Exists(Path.Combine(_pc.Repo.Folder, "Rewind.exe")));
    }

    [Fact]
    public void Details_list_apps_folders_and_what_will_happen()
    {
        SetUp();
        _winget.Installed.Clear();
        _winget.Installed.Add("Discord.Discord");
        var details = _service.Details(BackUp());
        var app = Assert.Single(details.Apps);
        Assert.True(app.CanInstall && app.HasSettings && !app.IsGuess);
        Assert.Equal(["Documents", "Loose files in your user folder"], details.Folders.Select(folder => folder.Label));
        Assert.Equal(1, details.Folders[0].FileCount);
    }

    [Fact]
    public void Browse_walks_down_the_folders()
    {
        SetUp();
        var id = BackUp();
        Assert.Contains(_service.Browse(id, ""), item => item is { Portable: "%USERPROFILE%", IsFolder: true });
        Assert.Equal(["AppData", "Documents", "loose.txt"], _service.Browse(id, "%USERPROFILE%").Select(item => item.Name));
        Assert.Equal(("letter.txt", 6L), _service.Browse(id, @"%USERPROFILE%\Documents\Work").Select(item => (item.Name, item.Bytes)).Single());
    }

    [Fact]
    public void Extra_folders_are_backed_up_once_even_inside_the_profile()
    {
        var games = _pc.Temp.Folder("games");
        _pc.Temp.File(@"games\save.dat");
        _service.SetUp(_pc.Drive, [games, Path.Combine(_pc.Profile, "Documents")], false);
        var files = _pc.Repo.Load(BackUp()).Files.Where(file => file.Kind == EntryKind.File).Select(file => file.Path).ToList();
        Assert.Equal(files.Distinct().Count(), files.Count);
        Assert.Contains(Path.Combine(games, "save.dat"), files);
    }

    [Fact]
    public void Unplugged_drive_shows_as_not_connected_and_backup_says_so()
    {
        SetUp();
        Directory.Move(_pc.Drive, _pc.Drive + "2");
        Assert.False(_service.Status().Connected);
        var error = Assert.Throws<InvalidOperationException>(() => _service.BackUpNow(new Ignore(), default));
        Assert.Equal("Connect your backup drive and try again.", error.Message);
        Directory.Move(_pc.Drive + "2", _pc.Drive);
    }

    [Fact]
    public void Daily_backup_installs_the_app_and_registers_the_task()
    {
        SetUp(daily: true);
        Assert.True(File.Exists(Path.Combine(_options.InstallFolder, "Rewind.exe")));
        Assert.Contains(_winget.Installs, line => line.StartsWith("/Create"));
    }

    [Fact]
    public void Scheduled_run_only_backs_up_when_due()
    {
        SetUp();
        Assert.True(_service.RunScheduled(default));
        _pc.Clock.Now = _pc.Clock.Now.AddHours(2);
        Assert.False(_service.RunScheduled(default));
        _pc.Clock.Now = _pc.Clock.Now.AddHours(23);
        Assert.True(_service.RunScheduled(default));
    }

    [Fact]
    public void Fresh_pc_can_open_existing_backups_without_setting_up()
    {
        SetUp();
        BackUp();
        var fresh = new RewindService(_options with { StateFolder = Path.Combine(_pc.Temp.Path, "other") });
        fresh.OpenBackups(_pc.Drive);
        Assert.Single(fresh.Timeline());
        Assert.Null(AppConfig.Load(Path.Combine(_pc.Temp.Path, "other")));
        Assert.Throws<InvalidOperationException>(() => fresh.OpenBackups(_pc.Temp.Folder("empty")));
    }

    [Fact]
    public void Restore_then_undo()
    {
        SetUp();
        var id = BackUp();
        var letter = _pc.File(@"Documents\Work\letter.txt", "changed!");
        var selection = new RestoreSelection(id, [], [], [@"%USERPROFILE%\Documents"], [], OverwriteRule.AlwaysReplace, false);
        _service.Restore(selection, new Progress<string>(), default);
        Assert.Equal("letter", File.ReadAllText(letter));
        _service.Undo(_service.UndoPoints()[0]);
        Assert.Equal("changed!", File.ReadAllText(letter));
        Assert.Empty(_service.UndoPoints());
    }

    [Fact]
    public void Copy_out_leaves_the_original_alone()
    {
        SetUp();
        var id = BackUp();
        var letter = _pc.File(@"Documents\Work\letter.txt", "changed!");
        var target = _pc.Temp.Folder("copies");
        _service.CopyOut(id, [@"%USERPROFILE%\Documents\Work"], target, default);
        Assert.Equal("letter", File.ReadAllText(Path.Combine(target, @"Documents\Work\letter.txt")));
        Assert.Equal("changed!", File.ReadAllText(letter));
    }
}
