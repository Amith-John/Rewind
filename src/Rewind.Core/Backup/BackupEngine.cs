using System.Buffers;
using Rewind.Core.History;
using Rewind.Core.Paths;
using Rewind.Core.Scan;
using Rewind.Core.Storage;

namespace Rewind.Core.Backup;

public record BackupRequest(IReadOnlyList<string> Roots, IReadOnlyList<InstalledApp> Apps, byte[]? RegistryDump,
    IReadOnlyList<SkippedItem>? Notes = null);

public enum BackupPhase { Preparing, Scanning, Copying, Finishing }

/// <param name="CurrentItem">The file being copied, if any.</param>
public record BackupProgress(long BytesDone, long BytesTotal, string CurrentItem)
{
    public BackupPhase Phase { get; init; } = BackupPhase.Copying;
    /// <summary>While looking for files, how many were found. While copying, how many are done.</summary>
    public int FilesDone { get; init; }
    /// <summary>Zero until it is known.</summary>
    public int FilesTotal { get; init; }
    public DateTime? StartedUtc { get; init; }
    /// <summary>While getting ready: what is being done, in words for the person.</summary>
    public string? Step { get; init; }
}

public sealed class DestinationLostException(string message, Exception inner) : Exception(message, inner);

public sealed class SourceLostException()
    : Exception("The backup stopped because Windows could no longer read your files. Your earlier backups are safe. Try again.");

public sealed class DestinationFullException(Exception inner) : Exception("The backup drive is full.", inner);

/// <summary>Makes one backup. The snapshot record is written last, so a stopped backup never looks finished.</summary>
public sealed class BackupEngine(Repository repo, FileScanner scanner, PathTokens tokens,
    Func<IReadOnlyList<string>, IShadowCopy> openShadow, TimeProvider clock)
{
    private readonly List<SkippedItem> _skipped = [];
    private readonly HashSet<string> _inProgress = [];
    private readonly HistoryCleaner _cleaner = new(repo);
    private const long SmallFile = 1 << 20;
    private readonly Lock _gate = new();
    // Writers share it. Making room takes it alone, so it can't delete a piece that was just written but not yet noted.
    private readonly ReaderWriterLockSlim _room = new();
    private int _timesRoomWasMade;
    private long _bytesLeft;
    private DateTime _started;

    /// <summary>Kept in the backup's name, so several PCs can share a drive.</summary>
    public string PcName { get; init; } = Environment.MachineName;
    /// <summary>Windows usually needs a few seconds. After this the files are read as they are, which only fails for those in use.</summary>
    public TimeSpan SnapshotLimit { get; init; } = TimeSpan.FromMinutes(3);
    /// <summary>When getting ready began, if that was earlier.</summary>
    public DateTime? StartedUtc { get; init; }

    public Snapshot Run(BackupRequest request, IProgress<BackupProgress>? progress, CancellationToken cancel)
    {
        _skipped.Clear();
        _inProgress.Clear();
        using var _ = OnDrive(repo.Lock);
        try { return RunLocked(request, progress, cancel); }
        finally { repo.Objects.Abandon(); } // Nothing is left of it after a finished backup.
    }

    private Snapshot RunLocked(BackupRequest request, IProgress<BackupProgress>? progress, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        // The start counts, so a long backup doesn't push the next one back.
        _started = StartedUtc ?? clock.GetUtcNow().UtcDateTime;
        _cleaner.Protect = OnDrive(NewestGood);
        if (request.Notes is not null) _skipped.AddRange(request.Notes);
        void Prepare(string step, int count = 0) => progress?.Report(new BackupProgress(0, 0, "") { Phase = BackupPhase.Preparing, Step = step, FilesDone = count });
        Prepare("Reading your last backup");
        var previous = LoadPrevious(cancel);
        if (OnDrive(() => repo.WasInterrupted)) OnDrive(() => DoubtLeftovers(cancel));
        OnDrive(repo.BeginWriting);
        const string listing = "Reading the list of saved pieces";
        Prepare(listing);
        var stored = OnDrive(() =>
        {
            var found = new HashSet<string>();
            foreach (var piece in Until(repo.Objects.List(), cancel))
                if (found.Add(piece) && found.Count % 5000 == 0) Prepare(listing, found.Count);
            return found;
        });

        Prepare("Making a snapshot of your files");
        using var shadow = Patience.Run(() => openShadow(request.Roots), cancel, late => late.Dispose(), SnapshotLimit, () => new LiveFiles());
        var present = request.Roots.Where(root => Directory.Exists(shadow.Map(root))).ToList();
        var items = new List<ScannedItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in request.Roots)
        {
            foreach (var item in scanner.Scan(root, _skipped.Add, shadow.Map))
            {
                cancel.ThrowIfCancellationRequested();
                if (!seen.Add(item.FullPath)) _skipped.Add(new SkippedItem(item.FullPath, "Another file has the same name apart from capital letters"));
                else items.Add(item);
                if (items.Count % 250 == 1) progress?.Report(new BackupProgress(0, 0, "") { Phase = BackupPhase.Scanning, FilesDone = items.Count });
                if (item is { Kind: EntryKind.Link, LinkTarget: { } target } && Path.IsPathFullyQualified(target) && Directory.Exists(target)
                    && !request.Roots.Any(covered => PathTokens.IsSameOrInside(target, covered)))
                    _skipped.Add(new SkippedItem(item.FullPath, $"This is a link to {target}, which isn't being backed up"));
            }
        }
        // A drive or shadow copy that vanishes partway must not turn into a backup with most files missing.
        void CheckSource()
        {
            if (!present.All(root => Directory.Exists(shadow.Map(root)))) throw new SourceLostException();
        }
        CheckSource();

        var files = new List<FileEntry>(items.Count);
        var toCopy = new List<ScannedItem>();
        foreach (var item in items)
        {
            var portable = tokens.ToPortable(item.FullPath);
            if (item.Kind != EntryKind.File) files.Add(ToEntry(item, portable, []));
            else if (previous.TryGetValue(portable, out var old) && old.Size == item.Size && old.ModifiedUtc == item.ModifiedUtc
                     && old.Pieces.All(piece => stored.Contains(piece) && !repo.Objects.Suspects.Contains(piece))) files.Add(ToEntry(item, portable, old.Pieces));
            else toCopy.Add(item);
        }

        var total = toCopy.Sum(item => item.Size);
        long done = 0;
        var filesDone = 0;
        void Say(string item) => progress?.Report(new BackupProgress(Math.Min(done, total), total, item) { FilesDone = filesDone, FilesTotal = toCopy.Count });
        void CopyOne(ScannedItem item, CancellationToken stop)
        {
            long counted = 0;
            lock (_gate)
            {
                Say(item.FullPath);
                _bytesLeft = total - done;
            }
            var entry = Copy(item, shadow.Map(item.FullPath), stop, bytes =>
            {
                lock (_gate)
                {
                    counted += bytes;
                    done += bytes;
                    if (item.Size > SmallFile) Say(item.FullPath);
                }
            });
            if (entry is null) CheckSource();
            lock (_gate)
            {
                if (entry is not null) files.Add(entry);
                // The file may have been read twice, or not to its end.
                done += item.Size - counted;
                filesDone++;
            }
        }

        // Small files spend most of their time waiting for the drive, so several go at once. Of the large ones, one is read and compressed
        // while the other is written. More would only fill the memory: each holds up to 128 MB.
        InParallel(toCopy.Where(item => item.Size <= SmallFile), CopyOne, Workers, cancel);
        InParallel(toCopy.Where(item => item.Size > SmallFile), CopyOne, Math.Min(Workers, 2), cancel);
        Say("");
        progress?.Report(new BackupProgress(total, total, "") { Phase = BackupPhase.Finishing, FilesDone = filesDone, FilesTotal = toCopy.Count });
        CheckSource();

        _bytesLeft = request.RegistryDump?.Length ?? 0;
        var registry = StoreBytes(request.RegistryDump ?? [], cancel);
        cancel.ThrowIfCancellationRequested();
        var id = NewId();
        var snapshot = new Snapshot(id, Repository.TimeOf(id), PcName, Path.GetFileName(tokens.UserProfile),
            tokens.UserProfile, files, request.Apps, registry, [.. _skipped],
            new BackupStats(done, Math.Max(0, (clock.GetUtcNow().UtcDateTime - _started).TotalSeconds)));
        WithRoom(() =>
        {
            Patience.Run(() => { repo.Objects.Flush(); return true; }, cancel);
            repo.Save(snapshot);
            return true;
        });
        // The backup is finished now. Cancelling only puts off the rest of the tidying until next time.
        _cleaner.Protect = id;
        _cleaner.Cancel = cancel;
        OnDrive(() =>
        {
            _cleaner.Clean(clock.GetUtcNow().UtcDateTime);
            _cleaner.KeepSomeSpaceFree();
            repo.EndWriting();
        });
        return snapshot;
    }

    /// <summary>How many small files are copied at the same time.</summary>
    public int Workers { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    private void InParallel(IEnumerable<ScannedItem> items, Action<ScannedItem, CancellationToken> copy, int workers, CancellationToken cancel)
    {
        if (workers <= 1)
        {
            foreach (var item in items) copy(item, cancel);
            return;
        }
        // One failure stops the others at once.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Exception? first = null;
        try
        {
            Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = stop.Token }, item =>
            {
                try { copy(item, stop.Token); }
                catch (Exception e)
                {
                    if (e is not OperationCanceledException) Interlocked.CompareExchange(ref first, e, null);
                    stop.Cancel();
                }
            });
        }
        catch (OperationCanceledException) { }
        cancel.ThrowIfCancellationRequested();
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
    }

    private void Skip(SkippedItem item)
    {
        lock (_gate) _skipped.Add(item);
    }

    private static IEnumerable<T> Until<T>(IEnumerable<T> items, CancellationToken cancel)
    {
        foreach (var item in items)
        {
            cancel.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    private Dictionary<string, FileEntry> LoadPrevious(CancellationToken cancel)
    {
        // This PC's own newest backup is the best match; after a fresh Windows install, any other will do.
        foreach (var id in OnDrive(repo.ListIds).OrderByDescending(IsFromHere))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var files = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in repo.Load(id).Files.Where(file => file.Kind == EntryKind.File)) files[file.Path] = file;
                return files;
            }
            catch (DamagedSnapshotException e)
            {
                OnDrive(() => repo.SetAside(id));
                _skipped.Add(new SkippedItem("An earlier backup", e.Message));
            }
            catch (IOException) when (File.Exists(Path.Combine(repo.Folder, "repo.json")))
            {
                _skipped.Add(new SkippedItem("An earlier backup", $"The backup from {id} couldn't be read. The drive may be failing."));
            }
        }
        return [];
    }

    /// <summary>After a backup was cut short, pieces that no finished backup uses may be empty or cut off.</summary>
    private void DoubtLeftovers(CancellationToken cancel)
    {
        repo.Objects.RemoveTemporary();
        var finished = new HashSet<string>();
        foreach (var id in repo.ListIds())
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var snapshot = repo.Load(id);
                finished.UnionWith(snapshot.RegistryPieces);
                foreach (var file in snapshot.Files) finished.UnionWith(file.Pieces);
            }
            catch (Exception e) when (e is DamagedSnapshotException or IOException) { }
        }
        repo.Objects.Suspects.UnionWith(Until(repo.Objects.List(), cancel).Where(piece => !finished.Contains(piece)));
    }

    /// <summary>This PC's newest backup, leaving out any made while the clock was ahead.</summary>
    private string? NewestGood()
    {
        var latest = clock.GetUtcNow().UtcDateTime.AddMinutes(5);
        return repo.ListIds().FirstOrDefault(id => IsFromHere(id) && Repository.TimeOf(id) <= latest);
    }

    private bool IsFromHere(string id) => Repository.PcOf(id) == Repository.PcOf(Repository.IdFor(default, PcName));

    private FileEntry? Copy(ScannedItem item, string source, CancellationToken cancel, Action<long> stored)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (TryCopy(item, source, cancel, stored) is { } entry) return entry;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Skip(new SkippedItem(item.FullPath, ReasonFor(e)));
                return null;
            }
        }
        Skip(new SkippedItem(item.FullPath, "Kept changing while it was being copied"));
        return null;
    }

    /// <summary>Returns null when the file changed while it was being read.</summary>
    private FileEntry? TryCopy(ScannedItem item, string source, CancellationToken cancel, Action<long> stored)
    {
        using var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.SequentialScan);
        var length = file.Length;
        var modified = File.GetLastWriteTimeUtc(source);
        var pieces = new List<string>();
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(ObjectStore.MaxPieceBytes, Math.Max(1, length)));
        try
        {
            var limit = Math.Min(buffer.Length, ObjectStore.MaxPieceBytes);
            for (long left = length; left > 0;)
            {
                cancel.ThrowIfCancellationRequested();
                var read = file.ReadAtLeast(buffer.AsSpan(0, (int)Math.Min(limit, left)), (int)Math.Min(limit, left), throwOnEndOfStream: false);
                if (read == 0) return null;
                pieces.Add(Put(buffer.AsMemory(0, read)));
                left -= read;
                stored(read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        if (file.Length != length || File.GetLastWriteTimeUtc(source) != modified) return null;
        return ToEntry(item with { Size = length, ModifiedUtc = modified }, tokens.ToPortable(item.FullPath), pieces);
    }

    private List<string> StoreBytes(byte[] bytes, CancellationToken cancel)
    {
        var pieces = new List<string>();
        for (var at = 0; at < bytes.Length; at += ObjectStore.MaxPieceBytes)
        {
            cancel.ThrowIfCancellationRequested();
            var length = Math.Min(ObjectStore.MaxPieceBytes, bytes.Length - at);
            pieces.Add(Put(bytes.AsMemory(at, length)));
        }
        return pieces;
    }

    private string Put(ReadOnlyMemory<byte> piece)
    {
        return WithRoom(() =>
        {
            var hash = repo.Objects.Put(piece.Span);
            lock (_gate) _inProgress.Add(hash);
            return hash;
        });
    }

    /// <summary>Writes something, dropping the oldest backups if the drive is full and that would be enough.</summary>
    private T WithRoom<T>(Func<T> write)
    {
        var checkedRoom = false;
        DestinationFullException full;
        while (true)
        {
            _room.EnterReadLock();
            var before = _timesRoomWasMade;
            try { return OnDrive(write); }
            catch (DestinationFullException e) { full = e; }
            finally { _room.ExitReadLock(); }

            _room.EnterWriteLock();
            try
            {
                // Another worker met the same full drive and has just made room, so no more history needs to go yet.
                if (_timesRoomWasMade != before) continue;
                if (!checkedRoom && OnDrive(() => repo.Space().Free + _cleaner.SpaceInOlderBackups(_inProgress)) < _bytesLeft) throw full;
                checkedRoom = true;
                if (!OnDrive(() => _cleaner.DropOldest(_inProgress))) throw full;
                _timesRoomWasMade++;
            }
            finally { _room.ExitWriteLock(); }
        }
    }

    private string NewId()
    {
        var taken = OnDrive(repo.ListIds).ToHashSet();
        var time = _started;
        while (taken.Contains(Repository.IdFor(time, PcName))) time = time.AddSeconds(1);
        return Repository.IdFor(time, PcName);
    }

    private static FileEntry ToEntry(ScannedItem item, string portable, IReadOnlyList<string> pieces) =>
        new(portable, item.Kind, item.Size, item.ModifiedUtc, item.Attributes, item.LinkTarget, pieces);

    private static string ReasonFor(Exception e) => (e.HResult & 0xFFFF) switch
    {
        32 or 33 => "In use by another app",
        2 or 3 => "Deleted while the backup was running",
        5 => "Windows didn't allow this file to be read",
        _ => "Couldn't be read",
    };

    private void OnDrive(Action action) => OnDrive(() => { action(); return true; });

    /// <summary>Runs something on the backup drive, so its failures aren't mistaken for problems with a source file.</summary>
    private T OnDrive<T>(Func<T> action)
    {
        try { return action(); }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 112 or 39) { throw new DestinationFullException(e); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var gone = !File.Exists(Path.Combine(repo.Folder, "repo.json"));
            throw new DestinationLostException((gone ? "The backup drive was disconnected." : "Rewind couldn't write to the backup drive.")
                + " Your earlier backups are safe.", e);
        }
    }
}
