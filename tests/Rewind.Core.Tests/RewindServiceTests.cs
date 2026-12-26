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
            KnownFolders = () => [], ReadStartMenu = () => [], ServicePrograms = () => [],
            WingetPath = "winget",
            ProtectState = false,
            // Tests must never close the real background app.
            Background = new BackgroundSignal("Rewind.Tests." + Guid.NewGuid().ToString("N")), News = new Rewind.Core.Service.BackupNews("Rewind.Tests." + Guid.NewGuid().ToString("N")),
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

    private void SetUp(int everyHours = 0) => _service.SetUp(_pc.Drive, [], everyHours);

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
        _service.SetUp(_pc.Drive, [games, Path.Combine(_pc.Profile, "Documents")], 0);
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
        SetUp(24);
        Assert.True(File.Exists(Path.Combine(_options.InstallFolder, "Rewind.exe")));
        Assert.Contains(_winget.Installs, line => line.StartsWith("/Create"));
    }

    [Fact]
    public void Nothing_runs_by_itself_when_automatic_backups_are_off()
    {
        SetUp(0);
        Assert.False(_service.IsBackupDue());
    }

    [Fact]
    public void A_backup_is_due_after_the_chosen_time()
    {
        SetUp(24);
        Assert.True(_service.IsBackupDue());
        BackUp();
        Assert.False(_service.IsBackupDue());
        _pc.Clock.Now = _pc.Clock.Now.AddHours(2);
        // Known already, so the drive isn't even looked at.
        Directory.Move(_pc.Drive, _pc.Drive + "2");
        Assert.False(_service.IsBackupDue());
        _pc.Clock.Now = _pc.Clock.Now.AddHours(23);
        Assert.False(_service.IsBackupDue());
        Directory.Move(_pc.Drive + "2", _pc.Drive);
        Assert.True(_service.IsBackupDue());
        using (_pc.Repo.Lock()) Assert.False(_service.IsBackupDue());
        Assert.True(_service.IsBackupDue());
    }

    [Fact]
    public void Set_up_starts_the_background_app_and_replaces_an_older_one_that_is_running()
    {
        var stopped = new ManualResetEventSlim();
        IDisposable? running = null;
        running = _options.Background.Claim(() => { stopped.Set(); running!.Dispose(); });
        Assert.Null(_options.Background.Claim(() => { }));
        var installed = Path.Combine(_options.InstallFolder, "Rewind.exe");
        Directory.CreateDirectory(_options.InstallFolder);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), installed);
        // A running program can't be overwritten.
        using var old = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installed, "-n 60 127.0.0.1") { CreateNoWindow = true })!;
        try
        {
            SetUp(24);
            Assert.True(stopped.IsSet);
            Assert.Equal("app", File.ReadAllText(installed));
            Assert.Contains(_winget.Installs, line => line.StartsWith("/Run"));
        }
        finally { old.Kill(); old.WaitForExit(); }
    }

    [Fact]
    public void Automatic_backups_by_an_older_build_are_noticed_and_a_newer_one_is_not_replaced()
    {
        Assert.False(_service.IsAutomaticOlder());
        SetUp(24);
        Assert.False(_service.IsAutomaticOlder());
        var installed = Path.Combine(_options.InstallFolder, "Rewind.exe");
        File.SetLastWriteTimeUtc(installed, File.GetLastWriteTimeUtc(_options.ExePath).AddDays(-1));
        Assert.True(_service.IsAutomaticOlder());
        Assert.False(_service.AskForBackup());
        var runs = _winget.Installs.Count;
        _service.WakeBackground(); // An older one couldn't read the new backups.
        Assert.Equal(runs, _winget.Installs.Count);
        File.SetLastWriteTimeUtc(installed, File.GetLastWriteTimeUtc(_options.ExePath).AddDays(1));
        Assert.False(_service.IsAutomaticOlder());
        _service.WakeBackground();
        Assert.Contains(_winget.Installs.Skip(runs), line => line.StartsWith("/Run"));
    }

    [Fact]
    public void App_sizes_add_up_to_the_files_that_belong_to_apps()
    {
        _winget.Installed.Clear();
        _winget.Installed.Add("Discord.Discord");
        _pc.File(@"AppData\Roaming\discord\deep\er\cache.txt", "12345");
        SetUp();
        var id = BackUp();
        var share = Assert.Single(_service.AppSizes(id));
        Assert.Equal([_service.Details(id).Apps.Single().Name], share.Apps);
        Assert.Equal(13, share.Bytes);
    }

    [Fact]
    public void This_pc_remembers_its_backups_while_the_drive_is_away()
    {
        SetUp();
        _pc.File("a.txt", "12345");
        var id = BackUp();
        var known = _service.MeasureBackups()!;
        Assert.True(known.BackupBytes > 0);
        Assert.Equal((id, _service.Details(id).FileCount), (known.Backups[0].Id, known.Backups[0].Files!.Value));
        Assert.True(known.Backups[0].NewBytes >= 5);
        Assert.NotNull(known.Backups[0].Seconds);

        Directory.Move(_pc.Drive, _pc.Drive + "-away");
        var away = new RewindService(_options).History()!;
        Assert.Equal(known.Backups, away.Backups);
        Assert.Equal((known.BackupBytes, known.Place), (away.BackupBytes, away.Place));
        Assert.DoesNotContain("a.txt", File.ReadAllText(Path.Combine(_options.StateFolder, "history.json")));
        Directory.Move(_pc.Drive + "-away", _pc.Drive);
    }

    [Fact]
    public void Settings_saved_during_a_backup_leave_the_background_app_alone()
    {
        SetUp(24);
        var stopped = false;
        using var running = _options.Background.Claim(() => stopped = true);
        _service.SetUp(_pc.Drive, [], 6, duringBackup: true);
        Assert.Equal(6, _service.Status().EveryHours);
        _service.SetUp(_pc.Drive, [], 0, duringBackup: true);
        Assert.Equal(0, _service.Status().EveryHours);
        Assert.False(stopped);

        var other = _pc.Temp.Folder("other drive");
        Assert.Throws<InvalidOperationException>(() => _service.SetUp(other, [], 6, duringBackup: true));
        Assert.Equal(_pc.Drive, _service.Status().Destination);
    }

    [Fact]
    public void A_backup_can_be_followed_and_stopped_from_another_window()
    {
        SetUp();
        _pc.File("a.txt");
        var window = new RewindService(_options);
        BackupPhase? seen = null;
        Assert.ThrowsAny<OperationCanceledException>(() => _service.BackUpNow(new Each(_ =>
        {
            Assert.Null(_service.BackupElsewhere());
            seen ??= window.BackupElsewhere()?.Phase;
            window.StopBackupElsewhere();
            Thread.Sleep(200);
        }), default));
        Assert.Equal(BackupPhase.Preparing, seen);
        Assert.Null(window.BackupElsewhere());
        Assert.Empty(_service.Timeline());
    }

    private sealed class Each(Action<BackupProgress> run) : IProgress<BackupProgress> { public void Report(BackupProgress value) => run(value); }

    // ---- Encryption and files

    private const string Password = "a good password";
    private string SavePath => Path.Combine(_pc.Temp.Path, "mine.rewind");
    private RewindService OtherPc(string name = "other") => new(_options with { StateFolder = Path.Combine(_pc.Temp.Path, name) });
    private SavedFile Save(string? password = null) => _service.SaveToFile(SavePath, password, null, new Ignore(), default);
    private NewKey SaveNew(string password)
    {
        var key = _service.MakeKey(password);
        _service.SaveToFile(SavePath, null, key, new Ignore(), default);
        return key;
    }
    private NewKey SetUpEncrypted(string drive, string password = Password, int everyHours = 0)
    {
        var key = _service.MakeKey(password);
        _service.SetUp(drive, [], everyHours, null, null, key);
        return key;
    }
    private string NewDrive(string name) => _pc.Temp.Folder(name);

    [Fact]
    public void Encrypted_backups_work_without_asking_here_and_need_the_password_elsewhere()
    {
        var drive = NewDrive("secret");
        var recovery = SetUpEncrypted(drive).RecoveryKey;
        var id = BackUp();
        // A restart of the app still knows the key.
        var again = new RewindService(_options);
        Assert.Contains(again.Browse(id, "%USERPROFILE%"), item => item.Name == "loose.txt");
        Assert.Equal(new PlaceInfo(BackupsHere.Open, true), again.Inspect(drive));

        var other = OtherPc();
        Assert.Equal(new PlaceInfo(BackupsHere.NeedsPassword, true), other.Inspect(drive));
        Assert.Throws<LockedBackupException>(() => other.OpenBackups(drive));
        Assert.Throws<WrongPasswordException>(() => other.OpenBackups(drive, "wrong password"));
        other.OpenBackups(drive, recovery);
        Assert.Equal(id, other.Timeline()[0].Id);
        OtherPc("third").SetUp(drive, [], 0, null, Password);
    }

    [Fact]
    public void An_encrypted_backup_swapped_for_an_open_one_gets_no_more_files()
    {
        var drive = NewDrive("secret");
        SetUpEncrypted(drive);
        BackUp();
        var info = Path.Combine(Repository.FolderIn(drive), "repo.json");
        File.WriteAllText(info, $"{{\"Id\":\"{Repository.Open(drive)!.Id}\",\"FormatVersion\":1}}");
        Assert.Throws<InvalidOperationException>(() => new RewindService(_options).BackUpNow(new Ignore(), default));
        Assert.Throws<InvalidOperationException>(() => new RewindService(_options).SetUp(drive, [], 0));

        // Nor does one that was locked with somebody else's key.
        var (theirs, _, _) = KeyInfo.Create("their password");
        File.WriteAllText(info, System.Text.Json.JsonSerializer.Serialize(new { Repository.Open(drive)!.Id, FormatVersion = 2, Lock = theirs }));
        Assert.ThrowsAny<InvalidOperationException>(() => new RewindService(_options).BackUpNow(new Ignore(), default));
    }

    [Fact]
    public void Existing_open_backups_cannot_be_given_a_password()
    {
        Assert.Throws<InvalidOperationException>(() => SetUpEncrypted(_pc.Drive));
        Assert.Null(_service.Status().Destination);
    }

    [Fact]
    public void A_set_up_that_fails_leaves_the_working_backups_as_they_were()
    {
        SetUp(24);
        BackUp();
        var drive = NewDrive("secret");
        var broken = new RewindService(_options with { ExePath = Path.Combine(_pc.Temp.Path, "missing.exe"), InstallFolder = NewDrive("elsewhere") });
        Assert.ThrowsAny<IOException>(() => broken.SetUp(drive, [], 24, null, null, _service.MakeKey(Password)));
        _pc.Clock.Now = _pc.Clock.Now.AddDays(2);
        foreach (var service in new[] { broken, new RewindService(_options) })
        {
            Assert.Equal((_pc.Drive, true), (service.Status().Destination, service.Status().Connected));
            Assert.True(service.IsBackupDue());
        }
        // The new folder can be used after all, with the key that was shown.
        Assert.Equal(new PlaceInfo(BackupsHere.Open, true), _service.Inspect(drive));
        Assert.Throws<InvalidOperationException>(() => _service.SetUp(drive, [], 0, null, null, _service.MakeKey(Password)));
        _service.SetUp(drive, [], 24);
        Assert.Equal(drive, _service.Status().Destination);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Another_drive_under_the_same_letter_is_never_touched(bool encrypted)
    {
        var other = OtherPc();
        other.SetUp(_pc.Drive, [], 0);
        for (var i = 0; i < 3; i++)
        {
            _pc.File("loose.txt", "theirs " + i);
            _pc.Clock.Now = _pc.Clock.Now.AddDays(1);
            other.BackUpNow(new Ignore(), default);
        }
        Directory.Move(_pc.Drive, _pc.Drive + "B");
        Directory.CreateDirectory(_pc.Drive);
        if (encrypted) SetUpEncrypted(_pc.Drive, everyHours: 6);
        else _service.SetUp(_pc.Drive, [], 6);
        BackUp();
        Directory.Move(_pc.Drive, _pc.Drive + "A");
        Directory.Move(_pc.Drive + "B", _pc.Drive);
        var before = Directory.GetFiles(_pc.Drive, "*", SearchOption.AllDirectories);
        for (var i = 0; i < 10; i++)
        {
            _pc.Clock.Now = _pc.Clock.Now.AddHours(6);
            Assert.False(_service.IsBackupDue());
            Assert.Throws<InvalidOperationException>(() => _service.BackUpNow(new Ignore(), default));
        }
        Assert.Equal(before, Directory.GetFiles(_pc.Drive, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_lost_information_file_is_mended_from_its_copy_and_without_both_nothing_is_overwritten()
    {
        SetUp();
        var id = BackUp();
        var folder = Repository.FolderIn(_pc.Drive);
        File.Delete(Path.Combine(folder, "repo.json"));
        Assert.Equal(id, new RewindService(_options).Timeline()[0].Id);
        File.WriteAllText(Path.Combine(folder, "repo.json"), "{ dam");
        Assert.Equal(id, new RewindService(_options).Timeline()[0].Id);
        File.Delete(Path.Combine(folder, "repo.json"));
        File.Delete(Path.Combine(folder, "repo-copy.json"));
        Assert.Throws<InvalidOperationException>(() => SetUpEncrypted(_pc.Drive));
        Assert.False(File.Exists(Path.Combine(folder, "repo.json")));
        // Unencrypted ones can still be read, so they are simply picked up again.
        SetUp();
        Assert.Equal(id, _service.Timeline()[0].Id);
    }

    [Fact]
    public void Asking_for_automatic_backups_outweighs_an_earlier_quit()
    {
        var quit = Path.Combine(_options.StateFolder, RewindService.QuitFile);
        Directory.CreateDirectory(_options.StateFolder);
        File.WriteAllText(quit, "1 2");
        SetUp(0);
        Assert.True(File.Exists(quit));
        SetUp(24);
        Assert.False(File.Exists(quit));
    }

    [Fact]
    public void An_encrypted_file_swapped_for_a_new_open_one_gets_nothing()
    {
        SetUp();
        BackUp();
        SaveNew(Password);
        File.Delete(SavePath);
        ArchiveFile.Create(SavePath).Dispose();
        var length = new FileInfo(SavePath).Length;
        Assert.Throws<InvalidOperationException>(() => Save());
        Assert.Equal(length, new FileInfo(SavePath).Length);
        // Deleting it and saving without a password is the person's own choice.
        File.Delete(SavePath);
        Assert.Equal(1, Save().Added);
        Assert.Equal(0, Save().Added);
    }

    [Fact]
    public void Two_drives_with_a_file_of_the_same_name_can_both_be_added_to()
    {
        SetUp();
        BackUp();
        Save();
        File.Move(SavePath, SavePath + ".open-one");
        SaveNew(Password);
        File.Move(SavePath, SavePath + ".locked-one");
        File.Move(SavePath + ".open-one", SavePath);
        _pc.File("loose.txt", "changed");
        BackUp();
        Assert.Equal(1, Save().Added);
        File.Move(SavePath, SavePath + ".open-one");
        File.Move(SavePath + ".locked-one", SavePath);
        Assert.Equal(1, Save().Added);
    }

    [Fact]
    public void Continuing_a_restore_from_another_folder_asks_for_that_folder()
    {
        SetUp();
        var other = OtherPc();
        var second = NewDrive("second");
        other.SetUp(second, [], 0);
        other.BackUpNow(new Ignore(), default);
        _service.OpenBackups(second);
        using var cancel = new CancellationTokenSource();
        var selection = new RestoreSelection(_service.Timeline()[0].Id, [], [], [@"%USERPROFILE%\Documents"], [], OverwriteRule.KeepNewer, false);
        Assert.ThrowsAny<OperationCanceledException>(() => _service.Restore(selection, new StopAt("Restoring Documents", cancel), cancel.Token));
        Assert.Equal(second, new RewindService(_options).UnfinishedNeeds());
    }

    [Fact]
    public void A_restore_stopped_by_a_restart_knows_which_file_it_came_from()
    {
        SetUp();
        var id = BackUp();
        Save();
        _pc.File(@"Pictures\cat.jpg", "cat");
        var other = OtherPc();
        other.OpenBackups(SavePath);
        using var cancel = new CancellationTokenSource();
        var selection = new RestoreSelection(id, [], [], [@"%USERPROFILE%\Documents"], [], OverwriteRule.KeepNewer, false);
        Assert.ThrowsAny<OperationCanceledException>(() => other.Restore(selection, new StopAt("Restoring Documents", cancel), cancel.Token));
        Assert.Null(other.UnfinishedNeeds());
        var restarted = OtherPc();
        Assert.Equal(SavePath, restarted.UnfinishedNeeds());
        restarted.OpenBackups(SavePath);
        Assert.Null(restarted.UnfinishedNeeds());
        restarted.Restore(restarted.Unfinished()!, new Progress<string>(), default);
        Assert.Null(restarted.Unfinished());
        Assert.Null(restarted.UnfinishedNeeds());
    }

    [Fact]
    public void Saving_to_a_file_adds_to_it_and_restores_on_another_pc()
    {
        SetUp();
        var first = BackUp();
        Assert.Equal(new SavedFile(1, 0), Save());
        Assert.Equal(SavePath, _service.LastSavedFile());
        _pc.File(@"Documents\Work\letter.txt", "a newer letter");
        BackUp();
        Assert.Equal(1, Save().Added);
        Assert.Equal(0, Save().Added);

        var other = OtherPc();
        Assert.Equal(new PlaceInfo(BackupsHere.Open, false), other.Inspect(SavePath));
        other.OpenBackups(SavePath);
        Assert.Equal(2, other.Timeline().Count);
        Assert.Equal((SavePath, true), (other.Status().Destination, other.Status().Connected));
        Assert.Equal(["Documents", "Loose files in your user folder"], other.Details(first).Folders.Select(folder => folder.Label));
        var letter = Path.Combine(_pc.Profile, @"Documents\Work\letter.txt");
        other.Restore(new RestoreSelection(first, [], [], [@"%USERPROFILE%\Documents"], [], OverwriteRule.AlwaysReplace, false), new Progress<string>(), default);
        Assert.Equal("letter", File.ReadAllText(letter));
    }

    [Fact]
    public void An_encrypted_file_from_encrypted_backups_opens_elsewhere_with_its_own_password()
    {
        SetUpEncrypted(NewDrive("secret"), "password of the drive");
        BackUp();
        SaveNew(Password);
        _pc.File("loose.txt", "changed");
        BackUp();
        Assert.Equal(new SavedFile(1, 0), Save());
        var other = OtherPc();
        Assert.Equal(new PlaceInfo(BackupsHere.NeedsPassword, true), other.Inspect(SavePath));
        Assert.Throws<WrongPasswordException>(() => other.CheckPassword(SavePath, "password of the drive"));
        other.OpenBackups(SavePath, Password);
        Assert.Equal(2, other.Timeline().Count);
        Assert.Contains(other.Browse(other.Timeline()[0].Id, "%USERPROFILE%"), item => item is { Name: "loose.txt", Bytes: 7 });
    }

    [Fact]
    public void Stopping_the_first_save_leaves_no_file_and_stopping_a_later_one_keeps_it()
    {
        SetUp();
        BackUp();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _service.SaveToFile(SavePath, null, null, new Ignore(), cancel.Token));
        Assert.False(File.Exists(SavePath));
        Save();
        _pc.File("loose.txt", "changed");
        BackUp();
        Assert.ThrowsAny<OperationCanceledException>(() => _service.SaveToFile(SavePath, null, null, new Ignore(), cancel.Token));
        var other = OtherPc();
        other.OpenBackups(SavePath);
        Assert.Single(other.Timeline());
    }

    [Fact]
    public void Somebody_elses_file_is_never_overwritten()
    {
        SetUp();
        BackUp();
        File.WriteAllText(SavePath, "precious");
        Assert.Throws<NotAnArchiveException>(() => Save());
        Assert.Equal("precious", File.ReadAllText(SavePath));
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
    public void Undoing_a_stopped_restore_makes_the_next_one_start_afresh()
    {
        _pc.File(@"Pictures\cat.jpg", "cat");
        SetUp();
        var id = BackUp();
        var letter = Path.Combine(_pc.Profile, @"Documents\Work\letter.txt");
        Directory.Delete(Path.Combine(_pc.Profile, "Documents"), true);
        var selection = new RestoreSelection(id, [], [], [@"%USERPROFILE%\Documents", @"%USERPROFILE%\Pictures"], [], OverwriteRule.KeepNewer, false);
        for (var round = 0; round < 2; round++)
        {
            using var cancel = new CancellationTokenSource();
            Assert.ThrowsAny<OperationCanceledException>(() => _service.Restore(selection, new StopAt("Restoring Pictures", cancel), cancel.Token));
            Assert.True(File.Exists(letter));
            _service.Undo(_service.LastRestore()!);
            Assert.False(File.Exists(letter));
            Assert.Null(_service.Unfinished());
        }
        _service.Restore(selection, new Progress<string>(), default);
        Assert.True(File.Exists(letter));
    }

    private sealed class StopAt(string step, CancellationTokenSource cancel) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value != step) return;
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
        }
    }

    [Fact]
    public void Copying_files_out_is_never_offered_as_a_restore_to_undo()
    {
        SetUp();
        var id = BackUp();
        _service.CopyOut(id, [@"%USERPROFILE%\Documents"], _pc.Temp.Folder("copies"), default);
        Assert.Empty(_service.UndoPoints());
        _service.Restore(new RestoreSelection(id, ["Discord"], [], [], [], OverwriteRule.KeepNewer, true), new Progress<string>(), default);
        Assert.Null(_service.LastRestore());
    }

    [Fact]
    public void Undo_refuses_to_go_through_a_folder_that_became_a_link()
    {
        SetUp();
        var id = BackUp();
        _pc.File(@"Documents\Work\letter.txt", "changed!");
        _service.Restore(new RestoreSelection(id, [], [], [@"%USERPROFILE%\Documents"], [], OverwriteRule.AlwaysReplace, false), new Progress<string>(), default);
        var work = Path.Combine(_pc.Profile, @"Documents\Work");
        var elsewhere = _pc.Temp.Folder("elsewhere");
        var theirs = _pc.Temp.File(@"elsewhere\letter.txt", "not mine");
        Directory.Move(work, work + "-moved");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{work}\" \"{elsewhere}\"") { CreateNoWindow = true })!.WaitForExit();
        Assert.Throws<IOException>(() => _service.Undo(_service.LastRestore()!));
        Assert.Equal("not mine", File.ReadAllText(theirs));
        Assert.Single(Directory.GetFiles(elsewhere));
        Directory.Delete(work);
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
