using System.Security.Cryptography;
using Rewind.Core.Backup;
using Rewind.Core.History;
using Rewind.Core.Paths;
using Rewind.Core.Scan;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

/// <summary>Small pieces stored together in packs: nothing may get lost when things go wrong halfway.</summary>
public sealed class PackTests : IDisposable
{
    private static readonly (KeyInfo Info, BackupKey Key, string) Lock = KeyInfo.Create("a good password");
    private readonly TempFolder _temp = new();
    private readonly TestClock _clock = new();
    private readonly string _me, _drive;
    private readonly PathTokens _tokens;

    public PackTests()
    {
        (_me, _drive) = (_temp.Folder("me"), _temp.Folder("drive"));
        _tokens = new PathTokens(_me, _temp.Folder("ProgramData"));
    }

    public void Dispose() => _temp.Dispose();

    private static IOException Full() => new("full", unchecked((int)0x80070070));

    private Repository Open(string drive, bool encrypted = false, int fullAt = 40_000)
    {
        var repo = Repository.Open(drive) ?? Repository.Create(drive, encrypted ? Lock.Info : null);
        if (encrypted) repo.UseKey(Lock.Key);
        repo.Objects.Packs.FullAt = fullAt;
        return repo;
    }

    private Snapshot BackUp(Repository repo, int workers = 4)
    {
        _clock.Now = _clock.Now.AddMinutes(1);
        return new BackupEngine(repo, new FileScanner(ExclusionRules.Default(), _tokens, [repo.Folder]), _tokens, _ => new LiveFiles(), _clock) { Workers = workers }
            .Run(new BackupRequest([_me], [], null), null, default);
    }

    private readonly Dictionary<string, byte[]> _files = [];

    /// <summary>Random contents, so nothing compresses away.</summary>
    private void Write(string name, int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(_me, name), bytes);
        _files[name] = bytes;
    }

    private static void AssertHolds(Repository repo, Snapshot snapshot, Dictionary<string, byte[]> files)
    {
        foreach (var (name, bytes) in files)
        {
            var entry = snapshot.Files.Single(file => file.Path.EndsWith("\\" + name));
            Assert.Equal(bytes, entry.Pieces.SelectMany(repo.Objects.Get).ToArray());
        }
    }

    private static string[] PacksIn(Repository repo) => Directory.GetFiles(Path.Combine(repo.Folder, "packs"));

    /// <summary>What would be on the drive if the power went now.</summary>
    private string PowerCut(int number)
    {
        var copy = Path.Combine(_temp.Path, "cut" + number);
        foreach (var file in Directory.GetFiles(_drive, "*", SearchOption.AllDirectories).Where(file => Path.GetFileName(file) != "in-use"))
        {
            var to = Path.Combine(copy, Path.GetRelativePath(_drive, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var into = File.Create(to);
            from.CopyTo(into);
        }
        return copy;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Loose_and_packed_pieces_work_together(bool encrypted)
    {
        var repo = Open(_drive, encrypted);
        // As an earlier version left it.
        repo.Objects = new ObjectStore(Path.Combine(repo.Folder, "objects")) { Key = encrypted ? Lock.Key : null };
        for (var i = 0; i < 10; i++) Write($"old{i}", 3000 + i, i);
        var old = BackUp(repo);
        var before = new Dictionary<string, byte[]>(_files);
        Assert.False(Directory.Exists(Path.Combine(repo.Folder, "packs")));
        Assert.Contains(encrypted ? "\"FormatVersion\":2" : "\"FormatVersion\":1", File.ReadAllText(Path.Combine(repo.Folder, "repo.json")));

        repo = Open(_drive, encrypted);
        for (var i = 0; i < 40; i++) Write($"new{i}", i * 100, 100 + i);
        Write("large", 300_000, 7);
        var snapshot = BackUp(repo);
        Assert.True(PacksIn(repo).Length > 1);
        // The 10 old ones and the large one.
        Assert.Equal(11, Directory.GetFiles(Path.Combine(repo.Folder, "objects"), "*", SearchOption.AllDirectories).Length);

        repo = Open(_drive, encrypted);
        AssertHolds(repo, repo.Load(old.Id), before);
        AssertHolds(repo, repo.Load(snapshot.Id), _files);
        // Older versions keep away now.
        foreach (var name in new[] { "repo.json", "repo-copy.json" })
            Assert.Contains("\"FormatVersion\":3", File.ReadAllText(Path.Combine(repo.Folder, name)));
        if (encrypted) Assert.DoesNotContain(snapshot.Files[0].Pieces.Concat(snapshot.Files[1].Pieces).First(),
            string.Concat(PacksIn(repo).Select(pack => Convert.ToHexStringLower(File.ReadAllBytes(pack)))));

        var file = Path.Combine(_temp.Path, "all.rewind");
        using (var archive = ArchiveFile.Create(file)) Assert.Equal(new ArchiveResult(2, 0), new ArchiveSaver(repo, archive).Run(_clock.Now, null, default));
        using var saved = ArchiveFile.Open(file);
        foreach (var (name, bytes) in _files)
            Assert.Equal(bytes, saved.Load(snapshot.Id).Files.Single(entry => entry.Path.EndsWith("\\" + name)).Pieces.SelectMany(saved.Get).ToArray());
    }

    [Fact]
    public void A_power_cut_at_any_step_of_a_backup_loses_nothing_that_was_finished()
    {
        var repo = Open(_drive);
        for (var i = 0; i < 20; i++) Write($"a{i}", 4000, i);
        var first = BackUp(repo);
        var before = new Dictionary<string, byte[]>(_files);
        for (var i = 0; i < 30; i++) Write($"b{i}", 5000, 50 + i);
        var cuts = new List<string>();
        repo.Objects.Packs.Step = _ => cuts.Add(PowerCut(cuts.Count));
        BackUp(repo);
        Assert.True(cuts.Count > 10);
        foreach (var cut in cuts)
        {
            var after = Open(cut);
            Assert.Equal([first.Id], after.ListIds());
            AssertHolds(after, after.Load(first.Id), before);
            AssertHolds(after, BackUp(after), _files);
            Assert.False(after.WasInterrupted);
            Assert.DoesNotContain(PacksIn(after), path => path.EndsWith(".tmp"));
        }
    }

    [Fact]
    public void A_power_cut_at_any_step_of_the_clean_up_loses_nothing()
    {
        var repo = Open(_drive, fullAt: 30_000);
        for (var i = 0; i < 30; i++) Write($"f{i}", 3000, i);
        var first = BackUp(repo, workers: 1);
        for (var i = 0; i < 30; i++) if (i % 4 != 0) Write($"f{i}", 3000, 100 + i);
        var second = BackUp(repo, workers: 1);
        var cuts = new List<string>();
        repo.Objects.Packs.Step = _ => cuts.Add(PowerCut(cuts.Count));
        Assert.True(new HistoryCleaner(repo).DropOldest(new HashSet<string>()));
        Assert.True(cuts.Count > 5);
        foreach (var cut in cuts.Append(PowerCut(999)))
        {
            var after = Open(cut);
            Assert.Equal([second.Id], after.ListIds());
            AssertHolds(after, after.Load(second.Id), _files);
            // The next clean-up takes the rest.
            var needed = after.Load(second.Id).Files.SelectMany(file => file.Pieces).ToHashSet();
            after.Objects.Sweep(needed.Contains, default);
            Assert.Equal(needed.Order(), after.Objects.List().Order());
            Assert.Equal(needed.Count, PacksIn(after).Where(path => !path.EndsWith(".tmp")).Sum(path => PackFile.Open(path)!.Pieces.Count));
            AssertHolds(after, after.Load(second.Id), _files);
        }
        Assert.DoesNotContain(first.Id, repo.ListIds());
    }

    [Fact]
    public void Damage_anywhere_never_gives_wrong_contents()
    {
        var store = Open(_drive, fullAt: 1 << 20).Objects;
        var pieces = Enumerable.Range(0, 60).Select(i => RandomNumberGenerator.GetBytes(i * 50)).ToDictionary(bytes => store.Put(bytes));
        store.Flush();
        var pack = Assert.Single(Directory.GetFiles(Path.Combine(_drive, "Rewind Backups", "packs")));
        var good = File.ReadAllBytes(pack);
        var random = new Random(3);
        for (var round = 0; round < 150; round++)
        {
            var bad = round % 2 == 0 ? good[..random.Next(good.Length)] : [.. good];
            if (round % 2 == 1) for (var hit = 0; hit < 1 + round % 5; hit++) bad[random.Next(bad.Length)] ^= (byte)random.Next(1, 256);
            File.WriteAllBytes(pack, bad);
            store = Open(_drive).Objects;
            var right = 0;
            foreach (var (hash, bytes) in pieces)
            {
                try
                {
                    Assert.Equal(bytes, store.Get(hash));
                    right++;
                }
                catch (DamagedPieceException) { }
            }
            // One hit spoils one piece at most, even when the index is gone too.
            if (round % 2 == 1) Assert.InRange(right, pieces.Count - (1 + round % 5) - 1, pieces.Count);
            // What was cut off is noticed, so it is stored again.
            foreach (var bytes in pieces.Values) store.Put(bytes);
            store.Abandon();
            store.Packs.LetGo();
        }
    }

    [Fact]
    public void A_pack_with_gaps_is_never_cleaned_up()
    {
        var store = Open(_drive, fullAt: 1 << 20).Objects;
        var kept = store.Put(RandomNumberGenerator.GetBytes(500));
        var lost = store.Put(RandomNumberGenerator.GetBytes(600));
        var last = store.Put(RandomNumberGenerator.GetBytes(700));
        store.Flush();
        var pack = Directory.GetFiles(Path.Combine(_drive, "Rewind Backups", "packs")).Single();
        var bytes = File.ReadAllBytes(pack);
        bytes[^1] ^= 1; // No index.
        File.WriteAllBytes(pack, bytes);
        Assert.True(PackFile.Open(pack)!.IsWhole);
        Assert.Equal(3, PackFile.Open(pack)!.Pieces.Count);
        bytes[8 + PackFile.RecordHead + 501] ^= 1; // And the second piece can't be found.
        File.WriteAllBytes(pack, bytes);
        store = Open(_drive).Objects;
        Assert.True(store.Exists(kept) && store.Exists(last) && !store.Exists(lost));
        store.Sweep(_ => false, default);
        Assert.True(File.Exists(pack));
    }

    [Fact]
    public void A_full_drive_loses_no_piece_that_was_accepted()
    {
        var store = Open(_drive, fullAt: 600_000).Objects;
        var failures = 0;
        var random = new Random(9);
        store.Packs.Step = step => { if (step != "delete" && random.Next(3) == 0) { failures++; throw Full(); } };
        var pieces = new Dictionary<string, byte[]>();
        void Stubbornly(Action action)
        {
            while (true) try { action(); return; } catch (IOException) { }
        }
        for (var i = 0; i < 200; i++)
        {
            var bytes = RandomNumberGenerator.GetBytes(random.Next(1, 100_000));
            Stubbornly(() => pieces[store.Put(bytes)] = bytes);
        }
        Stubbornly(store.Flush);
        Assert.True(failures > 5);
        store = Open(_drive).Objects;
        foreach (var (hash, bytes) in pieces) Assert.Equal(bytes, store.Get(hash));
    }

    [Fact]
    public void A_backup_on_a_full_drive_drops_the_oldest_and_is_complete()
    {
        var repo = Open(_drive, fullAt: 100_000);
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 10; i++) Write($"r{i}", 20_000, round * 100 + i);
            BackUp(repo);
        }
        for (var i = 0; i < 10; i++) Write($"r{i}", 20_000, 900 + i);
        repo.Objects.Packs.Step = step => { if (step is "write" or "index" or "flush" && repo.ListIds().Count > 2) throw Full(); };
        var snapshot = BackUp(repo);
        Assert.Equal(3, repo.ListIds().Count);
        AssertHolds(Open(_drive), snapshot, _files);
    }

    [Fact]
    public void Clean_up_needs_no_more_room_than_there_is_and_says_what_it_can_free()
    {
        var repo = Open(_drive, fullAt: 4 << 20);
        var pieces = Enumerable.Range(0, 60).Select(_ => repo.Objects.Put(RandomNumberGenerator.GetBytes(50_000))).ToList();
        repo.Objects.Flush();
        var pack = Assert.Single(PacksIn(repo));
        var size = new FileInfo(pack).Length;
        long free = 100_000;
        repo.Objects.Packs.Free = () => free;
        // Little waste isn't worth the trouble.
        Assert.Equal(0, repo.Objects.Reclaimable(pieces.Skip(20).ToHashSet().Contains));
        var needed = pieces.Take(25).ToHashSet();
        Assert.Equal(0, repo.Objects.Reclaimable(needed.Contains));
        repo.Objects.Sweep(needed.Contains, default);
        Assert.Equal([pack], PacksIn(repo));

        free = 10 << 20;
        var expected = repo.Objects.Reclaimable(needed.Contains);
        repo.Objects.Sweep(needed.Contains, default);
        Assert.InRange(size - new FileInfo(Assert.Single(PacksIn(repo))).Length, expected - 5000, expected);
        foreach (var piece in needed) repo.Objects.Get(piece);
        // Room isn't needed when nothing in a pack is.
        free = 0;
        Assert.True(repo.Objects.Reclaimable(_ => false) > 1_000_000);
        repo.Objects.Sweep(_ => false, default);
        Assert.Empty(PacksIn(repo));
    }

    [Fact]
    public void A_window_that_is_already_open_finds_pieces_again_after_a_clean_up()
    {
        var repo = Open(_drive);
        var hashes = Enumerable.Range(0, 8).Select(i => repo.Objects.Put(RandomNumberGenerator.GetBytes(100 + i))).ToList();
        repo.Objects.Flush();
        var window = Open(_drive);
        window.Get(hashes[0]);
        repo.Objects.Sweep(hashes.Take(2).Contains, default);
        window.Get(hashes[1]);
    }
}
