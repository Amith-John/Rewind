using Rewind.Core.Backup;
using Rewind.Core.Paths;
using Rewind.Core.Scan;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class TestClock : TimeProvider
{
    public DateTime Now { get; set; } = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
    public override DateTimeOffset GetUtcNow() => new(Now);
}

/// <summary>A pretend PC and backup drive in temporary folders.</summary>
public sealed class BackupFixture : IDisposable
{
    public TempFolder Temp { get; } = new();
    public string Profile { get; }
    public string Drive { get; }
    public PathTokens Tokens { get; }
    public Repository Repo { get; }
    public TestClock Clock { get; } = new();
    public Func<IReadOnlyList<string>, IShadowCopy> Shadow { get; set; } = _ => new LiveFiles();

    /// <summary>One at a time by default, so tests can act at an exact moment.</summary>
    public int Workers { get; set; } = 1;

    public BackupFixture()
    {
        Profile = Temp.Folder("me");
        Drive = Temp.Folder("drive");
        Tokens = new PathTokens(Profile, Temp.Folder("ProgramData"));
        Repo = Repository.Create(Drive);
    }

    public string File(string relative, string content = "hello", DateTime? modifiedUtc = null) =>
        Temp.File(Path.Combine("me", relative), content, modifiedUtc);

    public Snapshot Backup(CancellationToken cancel = default, IProgress<BackupProgress>? progress = null)
    {
        Clock.Now = Clock.Now.AddMinutes(1);
        var scanner = new FileScanner(ExclusionRules.Default(), Tokens, [Repo.Folder]);
        return new BackupEngine(Repo, scanner, Tokens, roots => Shadow(roots), Clock) { Workers = Workers }
            .Run(new BackupRequest([Profile], [], null), progress, cancel);
    }

    public string TextOf(FileEntry entry) => string.Concat(entry.Pieces.Select(piece => System.Text.Encoding.UTF8.GetString(Repo.Objects.Get(piece))));

    public void Dispose() => Temp.Dispose();
}

/// <summary>A store that runs an action before each write.</summary>
public sealed class HookedStore(string root, Action<int> beforePut) : ObjectStore(root)
{
    private int _count;
    public override string Put(ReadOnlySpan<byte> piece)
    {
        beforePut(Interlocked.Increment(ref _count));
        return base.Put(piece);
    }
}

internal static class AsTheBackgroundAppDoes
{
    private sealed class Ignore : IProgress<BackupProgress> { public void Report(BackupProgress value) { } }

    /// <summary>Backs up if it is time. Returns true when a backup was made.</summary>
    public static bool RunScheduled(this Rewind.Core.Service.RewindService service, CancellationToken cancel)
    {
        if (!service.IsBackupDue()) return false;
        service.BackUpNow(new Ignore(), cancel);
        return true;
    }
}
