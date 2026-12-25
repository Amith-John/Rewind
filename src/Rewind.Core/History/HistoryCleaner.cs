using Rewind.Core.Storage;

namespace Rewind.Core.History;

/// <summary>Removes old backups and the pieces only they used. Call it while holding the repository lock.</summary>
public sealed class HistoryCleaner(Repository repo)
{
    /// <summary>The backup just made, which must stay even if the clock says an older one is newer.</summary>
    public string? Protect { get; set; }

    /// <summary>Stops the tidying early. What is left over goes the next time something is removed.</summary>
    public CancellationToken Cancel { get; set; }

    internal const double LowSpace = 0.05;
    private static readonly IReadOnlySet<string> Nothing = new HashSet<string>();

    /// <summary>Applies the normal history rules.</summary>
    public void Clean(DateTime nowUtc)
    {
        var ids = repo.ListIds();
        // Each PC has its own history, so one that is used less isn't pushed out by the others.
        var keep = ids.GroupBy(Repository.PcOf)
            .SelectMany(pc => RetentionPolicy.ToKeep(pc.Select(id => (id, Repository.TimeOf(id))), nowUtc)).ToHashSet();
        Remove([.. ids.Where(id => !keep.Contains(id) && id != Protect)], Nothing);
    }

    /// <summary>Drops the oldest backups while the drive is nearly full, if that can actually help.</summary>
    public void KeepSomeSpaceFree()
    {
        var (free, total) = repo.Space();
        var wanted = (long)(total * LowSpace);
        if (free >= wanted || free + SpaceInOlderBackups(Nothing) < wanted) return;
        while (repo.Space().Free < wanted && DropOldest(Nothing)) { }
    }

    /// <summary>Drops the oldest backup. Returns false when nothing more may be removed.</summary>
    /// <param name="inProgress">Pieces already written for a backup that isn't finished yet.</param>
    public bool DropOldest(IReadOnlySet<string> inProgress)
    {
        var oldest = repo.ListIds().Except(MustStay()).LastOrDefault();
        return oldest is not null && Remove([oldest], inProgress);
    }

    /// <summary>How much would be freed by keeping only the newest backup.</summary>
    public long SpaceInOlderBackups(IReadOnlySet<string> inProgress)
    {
        if (PiecesUsedBy(MustStay()) is not { } used) return 0;
        return repo.Objects.List().Where(piece => !used.Contains(piece) && !inProgress.Contains(piece)).Sum(repo.Objects.SizeOf);
    }

    /// <summary>The newest backup of every PC, and the one just made.</summary>
    private List<string> MustStay() => [.. repo.ListIds().GroupBy(Repository.PcOf).Select(pc => pc.First())
        .Concat(repo.ListIds().Where(id => id == Protect)).Distinct()];

    private bool Remove(IReadOnlyList<string> ids, IReadOnlySet<string> inProgress)
    {
        if (ids.Count == 0) return false;
        // Work out what is still needed before deleting anything. If any record can't be read, delete nothing.
        if (PiecesUsedBy(repo.ListIds().Except(ids)) is not { } used) return false;

        foreach (var id in ids) repo.DeleteSnapshot(id);
        foreach (var piece in repo.Objects.List().ToList())
        {
            if (Cancel.IsCancellationRequested) break;
            if (!used.Contains(piece) && !inProgress.Contains(piece)) repo.Objects.Delete(piece);
        }
        return true;
    }

    private HashSet<string>? PiecesUsedBy(IEnumerable<string> ids)
    {
        var used = new HashSet<string>();
        try
        {
            foreach (var id in ids)
            {
                if (Cancel.IsCancellationRequested) return null;
                Snapshot snapshot;
                try { snapshot = repo.Load(id); }
                catch (DamagedSnapshotException)
                {
                    // Out of the way for next time. Nothing is deleted this time, in case the drive only had a hiccup.
                    repo.SetAside(id);
                    throw;
                }
                used.UnionWith(snapshot.RegistryPieces);
                foreach (var file in snapshot.Files) used.UnionWith(file.Pieces);
            }
        }
        // An unreadable record may only be a hiccup of the drive, so nothing is deleted while it lasts.
        catch (Exception e) when (e is DamagedSnapshotException or IOException or UnauthorizedAccessException) { return null; }
        return used;
    }
}
