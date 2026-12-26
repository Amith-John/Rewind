using System.Security.Cryptography;
using Rewind.Core.Backup;
using Rewind.Core.Paths;
using Rewind.Core.Restore;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class ArchiveTests : IDisposable
{
    private readonly BackupFixture _pc = new();
    private string File => Path.Combine(_pc.Temp.Path, "mine.rewind");

    public void Dispose() => _pc.Dispose();

    private static string Noise(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes / 2));

    private ArchiveResult Save(ArchiveFile to, CancellationToken cancel = default, IProgress<BackupProgress>? progress = null, long every = 4L << 30) =>
        new ArchiveSaver(_pc.Repo, to) { CommitEvery = every }.Run(_pc.Clock.Now, progress, cancel);

    private ArchiveResult SaveToFile()
    {
        using var file = System.IO.File.Exists(File) ? ArchiveFile.Open(File, writable: true) : ArchiveFile.Create(File);
        return Save(file);
    }

    private static string TextOf(IBackupSource source, Snapshot snapshot, string name) =>
        string.Concat(snapshot.Files.Single(file => file.Path.EndsWith(name, StringComparison.Ordinal)).Pieces.Select(piece => System.Text.Encoding.UTF8.GetString(source.Get(piece))));

    [Fact]
    public void Holds_every_backup_and_its_files()
    {
        _pc.File("a.txt", "one");
        var first = _pc.Backup();
        _pc.File("a.txt", "second");
        var second = _pc.Backup();
        Assert.Equal(2, SaveToFile().Added);
        using var file = ArchiveFile.Open(File);
        Assert.Equal([second.Id, first.Id], file.ListIds());
        Assert.Equal("one", TextOf(file, file.Load(first.Id), "a.txt"));
        Assert.Equal("second", TextOf(file, file.Load(second.Id), "a.txt"));
    }

    [Fact]
    public void Saving_again_adds_only_what_changed()
    {
        _pc.File("big.txt", Noise(3_000_000));
        _pc.Backup();
        SaveToFile();
        var before = new FileInfo(File).Length;
        for (var day = 0; day < 5; day++)
        {
            _pc.File("small.txt", "day " + day);
            _pc.Backup();
            Assert.Equal(1, SaveToFile().Added);
        }
        Assert.InRange(new FileInfo(File).Length - before, 1, 60_000);
        Assert.Equal(0, SaveToFile().Added);
    }

    [Fact]
    public void Space_of_thinned_backups_is_used_again()
    {
        for (var hour = 0; hour < 12; hour++)
        {
            _pc.File("changes.txt", Noise(1_000_000));
            _pc.Clock.Now = _pc.Clock.Now.AddDays(1);
            // Two a day, of which only one is kept once they are more than a day old.
            _pc.Backup();
            _pc.File("changes.txt", Noise(1_000_000));
            _pc.Backup();
            SaveToFile();
        }
        using var file = ArchiveFile.Open(File);
        Assert.Equal(_pc.Repo.ListIds(), file.ListIds());
        foreach (var id in file.ListIds()) Assert.Equal(1_000_000, TextOf(file, file.Load(id), "changes.txt").Length);
        var needed = file.ListIds().Count * 500_000L; // The random bytes behind the text, which no compression can beat.
        Assert.InRange(new FileInfo(File).Length, needed, needed + 2_500_000);
    }

    [Fact]
    public void A_save_cut_short_at_any_write_leaves_the_last_one_whole()
    {
        for (var i = 0; i < 6; i++) _pc.File($"f{i}.txt", Noise(20_000));
        var first = _pc.Backup();
        SaveToFile();
        var good = System.IO.File.ReadAllBytes(File);
        for (var i = 0; i < 4; i++) _pc.File($"f{i}.txt", Noise(20_000));
        var second = _pc.Backup();
        using (var file = ArchiveFile.Open(File, writable: true))
        {
            foreach (var piece in second.Files.SelectMany(entry => entry.Pieces)) file.Put(piece, _pc.Repo.Get(piece));
            file.Keep(new HashSet<string>(), second.Files.SelectMany(entry => entry.Pieces).ToHashSet());
            file.Save(second);
            file.Commit();
        }
        var after = System.IO.File.ReadAllBytes(File);

        // Everything but the commit slots reached the drive, in any mixture: the first save must still open and be right.
        var random = new Random(1);
        for (var round = 0; round < 40; round++)
        {
            var mixed = good.Concat(new byte[Math.Max(0, after.Length - good.Length)]).ToArray();
            for (var at = 16384; at < after.Length; at += 512)
                if (random.Next(2) == 0) Array.Copy(after, at, mixed, at, Math.Min(512, after.Length - at));
            System.IO.File.WriteAllBytes(File, mixed);
            using var file = ArchiveFile.Open(File);
            Assert.Equal([first.Id], file.ListIds());
            foreach (var entry in file.Load(first.Id).Files) foreach (var piece in entry.Pieces) file.Get(piece);
        }
    }

    [Fact]
    public void A_torn_commit_slot_falls_back_to_the_last_save()
    {
        _pc.File("a.txt", "one");
        var first = _pc.Backup();
        using (var file = ArchiveFile.Create(File)) { file.Put(PieceCodec.NameOf("x"u8), "x"u8); file.Save(first); file.Commit(); file.Save(first with { Id = "2027-01-01T000000Z" }); file.Commit(); }
        // Commits 1, 2 and 3 used the slots at 8192, 4096 and 8192.
        using (var raw = new FileStream(File, FileMode.Open)) { raw.Position = 8192 + 70; raw.WriteByte(0xFF); }
        using var after = ArchiveFile.Open(File, writable: true);
        Assert.Equal([first.Id], after.ListIds());
    }

    [Fact]
    public void Stopping_keeps_what_was_copied_for_next_time()
    {
        for (var i = 0; i < 30; i++) _pc.File($"f{i}.txt", Noise(1000));
        _pc.Backup();
        using var file = ArchiveFile.Create(File);
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => Save(file, cancel.Token, new Act(report => { if (report.BytesDone > 3000) cancel.Cancel(); })));
        Assert.Empty(file.ListIds());
        long again = 0;
        Save(file, default, new Act(report => again = report.BytesTotal));
        Assert.InRange(again, 1, 29 * 1000);
        Assert.Single(file.ListIds());
    }

    private sealed class Act(Action<BackupProgress> act) : IProgress<BackupProgress> { public void Report(BackupProgress value) => act(value); }

    [Fact]
    public void Splits_into_parts_and_shrinks_again()
    {
        for (var i = 0; i < 20; i++) _pc.File($"f{i}.txt", Noise(50_000));
        var snapshot = _pc.Backup();
        using (var file = ArchiveFile.Create(File, partBytes: 100_000)) Save(file, every: 100_000);
        Assert.All(Directory.GetFiles(_pc.Temp.Path, "mine.rewind*"), part => Assert.True(new FileInfo(part).Length <= 100_000));
        Assert.True(System.IO.File.Exists(File + ".006"));
        using (var file = ArchiveFile.Open(File, writable: true))
        {
            foreach (var entry in file.Load(snapshot.Id).Files) foreach (var piece in entry.Pieces) file.Get(piece);
            file.Keep(new HashSet<string>(), new HashSet<string>());
            file.Commit();
            file.Commit();
            file.Commit();
            file.Trim();
        }
        Assert.False(System.IO.File.Exists(File + ".002"));
        using var small = ArchiveFile.Open(File);
        Assert.Empty(small.ListIds());
    }

    [Fact]
    public void A_missing_part_reads_as_damage_not_as_a_crash()
    {
        for (var i = 0; i < 20; i++) _pc.File($"f{i}.txt", Noise(50_000));
        var snapshot = _pc.Backup();
        using (var file = ArchiveFile.Create(File, partBytes: 100_000)) Save(file);
        var parts = Directory.GetFiles(_pc.Temp.Path, "mine.rewind.*").Where(part => part != File).ToList();
        Assert.True(parts.Count > 3);
        foreach (var part in parts)
        {
            System.IO.File.Move(part, part + ".away");
            var problem = Assert.ThrowsAny<Exception>(() =>
            {
                using var after = ArchiveFile.Open(File);
                foreach (var entry in after.Load(snapshot.Id).Files) foreach (var piece in entry.Pieces) after.Get(piece);
            });
            Assert.True(problem is DamagedPieceException or DamagedSnapshotException || problem.Message.Contains("Keep all its parts"), problem.ToString());
            System.IO.File.Move(part + ".away", part);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Damage_anywhere_is_noticed(bool encrypted)
    {
        for (var i = 0; i < 5; i++) _pc.File($"f{i}.txt", Noise(3000));
        var snapshot = _pc.Backup();
        BackupKey? key = null;
        KeyInfo? info = null;
        if (encrypted) (info, key, _) = KeyInfo.Create("a good password");
        using (var file = ArchiveFile.Create(File, info, key)) Save(file);
        var whole = System.IO.File.ReadAllBytes(File);
        var truth = snapshot.Files.SelectMany(file => file.Pieces).ToHashSet();
        var random = new Random(3);
        for (var round = 0; round < 200; round++)
        {
            var bytes = whole.ToArray();
            bytes[random.Next(bytes.Length)] ^= (byte)random.Next(1, 256);
            System.IO.File.WriteAllBytes(File, bytes);
            try
            {
                using var file = ArchiveFile.Open(File);
                if (key is not null) file.UseKey(key);
                foreach (var id in file.ListIds()) foreach (var piece in file.Load(id).Files.SelectMany(entry => entry.Pieces)) { file.Get(piece); Assert.Contains(piece, truth); }
            }
            catch (Exception e) when (e is NotAnArchiveException or DamagedPieceException or DamagedSnapshotException) { }
        }
    }

    [Theory, InlineData(100_000L), InlineData(0L)]
    public void Nothing_is_added_to_a_file_whose_end_is_missing(long part)
    {
        void Update() { using var file = System.IO.File.Exists(File) ? ArchiveFile.Open(File, writable: true) : ArchiveFile.Create(File, partBytes: part); Save(file); }
        _pc.File("big.bin", Noise(120_000));
        _pc.Backup();
        Update();
        _pc.File("big.bin", Noise(20_000));
        _pc.Backup();
        Update();
        _pc.Clock.Now = _pc.Clock.Now.AddDays(2);
        _pc.File("c.txt", "c");
        _pc.Backup();
        Update();
        for (var i = 0; i < 6; i++) _pc.File($"n{i}.bin", Noise(150_000));
        _pc.Backup();
        Update();
        // The index now sits in a gap near the front, so the file still opens.
        if (part > 0) System.IO.File.Delete(Directory.GetFiles(_pc.Temp.Path, "mine.rewind.*").Order().Last());
        else using (var raw = new FileStream(File, FileMode.Open)) raw.SetLength(raw.Length * 2 / 3);
        _pc.File("zz.txt", "newer");
        _pc.Backup();
        Assert.Throws<NotAnArchiveException>(Update);
        using var left = ArchiveFile.Open(File);
        Assert.NotEmpty(left.ListIds());
    }

    [Fact]
    public void A_failed_save_gives_its_space_back()
    {
        _pc.File("a.txt", "one");
        _pc.Backup();
        SaveToFile();
        var before = new FileInfo(File).Length;
        for (var i = 0; i < 10; i++) _pc.File($"n{i}.bin", Noise(400_000));
        _pc.Backup();
        using (var file = ArchiveFile.Open(File, writable: true))
            Assert.Throws<IOException>(() => Save(file, default, new Act(report => { if (report.BytesTotal > 0 && report.BytesDone > report.BytesTotal * 0.8) throw new IOException("full", unchecked((int)0x80070070)); })));
        Assert.InRange(new FileInfo(File).Length, before - 5000, before + 5000);
        Assert.Equal(1, SaveToFile().Added);
    }

    [Fact]
    public void Too_little_room_is_noticed_before_writing_and_the_backup_drive_keeps_some_free()
    {
        for (var i = 0; i < 10; i++) _pc.File($"n{i}.bin", Noise(400_000));
        _pc.Backup();
        using var file = ArchiveFile.Create(File);
        // 3 MB free would do, but not when 5% of this drive must stay free.
        Assert.Throws<NoRoomForFileException>(() => new ArchiveSaver(_pc.Repo, file) { Space = () => (3_000_000, 40_000_000) }.Run(_pc.Clock.Now, null, default));
        Assert.Equal(1, new ArchiveSaver(_pc.Repo, file) { Space = () => (5_000_000, 40_000_000) }.Run(_pc.Clock.Now, null, default).Added);
    }

    [Fact]
    public void One_bad_spot_in_the_header_does_not_lock_the_file_and_is_mended()
    {
        _pc.File("a.txt", "one");
        var snapshot = _pc.Backup();
        var (info, key, recovery) = KeyInfo.Create("a good password");
        using (var file = ArchiveFile.Create(File, info, key)) Save(file);
        void Damage(long at) { using var raw = new FileStream(File, FileMode.Open); raw.Position = at; raw.WriteByte(0xEE); }
        Damage(3);
        using (var file = ArchiveFile.Open(File, writable: true)) { file.Unlock(recovery); Assert.Equal([snapshot.Id], file.ListIds()); }
        Damage(3 * 4096 + 100);
        using (var file = ArchiveFile.Open(File, writable: true)) file.Unlock("a good password");
        Damage(100);
        using (var file = ArchiveFile.Open(File)) file.Unlock("a good password");
    }

    [Fact]
    public void One_unreadable_piece_is_counted_and_the_rest_is_saved()
    {
        _pc.Repo.Objects = new ObjectStore(Path.Combine(_pc.Repo.Folder, "objects")); // One file for each piece.
        _pc.File("a.txt", "one");
        var first = _pc.Backup();
        _pc.File("a.txt", "two");
        var second = _pc.Backup();
        var hash = first.Files.SelectMany(file => file.Pieces).First();
        using var held = new FileStream(Path.Combine(_pc.Repo.Folder, "objects", hash[..2], hash), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(new ArchiveResult(2, 1), SaveToFile());
        using var file = ArchiveFile.Open(File);
        Assert.Equal("two", TextOf(file, file.Load(second.Id), "a.txt"));
    }

    [Fact]
    public void A_hole_left_by_a_drive_that_did_not_answer_is_filled_next_time_and_never_replaces_a_whole_backup()
    {
        _pc.Repo.Objects = new ObjectStore(Path.Combine(_pc.Repo.Folder, "objects")); // One file for each piece.
        _pc.File("a.txt", "morning");
        var morning = _pc.Backup();
        SaveToFile();
        _pc.File("a.txt", "evening");
        var evening = _pc.Backup();
        var hash = evening.Files.SelectMany(file => file.Pieces).First();
        _pc.Clock.Now = _pc.Clock.Now.AddDays(3); // Now only one of that day's backups stays.
        using (new FileStream(Path.Combine(_pc.Repo.Folder, "objects", hash[..2], hash), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(new ArchiveResult(1, 1), SaveToFile());
        using (var file = ArchiveFile.Open(File))
        {
            Assert.Equal([evening.Id, morning.Id], file.ListIds());
            Assert.Equal([evening.Id], file.Incomplete);
            Assert.Equal("morning", TextOf(file, file.Load(morning.Id), "a.txt"));
        }
        Assert.Equal(new ArchiveResult(0, 0), SaveToFile());
        using var mended = ArchiveFile.Open(File);
        Assert.Equal([evening.Id], mended.ListIds());
        Assert.Empty(mended.Incomplete);
        Assert.Equal("evening", TextOf(mended, mended.Load(evening.Id), "a.txt"));
    }

    [Fact]
    public void An_up_to_date_file_needs_no_free_space()
    {
        _pc.File("a.txt", "one");
        _pc.Backup();
        SaveToFile();
        using var file = ArchiveFile.Open(File, writable: true);
        Assert.Equal(0, new ArchiveSaver(_pc.Repo, file) { Space = () => (1_000, 40_000_000) }.Run(_pc.Clock.Now, null, default).Added);
    }

    [Fact]
    public void Other_files_are_refused_and_left_alone()
    {
        System.IO.File.WriteAllText(File, "my own notes");
        Assert.Throws<NotAnArchiveException>(() => ArchiveFile.Open(File, writable: true));
        Assert.Throws<IOException>(() => ArchiveFile.Create(File));
        Assert.Equal("my own notes", System.IO.File.ReadAllText(File));
    }

    [Fact]
    public void Only_one_writer_at_a_time()
    {
        using var file = ArchiveFile.Create(File);
        Assert.Throws<ArchiveInUseException>(() => ArchiveFile.Open(File));
    }

    [Fact]
    public void Encrypted_file_shows_nothing_and_opens_with_password_or_recovery_key()
    {
        _pc.File("secret-name.txt", "secret words, long enough to be found again");
        var snapshot = _pc.Backup();
        var (info, key, recovery) = KeyInfo.Create("a good password");
        using (var file = ArchiveFile.Create(File, info, key)) Save(file);
        var text = System.Text.Encoding.Latin1.GetString(System.IO.File.ReadAllBytes(File));
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain(_pc.Repo.ListIds()[0], text);
        foreach (var piece in snapshot.Files.SelectMany(entry => entry.Pieces)) Assert.DoesNotContain(System.Text.Encoding.Latin1.GetString(Convert.FromHexString(piece)), text);

        using var opened = ArchiveFile.Open(File);
        Assert.True(opened.IsLocked);
        Assert.Throws<LockedBackupException>(() => opened.ListIds());
        Assert.Throws<WrongPasswordException>(() => opened.Unlock("not the password"));
        opened.Unlock(recovery.ToLowerInvariant().Replace('-', ' ').Replace('0', 'o'));
        Assert.Equal([snapshot.Id], opened.ListIds());
        opened.Unlock("a good password");
        Assert.StartsWith("secret words", TextOf(opened, opened.Load(snapshot.Id), "secret-name.txt"));
    }

    [Fact]
    public void Files_can_be_restored_from_it()
    {
        _pc.File(@"Documents\a.txt", "from the file");
        var snapshot = _pc.Backup();
        SaveToFile();
        var other = _pc.Temp.Folder("other");
        using var file = ArchiveFile.Open(File);
        var report = new RestoreReport();
        new FileRestorer(file, _pc.Tokens, new UndoStore(_pc.Temp.Folder("undo"))).Restore(file.Load(snapshot.Id).Files, OverwriteRule.KeepNewer, other, report, default);
        Assert.Empty(report.Failed);
        Assert.Equal("from the file", System.IO.File.ReadAllText(Directory.GetFiles(other, "a.txt", SearchOption.AllDirectories).Single()));
    }

    [Fact]
    public void Backups_leave_rewind_files_out_and_say_so()
    {
        _pc.File("copy.rewind", "x");
        _pc.File("copy.rewind.002", "x");
        _pc.File("notes.txt", "x");
        var snapshot = _pc.Backup();
        Assert.Single(snapshot.Files, file => file.Kind == EntryKind.File);
        Assert.Equal(2, snapshot.Skipped.Count(item => item.Reason == "Rewind's own backup file"));
    }
}

public sealed class EncryptedFolderTests : IDisposable
{
    private readonly TempFolder _drive = new();
    private readonly KeyInfo _info;
    private readonly BackupKey _key;
    private readonly Repository _repo;

    public EncryptedFolderTests()
    {
        (_info, _key, _) = KeyInfo.Create("a good password");
        _repo = Repository.Create(_drive.Path, _info);
        _repo.UseKey(_key);
    }

    public void Dispose() => _drive.Dispose();

    [Fact]
    public void Pieces_and_records_are_hidden_but_come_back()
    {
        var hash = _repo.Objects.Put("some secret contents"u8);
        _repo.Save(RepositoryTests.Sample());
        Assert.Equal(hash, _repo.Objects.Put("some secret contents"u8));
        Assert.Equal([hash], _repo.Objects.List());
        Assert.True(_repo.Objects.Exists(hash));
        foreach (var file in Directory.GetFiles(_drive.Path, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(hash[..16], file);
            Assert.DoesNotContain("secret", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file)));
        }
        var again = Repository.Open(_drive.Path)!;
        Assert.True(again.IsLocked);
        Assert.Throws<LockedBackupException>(() => again.Load(RepositoryTests.Sample().Id));
        Assert.Throws<LockedBackupException>(() => again.Get(hash));
        Assert.Throws<LockedBackupException>(() => again.Save(RepositoryTests.Sample()));
        again.Unlock("a good password");
        Assert.Equal("some secret contents", System.Text.Encoding.UTF8.GetString(again.Get(hash)));
        Assert.Equal("Discord", again.Load(RepositoryTests.Sample().Id).Apps[0].Name);
    }

    [Fact]
    public void Unencrypted_or_swapped_pieces_are_refused()
    {
        _repo.Objects = new ObjectStore(Path.Combine(_repo.Folder, "objects")) { Key = _key };
        var (one, two) = (_repo.Objects.Put("one"u8), _repo.Objects.Put("two"u8));
        string PathOf(string hash) => Path.Combine(_repo.Folder, "objects", _key.HideName(hash)[..2], _key.HideName(hash));
        File.Copy(PathOf(two), PathOf(one), overwrite: true);
        Assert.Throws<DamagedPieceException>(() => _repo.Get(one));
        File.WriteAllBytes(PathOf(one), [0, .. "one"u8]);
        Assert.Throws<DamagedPieceException>(() => _repo.Get(one));
    }

    [Fact]
    public void Older_versions_are_told_they_cannot_read_it_and_plain_backups_stay_as_they_were()
    {
        Assert.Contains("\"FormatVersion\":2", File.ReadAllText(Path.Combine(_repo.Folder, "repo.json")));
        var plain = Repository.Create(Path.Combine(_drive.Path, "plain"));
        var text = File.ReadAllText(Path.Combine(plain.Folder, "repo.json"));
        Assert.Contains("\"FormatVersion\":1", text);
        Assert.DoesNotContain("Lock", text);
    }

    [Fact]
    public void Short_passwords_are_refused() => Assert.Throws<InvalidOperationException>(() => KeyInfo.Create("1234567"));
}
