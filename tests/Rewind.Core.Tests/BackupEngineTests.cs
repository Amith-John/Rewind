using Rewind.Core.Backup;
using Rewind.Core.Paths;
using Rewind.Core.Scan;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class BackupEngineTests : IDisposable
{
    private readonly BackupFixture _pc = new();
    private string Pieces => Path.Combine(_pc.Repo.Folder, "objects");

    public void Dispose() => _pc.Dispose();

    private static FileEntry Entry(Snapshot snapshot, string relative) =>
        snapshot.Files.Single(file => file.Path == @"%USERPROFILE%\" + relative);

    [Fact]
    public void First_backup_records_every_file()
    {
        _pc.File(@"Documents\a.txt", "one");
        _pc.File(@"AppData\Roaming\Foo\settings.ini", "two");
        _pc.File("empty.txt", "");
        var snapshot = _pc.Backup();
        Assert.Equal("one", _pc.TextOf(Entry(snapshot, @"Documents\a.txt")));
        Assert.Equal("two", _pc.TextOf(Entry(snapshot, @"AppData\Roaming\Foo\settings.ini")));
        Assert.Equal("", _pc.TextOf(Entry(snapshot, "empty.txt")));
        Assert.Equal(_pc.Profile, snapshot.UserProfile);
        Assert.Equal(snapshot.Files.Count, _pc.Repo.Load(_pc.Repo.ListIds()[0]).Files.Count);
    }

    [Fact]
    public void Large_file_is_split_into_pieces()
    {
        var path = Path.Combine(_pc.Profile, "big.bin");
        using (var file = File.Create(path)) file.SetLength(ObjectStore.MaxPieceBytes + 10L);
        Assert.Equal(2, Entry(_pc.Backup(), "big.bin").Pieces.Count);
    }

    [Fact]
    public void Unchanged_file_is_not_read_again()
    {
        var path = _pc.File("a.txt", "one");
        var first = _pc.Backup();
        using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var second = _pc.Backup();
        Assert.Equal(Entry(first, "a.txt").Pieces, Entry(second, "a.txt").Pieces);
        Assert.Empty(second.Skipped);
    }

    [Fact]
    public void Changed_file_adds_only_its_new_pieces()
    {
        _pc.File("a.txt", "one");
        _pc.File("b.txt", "two");
        _pc.Backup();
        var before = _pc.Repo.Objects.List().Count();
        _pc.File("a.txt", "changed");
        var second = _pc.Backup();
        Assert.Equal(before + 1, _pc.Repo.Objects.List().Count());
        Assert.Equal("changed", _pc.TextOf(Entry(second, "a.txt")));
    }

    [Fact]
    public void Unchanged_file_whose_piece_went_missing_is_stored_again()
    {
        _pc.File("a.txt", "one");
        var first = _pc.Backup();
        _pc.Repo.Objects.Delete(Entry(first, "a.txt").Pieces[0]);
        Assert.Equal("one", _pc.TextOf(Entry(_pc.Backup(), "a.txt")));
    }

    [Fact]
    public void Damaged_previous_snapshot_does_not_stop_a_backup()
    {
        _pc.File("a.txt", "one");
        _pc.Backup();
        File.WriteAllText(Path.Combine(_pc.Repo.Folder, "snapshots", _pc.Repo.ListIds()[0] + ".json.gz"), "garbage");
        Assert.Equal("one", _pc.TextOf(Entry(_pc.Backup(), "a.txt")));
    }

    [Fact]
    public void Cancelled_backup_saves_no_snapshot()
    {
        _pc.File("a.txt");
        using var cancel = new CancellationTokenSource();
        _pc.Repo.Objects = new HookedStore(Pieces, _ => cancel.Cancel());
        Assert.ThrowsAny<OperationCanceledException>(() => _pc.Backup(cancel.Token));
        Assert.Empty(_pc.Repo.ListIds());
    }

    [Fact]
    public void Drive_lost_midway_saves_no_snapshot_and_next_run_succeeds()
    {
        _pc.File("a.txt", "one");
        _pc.File("b.txt", "two");
        var away = _pc.Drive + "-unplugged";
        _pc.Repo.Objects = new HookedStore(Pieces, count =>
        {
            if (count != 2) return;
            File.Move(Path.Combine(_pc.Repo.Folder, "repo.json"), away);
            throw new IOException("The device is not ready.");
        });
        var error = Assert.Throws<DestinationLostException>(() => _pc.Backup());
        Assert.Equal("The backup drive was disconnected. Your earlier backups are safe.", error.Message);
        Assert.Empty(_pc.Repo.ListIds());

        File.Move(away, Path.Combine(_pc.Repo.Folder, "repo.json"));
        _pc.Repo.Objects = new ObjectStore(Pieces);
        Assert.Equal("two", _pc.TextOf(Entry(_pc.Backup(), "b.txt")));
    }

    [Fact]
    public void Write_failure_with_the_drive_still_there_is_not_called_a_disconnection()
    {
        _pc.File("a.txt", "one");
        _pc.Repo.Objects = new HookedStore(Pieces, _ => throw new IOException("CRC error"));
        var error = Assert.Throws<DestinationLostException>(() => _pc.Backup());
        Assert.Equal("Rewind couldn't write to the backup drive. Your earlier backups are safe.", error.Message);
    }

    [Fact]
    public void File_that_changes_once_while_being_read_is_retried()
    {
        var path = _pc.File("a.txt", "one");
        _pc.Repo.Objects = new HookedStore(Pieces, count => { if (count == 1) File.WriteAllText(path, "longer now"); });
        Assert.Equal("longer now", _pc.TextOf(Entry(_pc.Backup(), "a.txt")));
    }

    [Fact]
    public void File_that_keeps_changing_is_skipped()
    {
        var path = _pc.File("a.txt", "one");
        _pc.Repo.Objects = new HookedStore(Pieces, count => File.WriteAllText(path, new string('x', count * 10)));
        var snapshot = _pc.Backup();
        Assert.Equal("Kept changing while it was being copied", Assert.Single(snapshot.Skipped).Reason);
        Assert.Empty(snapshot.Files);
    }

    [Fact]
    public void Locked_file_is_listed_as_skipped_and_the_rest_completes()
    {
        var path = _pc.File("a.txt", "one");
        _pc.File("b.txt", "two");
        using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var snapshot = _pc.Backup();
        Assert.Equal((path, "In use by another app"), (Assert.Single(snapshot.Skipped).Path, snapshot.Skipped[0].Reason));
        Assert.Equal("two", _pc.TextOf(Entry(snapshot, "b.txt")));
    }

    [Fact]
    public void Files_are_read_through_the_shadow_copy_which_is_closed_afterwards()
    {
        _pc.File("a.txt", "live");
        _pc.Temp.File(@"shadow\a.txt", "frozen");
        var shadow = new FakeShadow(_pc.Profile, Path.Combine(_pc.Temp.Path, "shadow"));
        _pc.Shadow = _ => shadow;
        Assert.Equal("frozen", _pc.TextOf(Entry(_pc.Backup(), "a.txt")));
        Assert.True(shadow.Closed);
    }

    private sealed class FakeShadow(string live, string copy) : IShadowCopy
    {
        public bool Closed { get; private set; }
        public string Map(string path) => copy + path[live.Length..];
        public void Dispose() => Closed = true;
    }

    [Fact]
    public void Registry_dump_is_stored_in_pieces()
    {
        var dump = "registry"u8.ToArray();
        var engine = new BackupEngine(_pc.Repo, new FileScanner(ExclusionRules.Default(), _pc.Tokens, []), _pc.Tokens, _ => new LiveFiles(), _pc.Clock);
        var snapshot = engine.Run(new BackupRequest([_pc.Profile], [], dump), null, default);
        Assert.Equal(dump, _pc.Repo.Objects.Get(Assert.Single(snapshot.RegistryPieces)));
    }

    [Fact]
    public void Two_backups_in_the_same_second_get_different_names()
    {
        _pc.Backup();
        _pc.Clock.Now = _pc.Clock.Now.AddMinutes(-1);
        _pc.Backup();
        Assert.Equal(2, _pc.Repo.ListIds().Count);
    }

    [Fact]
    public void Many_files_at_once_are_all_stored_correctly()
    {
        _pc.Workers = 8;
        for (var i = 0; i < 600; i++) _pc.File($@"d{i % 20}\{i}.txt", i % 3 == 0 ? "the same text" : "text " + i);
        var snapshot = _pc.Backup();
        for (var i = 0; i < 600; i++) Assert.Equal(i % 3 == 0 ? "the same text" : "text " + i, _pc.TextOf(Entry(snapshot, $@"d{i % 20}\{i}.txt")));
        Assert.Equal(401, _pc.Repo.Objects.List().Count());
        Assert.Empty(snapshot.Skipped);
        Assert.Empty(Directory.GetFiles(_pc.Repo.Folder, "*.tmp", SearchOption.AllDirectories));
        // All in one file.
        Assert.False(Directory.Exists(Pieces));
        Assert.Single(Directory.GetFiles(Path.Combine(_pc.Repo.Folder, "packs")));
    }

    [Fact]
    public void Failure_among_many_files_gives_one_clear_message()
    {
        _pc.Workers = 8;
        for (var i = 0; i < 100; i++) _pc.File($"{i}.txt", "text " + i);
        _pc.Repo.Objects = new HookedStore(Pieces, count => { if (count > 20) throw new IOException("gone"); });
        Assert.Throws<DestinationLostException>(() => _pc.Backup());
        Assert.Empty(_pc.Repo.ListIds());
        using var cancel = new CancellationTokenSource();
        _pc.Repo.Objects = new HookedStore(Pieces, count => { if (count == 20) cancel.Cancel(); });
        Assert.ThrowsAny<OperationCanceledException>(() => _pc.Backup(cancel.Token));
        Assert.Empty(_pc.Repo.ListIds());
    }

    [Fact]
    public void Making_room_while_many_files_are_copied_loses_nothing()
    {
        var random = new Random(5);
        string Text() => string.Concat(Enumerable.Range(0, 3_000).Select(_ => (char)random.Next(33, 126)));
        for (var round = 0; round < 4; round++)
        {
            for (var i = 0; i < 40; i++) _pc.File($"old{i}.txt", Text());
            _pc.Backup();
        }
        _pc.Workers = 8;
        for (var i = 0; i < 200; i++) _pc.File($"new{i}.txt", "small " + i);
        _pc.Repo.Objects = new HookedStore(Pieces, count =>
        {
            if (count > 50 && _pc.Repo.ListIds().Count > 2) throw new IOException("full", unchecked((int)0x80070070));
        });
        var snapshot = _pc.Backup();
        for (var i = 0; i < 200; i++) Assert.Equal("small " + i, _pc.TextOf(Entry(snapshot, $"new{i}.txt")));
    }

    [Fact]
    public void Workers_that_find_the_drive_full_together_drop_only_one_backup()
    {
        for (var round = 0; round < 6; round++)
        {
            _pc.File("old.txt", "round " + round);
            _pc.Backup();
        }
        _pc.Workers = 4;
        for (var i = 0; i < 4; i++) _pc.File($"new{i}.txt", "small " + i);
        using var together = new Barrier(4);
        _pc.Repo.Objects = new HookedStore(Pieces, count =>
        {
            if (count > 4) return;
            together.SignalAndWait(TimeSpan.FromSeconds(10));
            throw new IOException("full", unchecked((int)0x80070070));
        });
        _pc.Backup();
        Assert.Equal(6, _pc.Repo.ListIds().Count);
    }

    [Fact]
    public void Progress_ends_at_the_total()
    {
        _pc.File("a.txt", "12345");
        _pc.File("b.txt", "12345");
        BackupProgress? last = null;
        _pc.Backup(progress: new Direct(p => last = p));
        Assert.Equal((10L, 10L), (last!.BytesDone, last.BytesTotal));
    }

    private sealed class Direct(Action<BackupProgress> report) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => report(value);
    }
}
