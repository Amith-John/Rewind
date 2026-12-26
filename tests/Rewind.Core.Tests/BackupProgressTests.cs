using System.Diagnostics;
using Rewind.Core.Backup;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class BackupProgressTests
{
    private sealed class Heard : IProgress<BackupProgress>
    {
        public List<BackupProgress> All { get; } = [];
        public void Report(BackupProgress value) => All.Add(value);
    }

    [Fact]
    public void Every_phase_is_reported_and_a_large_file_moves_the_bar()
    {
        using var pc = new BackupFixture { Workers = 4 };
        pc.File("small.txt");
        // Two and a bit pieces.
        using (var large = new FileStream(Path.Combine(pc.Profile, "large.bin"), FileMode.Create)) large.SetLength(ObjectStore.MaxPieceBytes * 2L + 5);
        var heard = new Heard();
        pc.Backup(progress: heard);

        Assert.Equal([BackupPhase.Preparing, BackupPhase.Scanning, BackupPhase.Copying, BackupPhase.Finishing], heard.All.Select(p => p.Phase).Distinct());
        var copying = heard.All.Where(p => p.Phase == BackupPhase.Copying).ToList();
        Assert.True(copying.Select(p => p.BytesDone).Distinct().Count() >= 4);
        Assert.Equal(copying.Select(p => p.BytesDone).Order(), copying.Select(p => p.BytesDone));
        Assert.Equal((2, 2, copying[^1].BytesTotal), (copying[^1].FilesDone, copying[^1].FilesTotal, copying[^1].BytesDone));
    }

    [Fact]
    public void Large_files_copied_together_keep_their_contents()
    {
        using var pc = new BackupFixture { Workers = 4 };
        for (var i = 0; i < 6; i++) pc.File($"{i}.txt", new string((char)('a' + i), (2 << 20) + i));
        var snapshot = pc.Backup();
        for (var i = 0; i < 6; i++)
            Assert.Equal(new string((char)('a' + i), (2 << 20) + i), pc.TextOf(snapshot.Files.Single(file => file.Path.EndsWith($"{i}.txt"))));
    }

    [Fact]
    public void Cancelling_does_not_wait_for_a_step_that_takes_long()
    {
        using var pc = new BackupFixture();
        pc.File("a.txt");
        using var cancel = new CancellationTokenSource();
        using var disposed = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        pc.Shadow = _ =>
        {
            cancel.Cancel();
            go.Wait(10_000);
            return new Noted(disposed);
        };
        var watch = Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => pc.Backup(cancel.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        go.Set();
        // The shadow copy that came too late is still cleared away.
        Assert.True(disposed.Wait(5000));
    }

    [Fact]
    public void A_snapshot_that_windows_never_finishes_does_not_hold_up_the_backup()
    {
        using var pc = new BackupFixture();
        pc.File("a.txt", "one");
        using var go = new ManualResetEventSlim();
        using var disposed = new ManualResetEventSlim();
        var watch = Stopwatch.StartNew();
        var heard = new Heard();
        var engine = new BackupEngine(pc.Repo, new Rewind.Core.Scan.FileScanner(Rewind.Core.Scan.ExclusionRules.Default(), pc.Tokens, [pc.Repo.Folder]), pc.Tokens,
            _ => { go.Wait(20_000); return new Noted(disposed); }, pc.Clock) { SnapshotLimit = TimeSpan.FromMilliseconds(200) };
        var snapshot = engine.Run(new BackupRequest([pc.Profile], [], null), heard, default);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal("one", pc.TextOf(snapshot.Files.Single(file => file.Path.EndsWith("a.txt"))));
        Assert.Contains("Making a snapshot of your files", heard.All.Select(p => p.Step));
        go.Set();
        Assert.True(disposed.Wait(5000));
    }

    private sealed class Noted(ManualResetEventSlim disposed) : IShadowCopy
    {
        public string Map(string path) => path;
        public void Dispose() => disposed.Set();
    }

    [Fact]
    public void Another_program_can_follow_and_stop_a_backup()
    {
        var name = "Rewind.Tests." + Guid.NewGuid().ToString("N");
        using var stopped = new ManualResetEventSlim();
        Assert.Null(new BackupNews(name).Read());
        using (var teller = new BackupNews(name).Tell(stopped.Set)!)
        {
            Assert.Null(new BackupNews(name).Tell(() => { }));
            var sent = new BackupProgress(5, 10, "C:\\é.txt") { FilesDone = 1, FilesTotal = 2, StartedUtc = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc) };
            teller.Report(sent);
            Assert.Equal(sent, new BackupNews(name).Read());
            new BackupNews(name).AskToStop();
            Assert.True(stopped.Wait(5000));
        }
        Assert.Null(new BackupNews(name).Read());
    }
}
