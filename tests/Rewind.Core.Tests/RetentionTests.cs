using System.Globalization;
using Rewind.Core.Backup;
using Rewind.Core.History;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class RetentionTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
    private readonly BackupFixture _pc = new();

    public void Dispose() => _pc.Dispose();

    private static (string, DateTime) At(DateTime time) => (Repository.IdFor(time), time);

    [Fact]
    public void Keeps_every_backup_for_30_days_then_the_newest_each_week()
    {
        var all = Enumerable.Range(0, 90).Select(day => At(Now.AddDays(-day))).ToList();
        var keep = RetentionPolicy.ToKeep(all, Now);
        Assert.All(all.Take(31), snapshot => Assert.Contains(snapshot.Item1, keep));

        var older = all.Skip(31).GroupBy(s => (ISOWeek.GetYear(s.Item2), ISOWeek.GetWeekOfYear(s.Item2))).ToList();
        Assert.Equal(31 + older.Count, keep.Count);
        Assert.All(older, week => Assert.Contains(week.MaxBy(s => s.Item2).Item1, keep));
    }

    [Fact]
    public void Hourly_backups_are_thinned_to_one_a_day_after_a_day()
    {
        var all = Enumerable.Range(0, 24 * 10).Select(hour => At(Now.AddHours(-hour))).ToList();
        var keep = RetentionPolicy.ToKeep(all, Now);
        Assert.All(all.Take(25), snapshot => Assert.Contains(snapshot.Item1, keep));
        Assert.All(all.Skip(25).GroupBy(snapshot => snapshot.Item2.Date), day => Assert.Contains(day.MaxBy(snapshot => snapshot.Item2).Item1, keep));
        Assert.InRange(keep.Count, 34, 36);
    }

    [Fact]
    public void Newest_snapshot_is_always_kept() =>
        Assert.Single(RetentionPolicy.ToKeep([At(Now.AddYears(-1))], Now));

    [Fact]
    public void Backups_dated_in_the_future_are_kept() =>
        Assert.Equal(2, RetentionPolicy.ToKeep([At(Now.AddDays(400)), At(Now)], Now).Count);

    /// <summary>Two old backups in the same week plus one recent; the older of the pair should go.</summary>
    private (Snapshot Old, Snapshot Kept, Snapshot Recent) ThreeBackups(Action? beforeLast = null)
    {
        _pc.File("shared.txt", "shared");
        _pc.Clock.Now = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc);
        _pc.File("a.txt", "only in old");
        var old = _pc.Backup();
        _pc.Clock.Now = _pc.Clock.Now.AddDays(1);
        _pc.File("a.txt", "in kept backup");
        var kept = _pc.Backup();
        beforeLast?.Invoke();
        _pc.Clock.Now = Now;
        _pc.File("a.txt", "newest text here");
        return (old, kept, _pc.Backup());
    }

    [Fact]
    public void Clean_removes_only_pieces_no_snapshot_uses()
    {
        var (old, kept, recent) = ThreeBackups();
        // The backup itself cleans up afterwards, so the old one is already gone.
        Assert.Equal([recent.Id, kept.Id], _pc.Repo.ListIds());
        var oldOnly = old.Files.SelectMany(f => f.Pieces).Except(kept.Files.SelectMany(f => f.Pieces)).ToList();
        Assert.False(_pc.Repo.Objects.Exists(Assert.Single(oldOnly)));
        foreach (var piece in kept.Files.Concat(recent.Files).SelectMany(f => f.Pieces)) _pc.Repo.Objects.Get(piece);
    }

    [Fact]
    public void Clean_deletes_nothing_when_any_snapshot_is_unreadable()
    {
        var damaged = Path.Combine(_pc.Repo.Folder, "snapshots", "2026-08-01T000000Z.json.gz");
        var (old, _, _) = ThreeBackups(() => File.WriteAllText(damaged, "garbage"));
        Assert.Contains(old.Id, _pc.Repo.ListIds());
        foreach (var piece in old.Files.SelectMany(f => f.Pieces)) _pc.Repo.Objects.Get(piece);
    }

    [Fact]
    public void Files_Rewind_did_not_create_survive()
    {
        var mine = _pc.Temp.File(@"drive\Rewind Backups\objects\ab\holiday.jpg");
        var alsoMine = _pc.Temp.File(@"drive\photos\a.jpg");
        ThreeBackups();
        Assert.True(File.Exists(mine) && File.Exists(alsoMine));
    }

    private static IOException DiskFull() => new("There is not enough space on the disk.", unchecked((int)0x80070070));

    private void FullUntilBackupsNumber(int count) =>
        _pc.Repo.Objects = new HookedStore(Path.Combine(_pc.Repo.Folder, "objects"),
            _ => { if (_pc.Repo.ListIds().Count > count) throw DiskFull(); });

    private void BigBackup(char fill)
    {
        // Random text, so it doesn't compress away and pruning frees real space.
        var random = new Random(fill);
        _pc.File("big.txt", string.Concat(Enumerable.Range(0, 50_000).Select(_ => (char)random.Next(33, 126))));
        _pc.Backup();
    }

    [Fact]
    public void Full_drive_drops_the_oldest_and_carries_on()
    {
        BigBackup('1'); BigBackup('2'); BigBackup('3');
        var oldest = _pc.Repo.ListIds()[^1];
        FullUntilBackupsNumber(2);
        _pc.File("small.txt", "new file");
        var latest = _pc.Backup();
        Assert.DoesNotContain(oldest, _pc.Repo.ListIds());
        Assert.Equal(3, _pc.Repo.ListIds().Count);
        foreach (var piece in latest.Files.SelectMany(f => f.Pieces)) _pc.Repo.Objects.Get(piece);
    }

    [Fact]
    public void Full_drive_with_one_snapshot_stops_and_keeps_it()
    {
        BigBackup('1');
        FullUntilBackupsNumber(0);
        _pc.File("small.txt", "new file");
        var error = Assert.Throws<DestinationFullException>(() => _pc.Backup());
        Assert.Equal("The backup drive is full.", error.Message);
        Assert.Single(_pc.Repo.ListIds());
    }

    [Fact]
    public void Backup_that_could_never_fit_does_not_erase_history()
    {
        BigBackup('1'); BigBackup('2'); BigBackup('3');
        FullUntilBackupsNumber(0);
        _pc.Repo.Space = () => (0, 1_000_000);
        _pc.File("huge.bin", new string('x', 5_000_000));
        Assert.Throws<DestinationFullException>(() => _pc.Backup());
        Assert.Equal(3, _pc.Repo.ListIds().Count);
    }

    [Fact]
    public void Low_space_after_a_backup_drops_the_oldest()
    {
        BigBackup('1'); BigBackup('2');
        _pc.Repo.Space = () => (_pc.Repo.ListIds().Count > 2 ? 4_000 : 6_000, 100_000);
        BigBackup('3');
        Assert.Equal(2, _pc.Repo.ListIds().Count);
    }

    [Fact]
    public void Low_space_that_pruning_cannot_fix_leaves_history_alone()
    {
        BigBackup('1'); BigBackup('2');
        _pc.Repo.Space = () => (0, 1_000_000_000_000);
        BigBackup('3');
        Assert.Equal(3, _pc.Repo.ListIds().Count);
    }

    [Fact]
    public void Free_space_can_be_read() => Assert.InRange(_pc.Repo.Space().Free, 1, _pc.Repo.Space().Total);
}
