using Rewind.Core.Backup;
using Rewind.Core.History;

namespace Rewind.Core.Storage;

/// <param name="Added">How many backups were added. 0 when the file was already up to date.</param>
/// <param name="Problems">Backups or pieces that couldn't be read from the drive.</param>
public sealed record ArchiveResult(int Added, int Problems);

public sealed class NoRoomForFileException(long needed) : Exception($"There isn't enough space for this file. It needs about {Math.Max(1, needed / 100_000_000) / 10.0:0.#} GB. Free some space, or save to another drive.");

/// <summary>Brings a .rewind file up to date with a backup folder. Only what the file doesn't hold yet is written.</summary>
public sealed class ArchiveSaver(Repository from, ArchiveFile to)
{
    private const long SmallPiece = 1 << 20;
    private const int Workers = 4;

    /// <summary>How much is written between commits, so an unplugged drive doesn't cost a whole first save.</summary>
    public long CommitEvery { get; init; } = 4L << 30;

    /// <summary>Free and total bytes of the drive the file is on.</summary>
    internal Func<(long Free, long Total)> Space { get; init; } = () => DriveSpace.Of(Path.GetDirectoryName(Path.GetFullPath(to.Path))!);

    public ArchiveResult Run(DateTime nowUtc, IProgress<BackupProgress>? progress, CancellationToken cancel)
    {
        try { return Save(nowUtc, progress, cancel); }
        catch
        {
            // Otherwise what a full drive cut short would go on filling it.
            try { to.GoBack(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotAnArchiveException) { }
            throw;
        }
    }

    private ArchiveResult Save(DateTime nowUtc, IProgress<BackupProgress>? progress, CancellationToken cancel)
    {
        // Keeps the folder from being thinned while it is read.
        using var _ = from.Lock();
        // Old history goes first, so its space can be used. Only what the file's own dates allow, in case the rest fails.
        Thin(nowUtc, onlyIfOld: true);
        var before = to.ListIds();
        var keep = from.ListIds().Union(before).GroupBy(Repository.PcOf)
            .SelectMany(pc => RetentionPolicy.ToKeep(pc.Select(id => (id, Repository.TimeOf(id))), nowUtc)).ToHashSet();
        var problems = 0;

        // Newest first, so a stopped save already holds the backup that matters most.
        var wanted = new List<(string Id, List<string> Pieces)>();
        var coming = new HashSet<string>();
        long total = 0;
        foreach (var id in from.ListIds().Where(id => keep.Contains(id) && !before.Contains(id)))
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress(0, 0, "Working out what is new..."));
            Snapshot snapshot;
            try { snapshot = from.Load(id); }
            catch (Exception e) when (IsUnreadable(e)) { problems++; continue; }
            var pieces = new List<string>();
            foreach (var piece in PiecesOf(snapshot))
            {
                if (to.Exists(piece) || !coming.Add(piece)) continue;
                if (!from.Objects.Exists(piece)) { problems++; continue; }
                pieces.Add(piece);
                total += SizeOf(piece);
            }
            wanted.Add((id, pieces));
        }
        // Holes left by an earlier save, when the drive didn't answer for a moment.
        foreach (var id in to.Incomplete.ToList())
        {
            Snapshot snapshot;
            try { snapshot = to.Load(id); }
            catch (DamagedSnapshotException) { continue; }
            var pieces = PiecesOf(snapshot).Where(piece => !to.Exists(piece) && from.Objects.Exists(piece) && coming.Add(piece)).ToList();
            total += pieces.Sum(SizeOf);
            wanted.Add((id, pieces));
        }

        CheckSpace(total);

        long done = 0, sinceCommit = 0;
        void Copy(string piece, string id)
        {
            byte[] contents;
            try { contents = ReadPatiently(piece, cancel); }
            // One bad spot on a failing drive must not stop the rest from being rescued.
            catch (Exception e) when (IsUnreadable(e))
            {
                Interlocked.Increment(ref problems);
                return;
            }
            to.Put(piece, contents);
            var size = SizeOf(piece);
            Interlocked.Add(ref sinceCommit, size);
            progress?.Report(new BackupProgress(Interlocked.Add(ref done, size), total, $"Backup from {Repository.TimeOf(id).ToLocalTime():g}"));
        }

        var added = 0;
        try
        {
            foreach (var (id, pieces) in wanted) AddOne(id, pieces);
        }
        catch (OperationCanceledException)
        {
            // What was copied so far needn't be copied again next time.
            to.Commit();
            to.Trim();
            throw;
        }
        void AddOne(string id, List<string> pieces)
        {
            var bySize = pieces.ToLookup(piece => SizeOf(piece) <= SmallPiece);
            // In batches, because nothing may be written while a commit is made.
            foreach (var batch in bySize[true].Chunk(5000))
            {
                try { Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = cancel }, piece => Copy(piece, id)); }
                catch (AggregateException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerExceptions[0]); }
                CommitIfDue();
            }
            foreach (var piece in bySize[false])
            {
                cancel.ThrowIfCancellationRequested();
                Copy(piece, id);
                CommitIfDue();
            }
            Snapshot snapshot;
            var isNew = !before.Contains(id);
            try { snapshot = isNew ? from.Load(id) : to.Load(id); }
            catch (Exception e) when (IsUnreadable(e))
            {
                Interlocked.Increment(ref problems);
                return;
            }
            if (isNew) to.Save(snapshot);
            to.MarkIncomplete(id, PiecesOf(snapshot).Any(piece => !to.Exists(piece)));
            to.Commit();
            sinceCommit = 0;
            if (isNew) added++;
        }
        void CommitIfDue()
        {
            if (sinceCommit < CommitEvery) return;
            to.Commit();
            sinceCommit = 0;
        }

        Thin(nowUtc, onlyIfOld: false);
        to.Trim();
        return new ArchiveResult(added, problems);
    }

    private bool IsUnreadable(Exception e) => e is DamagedPieceException or DamagedSnapshotException
        || (e is IOException or UnauthorizedAccessException && from.IsReachable);

    /// <summary>A USB drive that hiccups, or a virus scanner looking at the same file, usually lets go within a moment.</summary>
    private byte[] ReadPatiently(string piece, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return from.Objects.Get(piece); }
            catch (Exception e) when (attempt < 3 && e is IOException or UnauthorizedAccessException) { }
            cancel.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(200 * attempt));
            cancel.ThrowIfCancellationRequested();
        }
    }

    private long SizeOf(string piece)
    {
        try { return from.Objects.SizeOf(piece); }
        catch (Exception e) when (IsUnreadable(e)) { return 0; }
    }

    private void CheckSpace(long needed)
    {
        if (needed == 0) return;
        var (free, total) = Space();
        // On the backup drive itself, filling the last bit would make the next backup throw away old history.
        if (string.Equals(Path.GetPathRoot(Path.GetFullPath(to.Path)), Path.GetPathRoot(Path.GetFullPath(from.Folder)), StringComparison.OrdinalIgnoreCase))
            free -= (long)(total * HistoryCleaner.LowSpace);
        if (needed > Math.Max(0, free) + to.FreeInside) throw new NoRoomForFileException(needed);
    }

    private void Thin(DateTime nowUtc, bool onlyIfOld)
    {
        IEnumerable<string> ToKeep(IEnumerable<string> ids) => ids.GroupBy(Repository.PcOf)
            .SelectMany(pc => RetentionPolicy.ToKeep(pc.Select(id => (id, Repository.TimeOf(id))), nowUtc));
        // A backup with holes never takes the place of a whole one.
        var keep = ToKeep(to.ListIds()).Concat(ToKeep(to.ListIds().Where(id => !to.Incomplete.Contains(id)))).ToHashSet();
        if (onlyIfOld && to.ListIds().All(keep.Contains)) return;
        var used = new HashSet<string>();
        try
        {
            foreach (var id in to.ListIds().Where(keep.Contains)) used.UnionWith(PiecesOf(to.Load(id)));
        }
        // As long as one record can't be read, nothing is thrown away.
        catch (DamagedSnapshotException) { return; }
        to.Keep(keep, used);
        to.Commit();
    }

    private static IEnumerable<string> PiecesOf(Snapshot snapshot) =>
        snapshot.RegistryPieces.Concat(snapshot.Files.SelectMany(file => file.Pieces)).Distinct().Where(ObjectStore.IsHash);
}
