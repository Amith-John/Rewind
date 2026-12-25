using System.Security.Cryptography;
using System.Text;
using Rewind.Core.Apps;
using Rewind.Core.Backup;
using Rewind.Core.History;
using Rewind.Core.Restore;
using Rewind.Core.Schedule;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

/// <summary>Situations found by review that could lose a backup or harm the PC.</summary>
public sealed class ReviewFixTests : IDisposable
{
    private readonly BackupFixture _pc = new();
    private readonly FakeWinget _winget = new();

    private sealed class Ignore : IProgress<BackupProgress> { public void Report(BackupProgress value) { } }

    public void Dispose() => _pc.Dispose();

    private RewindOptions Options(string pcName = "PC-A") => new()
    {
        Tokens = _pc.Tokens, StateFolder = Path.Combine(_pc.Temp.Path, "state-" + pcName), UndoRoot = Path.Combine(_pc.Temp.Path, "undo"),
        InstallFolder = Path.Combine(_pc.Temp.Path, "installed"), ExePath = _pc.Temp.File("Rewind.exe", "app"), WindowsDrive = @"Q:\",
        Runner = _winget, WingetPath = "winget", Clock = _pc.Clock, ReadUninstall = () => [new("Discord", "Discord", "1", "Discord Inc.", null)],
        CaptureRegistry = () => null, OpenShadow = _ => new LiveFiles(), DriveRoots = () => [_pc.Drive], KnownFolders = () => [], ReadStartMenu = () => [], ServicePrograms = () => [],
        PcName = pcName, ProtectState = false, Background = new Rewind.Core.Service.BackgroundSignal("Rewind.Tests." + Guid.NewGuid().ToString("N")), News = new Rewind.Core.Service.BackupNews("Rewind.Tests." + Guid.NewGuid().ToString("N")),
    };

    private void PlantHalfWrittenPiece(string content)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        _pc.Temp.File($@"drive\Rewind Backups\objects\{hash[..2]}\{hash}", "");
    }

    [Fact]
    public void Half_written_piece_from_an_interrupted_backup_is_written_again()
    {
        _pc.File("a.txt", "precious");
        _pc.Repo.Objects = new HookedStore(Path.Combine(_pc.Repo.Folder, "objects"), _ => throw new IOException("gone"));
        Assert.Throws<DestinationLostException>(() => _pc.Backup());
        PlantHalfWrittenPiece("precious");
        _pc.Repo.Objects = new ObjectStore(Path.Combine(_pc.Repo.Folder, "objects"));
        Assert.Equal("precious", _pc.TextOf(Assert.Single(_pc.Backup().Files)));
    }

    [Fact]
    public void Leftover_piece_the_drive_cannot_read_does_not_block_backups()
    {
        _pc.File("a.txt", "precious");
        _pc.Repo.BeginWriting();
        PlantHalfWrittenPiece("something else");
        var piece = Directory.GetFiles(Path.Combine(_pc.Repo.Folder, "objects"), "*", SearchOption.AllDirectories).Single();
        using var unreadable = new FileStream(piece, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal("precious", _pc.TextOf(Assert.Single(_pc.Backup().Files)));
        Assert.False(_pc.Repo.WasInterrupted);
    }

    [Fact]
    public void Record_the_drive_cannot_read_is_skipped_and_nothing_is_deleted()
    {
        _pc.File("a.txt", "one");
        var first = _pc.Backup();
        using var unreadable = new FileStream(Path.Combine(_pc.Repo.Folder, "snapshots", first.Id + ".json.gz"), FileMode.Open, FileAccess.Read, FileShare.None);
        var second = _pc.Backup();
        Assert.Equal(2, _pc.Repo.ListIds().Count);
        Assert.Contains(second.Skipped, item => item.Path == "An earlier backup");
    }

    [Fact]
    public void Last_good_backup_survives_a_full_drive_even_beside_a_misdated_one()
    {
        var random = new Random(1);
        void Big(string name) => _pc.File(name, string.Concat(Enumerable.Range(0, 40_000).Select(_ => (char)random.Next(33, 126))));
        Big("a.txt");
        _pc.Clock.Now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _pc.Backup();
        _pc.Clock.Now = new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc);
        Big("a.txt");
        _pc.Backup();
        Big("a.txt");
        var good = _pc.Backup();
        _pc.File("b.txt", "new");
        _pc.Repo.Objects = new HookedStore(Path.Combine(_pc.Repo.Folder, "objects"), _ => throw new IOException("full", unchecked((int)0x80070070)));
        Assert.Throws<DestinationFullException>(() => _pc.Backup());
        Assert.Contains(good.Id, _pc.Repo.ListIds());
    }

    [Fact]
    public void Restarted_backup_can_be_cancelled_before_reading_leftovers()
    {
        _pc.File("a.txt", "precious");
        _pc.Repo.BeginWriting();
        PlantHalfWrittenPiece("something else");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _pc.Backup(cancel.Token));
        Assert.Single(_pc.Repo.Objects.List());
    }

    [Fact]
    public void Pcs_with_non_english_names_are_told_apart()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.NotEqual(Repository.IdFor(now, "ДОМ"), Repository.IdFor(now, "ОФИС"));
        Assert.NotEqual("", Repository.PcOf(Repository.IdFor(now, "ДОМ")));
        Assert.Equal("PC-A", Repository.PcOf(Repository.IdFor(now, "PC-A")));
    }

    [Fact]
    public void Files_from_a_network_folder_can_be_copied_back_out()
    {
        const string path = @"\\nas\me\Documents\letter.txt";
        Assert.Equal(path, _pc.Tokens.ToLocal(path));
        Assert.Throws<InvalidDataException>(() => _pc.Tokens.ToLocal(@"\\?\C:\Windows\x"));
        Assert.Throws<InvalidDataException>(() => _pc.Tokens.ToLocal(@"\\.\C:\x"));
        var entry = new FileEntry(path, EntryKind.File, 5, DateTime.UtcNow, FileAttributes.Normal, null, [_pc.Repo.Objects.Put("hello"u8)]);
        var report = new RestoreReport();
        var target = _pc.Temp.Folder("out");
        new FileRestorer(_pc.Repo, _pc.Tokens, new UndoStore(_pc.Temp.Folder("u"))).Restore([entry], OverwriteRule.KeepNewer, target, report, default);
        Assert.Empty(report.Failed);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(target, @"nas\me\Documents\letter.txt")));
    }

    [Fact]
    public void Extra_folder_around_the_profile_does_not_break_later_backups()
    {
        _pc.File("a.txt", "one");
        var service = new RewindService(Options());
        service.SetUp(_pc.Drive, [_pc.Temp.Path], 0);
        for (var i = 0; i < 2; i++)
        {
            _pc.Clock.Now = _pc.Clock.Now.AddMinutes(1);
            service.BackUpNow(new Ignore(), default);
        }
        var paths = _pc.Repo.Load(_pc.Repo.ListIds()[0]).Files.Select(file => file.Path).ToList();
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(@"%USERPROFILE%\a.txt", paths);
    }

    [Fact]
    public void Second_pc_on_the_same_drive_is_backed_up_too()
    {
        _pc.File("a.txt", "one");
        var (a, b) = (new RewindService(Options("PC-A")), new RewindService(Options("PC-B")));
        a.SetUp(_pc.Drive, [], 24);
        b.SetUp(_pc.Drive, [], 24);
        Assert.True(a.RunScheduled(default));
        Assert.Null(b.Status().LastBackupUtc);
        Assert.True(b.RunScheduled(default));
        Assert.Equal(2, b.Timeline().Count);
    }

    [Fact]
    public void Pruning_keeps_the_newest_backup_of_every_pc()
    {
        var old = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
        Snapshot Of(DateTime time, string pc) => RepositoryTests.Sample(Repository.IdFor(time, pc)) with { Files = [] };
        _pc.Repo.Save(Of(old, "PC-B"));
        _pc.Repo.Save(Of(old.AddDays(1), "PC-A"));
        _pc.Repo.Save(Of(old.AddDays(200), "PC-A"));
        var cleaner = new HistoryCleaner(_pc.Repo);
        while (cleaner.DropOldest(new HashSet<string>())) { }
        Assert.Equal(["PC-A", "PC-B"], _pc.Repo.ListIds().Select(Repository.PcOf));
    }

    [Fact]
    public void Backup_that_loses_its_source_is_not_saved()
    {
        for (var i = 0; i < 5; i++) _pc.File($"{i}.txt", "text " + i);
        var copy = _pc.Temp.Folder("shadow");
        foreach (var file in Directory.GetFiles(_pc.Profile)) File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        var shadow = new MovedFiles(_pc.Profile, copy);
        _pc.Shadow = _ => shadow;
        _pc.Repo.Objects = new HookedStore(Path.Combine(_pc.Repo.Folder, "objects"), count => { if (count == 2) shadow.Copy = copy + "-gone"; });
        Assert.Throws<SourceLostException>(() => _pc.Backup());
        Assert.Empty(_pc.Repo.ListIds());
    }

    private sealed class MovedFiles(string live, string copy) : IShadowCopy
    {
        public string Copy { get; set; } = copy;
        public string Map(string path) => Copy + path[live.Length..];
        public void Dispose() { }
    }

    [Fact]
    public void Failed_app_lookup_keeps_known_ids_and_says_so()
    {
        var service = new RewindService(Options());
        service.SetUp(_pc.Drive, [], 0);
        _winget.Installed.Add("Discord.Discord");
        _winget.NameOf = _ => "Discord";
        service.BackUpNow(new Ignore(), default);
        _winget.Missing = true;
        _pc.Clock.Now = _pc.Clock.Now.AddMinutes(1);
        service.BackUpNow(new Ignore(), default);
        var details = service.Details(service.Timeline()[0].Id);
        Assert.True(Assert.Single(details.Apps).CanInstall);
        Assert.Contains(details.Skipped, item => item.Path == "List of apps");
    }

    [Fact]
    public void Documents_moved_to_another_folder_are_backed_up()
    {
        var moved = _pc.Temp.Folder("moved");
        _pc.Temp.File(@"moved\letter.txt");
        var service = new RewindService(Options() with { KnownFolders = () => [moved, Path.Combine(_pc.Profile, "Desktop")] });
        service.SetUp(_pc.Drive, [], 0);
        service.BackUpNow(new Ignore(), default);
        Assert.Contains(_pc.Repo.Load(_pc.Repo.ListIds()[0]).Files, file => file.Path == Path.Combine(moved, "letter.txt"));
    }

    [Fact]
    public void Backups_in_a_subfolder_are_found_after_the_drive_letter_changes()
    {
        var before = _pc.Temp.Folder(@"driveE\Backups");
        var service = new RewindService(Options());
        service.SetUp(before, [], 0);
        Assert.Equal(["Backups", ""], DestinationFinder.PlacesOn([@"F:\"], @"E:\Backups").Select(place => place[3..]));
        Assert.Equal([@"F:\"], DestinationFinder.PlacesOn([@"F:\"], @"\\server\share"));
    }

    [Fact]
    public void Backup_dated_in_the_future_does_not_push_out_the_one_just_made()
    {
        var random = new Random(1);
        string Text() => string.Concat(Enumerable.Range(0, 40_000).Select(_ => (char)random.Next(33, 126)));
        _pc.File("big.txt", Text());
        _pc.Clock.Now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _pc.Backup();
        _pc.Clock.Now = new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc);
        _pc.File("big.txt", Text() + "x");
        _pc.Repo.Space = () => (_pc.Repo.ListIds().Count > 1 ? 4_000 : 6_000, 100_000);
        var made = _pc.Backup();
        Assert.Contains(made.Id, _pc.Repo.ListIds());
    }

    [Fact]
    public void Backup_dated_in_the_future_does_not_make_every_hour_due()
    {
        var service = new RewindService(Options());
        service.SetUp(_pc.Drive, [], 24);
        _pc.Clock.Now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        service.BackUpNow(new Ignore(), default);
        _pc.Clock.Now = new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(service.RunScheduled(default));
        _pc.Clock.Now = _pc.Clock.Now.AddHours(1);
        Assert.False(service.RunScheduled(default));
    }

    [Fact]
    public void Unreadable_record_is_set_aside_and_mentioned()
    {
        _pc.File("a.txt", "one");
        var first = _pc.Backup();
        File.WriteAllText(Path.Combine(_pc.Repo.Folder, "snapshots", first.Id + ".json.gz"), "garbage");
        var second = _pc.Backup();
        Assert.Equal([second.Id], _pc.Repo.ListIds());
        Assert.Contains(second.Skipped, item => item.Reason.Contains("damaged"));
        Assert.Single(Directory.GetFiles(Path.Combine(_pc.Repo.Folder, "snapshots"), "*.damaged"));
    }

    [Fact]
    public void Damaged_registry_settings_are_reported_as_failed()
    {
        var saved = _pc.Backup();
        var broken = saved with { Id = Repository.IdFor(new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc)), RegistryPieces = [new string('b', 64)] };
        _pc.Repo.Save(broken);
        var runner = new RestoreRunner(_pc.Repo, _pc.Tokens, AppSettingsMatcher.FromJson("[]"), new AppInstaller(new WingetClient(_winget), _winget),
            new AppCloser(TimeSpan.Zero), _pc.Temp.Folder("state"), _pc.Temp.Folder("undo"), _pc.Clock);
        var report = runner.Run(new RestoreSelection(broken.Id, [], [], [], ["Mouse and keyboard"], OverwriteRule.KeepNewer, false), new Progress<string>(), default);
        Assert.Contains(report.Failed, line => line.Item == "Mouse and keyboard");
        Assert.DoesNotContain(report.Restored, line => line.Item == "Mouse and keyboard");
    }

    [Fact]
    public void State_folder_made_by_someone_else_is_not_trusted() =>
        Assert.False(ProtectedFolder.IsTrusted(_pc.Temp.Folder("planted")));

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.30.319.0_x64__8wekyb3d8bbwe", true)]
    [InlineData(@"C:\Users\me\Microsoft.DesktopAppInstaller_1.30.319.0_x64__8wekyb3d8bbwe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\..\..\Users\me\Microsoft.DesktopAppInstaller_1_x64__8wekyb3d8bbwe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\Evil.DesktopAppInstaller_1_x64__abc", false)]
    public void Only_the_protected_winget_is_accepted(string folder, bool accepted) =>
        Assert.Equal(accepted, WingetLocator.IsProtected(folder, @"C:\Program Files"));
}
