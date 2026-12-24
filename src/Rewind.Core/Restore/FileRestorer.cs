using Rewind.Core.Backup;
using Rewind.Core.Paths;
using Rewind.Core.Storage;

namespace Rewind.Core.Restore;

public enum OverwriteRule { KeepNewer, AlwaysReplace }

/// <summary>Puts files back. Each one is built beside its target and checked before the old version is saved and replaced.</summary>
public sealed class FileRestorer(IBackupSource repo, PathTokens tokens, UndoStore undo)
{
    private const string Damaged = "Damaged in the backup";
    private const string BadPlace = "Its location in the backup isn't valid";

    /// <param name="Root">The profile, ProgramData, drive or chosen folder that the target is in.</param>
    private readonly record struct Place(string Target, string Root);

    /// <summary>A reason, in words for the user, why one item can't be restored.</summary>
    private sealed class RefusedException(string reason) : Exception(reason);

    /// <summary>For tests: called with the target path after each piece is written.</summary>
    internal Action<string>? PieceWritten { get; set; }

    /// <param name="otherFolder">Null puts files where they came from. Otherwise they go under this folder and nothing else is touched.</param>
    public void Restore(IEnumerable<FileEntry> files, OverwriteRule rule, string? otherFolder, RestoreReport report,
        CancellationToken cancel)
    {
        if (otherFolder is not null) otherFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(otherFolder));
        var byKind = files.ToLookup(entry => entry.Kind);
        var folders = new List<(FileEntry Entry, Place Place)>();
        var written = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Shortest first, so a folder always comes before the ones inside it.
        foreach (var entry in byKind[EntryKind.Directory].OrderBy(entry => entry.Path?.Length))
        {
            Attempt(entry, place =>
            {
                if (place.Target.Length <= place.Root.Length) return;
                CheckParents(place);
                if (SafeFiles.KindOf(place.Target) is var kind and (ItemKind.File or ItemKind.Link)) throw InTheWay(kind);
                undo.SaveBeforeChange(place.Target);
                MakeFolder(place.Target);
                folders.Add((entry, place));
            });
        }

        foreach (var entry in byKind[EntryKind.File])
        {
            Attempt(entry, place =>
            {
                // In another folder, "%USERPROFILE%\D\x" and "D:\x" end up in the same place.
                if (!written.TryAdd(place.Target, entry.Path))
                {
                    if (written[place.Target].Equals(entry.Path, StringComparison.OrdinalIgnoreCase)) return;
                    throw new RefusedException("Another file from this backup already has this name here");
                }
                RestoreFile(entry, place, rule, report, cancel);
            });
        }

        foreach (var entry in byKind[EntryKind.Link])
        {
            Attempt(entry, place =>
            {
                if (otherFolder is not null) report.Kept.Add(new ReportLine(place.Target, "Links aren't copied to another folder"));
                else RestoreLink(entry, place, report);
            });
        }

        // Last and deepest first, because adding files changes their folder's time.
        foreach (var (entry, place) in Enumerable.Reverse(folders))
        {
            Attempt(entry, _ =>
            {
                CheckParents(place);
                if (SafeFiles.KindOf(place.Target) != ItemKind.Folder) return;
                SetTime(place.Target, entry.ModifiedUtc, isFolder: true);
                SafeFiles.SetAttributes(place.Target, entry.Attributes);
            });
        }

        // One bad entry never stops the rest. Only cancelling, a lost backup drive and a full disk do.
        void Attempt(FileEntry entry, Action<Place> restore)
        {
            cancel.ThrowIfCancellationRequested();
            var item = entry.Path ?? "";
            try
            {
                var place = PlaceOf(entry, otherFolder);
                item = place.Target;
                restore(place);
            }
            catch (Exception e) when (e is not OperationCanceledException and not RefusedException && !repo.IsReachable)
            {
                throw new DestinationLostException("The backup drive was disconnected. Connect it and try again.", e);
            }
            catch (Exception e) when (SafeFiles.IsOutOfSpace(e)) { throw new IOException("This PC ran out of space.", e); }
            catch (Exception e) when (e is not OperationCanceledException) { report.Failed.Add(new ReportLine(item, NoteFor(e))); }
        }
    }

    private void RestoreFile(FileEntry entry, Place place, OverwriteRule rule, RestoreReport report, CancellationToken cancel)
    {
        var target = place.Target;
        CheckParents(place);
        if (IsLeftAlone()) return;
        if (entry.Size > uint.MaxValue && IsFat32(target)) throw new RefusedException("Too large for this drive");

        MakeFolder(Path.GetDirectoryName(target)!);
        var temporary = SafeFiles.TemporaryFor(target);
        var replaced = false;
        var changedBefore = undo.Knows(target);
        try
        {
            Build(entry, target, temporary, cancel);
            SafeFiles.WhenFree(() =>
            {
                // Building can take minutes, so look again at what is there now.
                CheckParents(place);
                if (IsLeftAlone()) return;
                var exists = SafeFiles.KindOf(target) == ItemKind.File;
                undo.RecordResult(target, temporary);
                undo.SaveBeforeChange(target);
                if (exists) SafeFiles.CopySpecialPermissions(target, temporary);
                SafeFiles.Replace(temporary, target, exists);
                replaced = true;
                report.Restored.Add(new ReportLine(target, exists ? "Replaced, old version saved" : "Restored"));
            }, cancel);
        }
        finally
        {
            SafeFiles.TryDelete(temporary);
            if (!replaced && !changedBefore) undo.Forget(target);
        }

        bool IsLeftAlone()
        {
            var kind = SafeFiles.KindOf(target);
            if (kind == ItemKind.Missing) return false;
            if (kind != ItemKind.File) throw InTheWay(kind);
            var existing = new FileInfo(target);
            if (existing.Length == entry.Size && SafeFiles.SameTime(existing.LastWriteTimeUtc, entry.ModifiedUtc)) return true;
            if (rule != OverwriteRule.KeepNewer || existing.LastWriteTimeUtc <= entry.ModifiedUtc
                || SafeFiles.SameTime(existing.LastWriteTimeUtc, entry.ModifiedUtc)) return false;
            report.Kept.Add(new ReportLine(target, "Newer on this PC"));
            return true;
        }
    }

    private void Build(FileEntry entry, string target, string temporary, CancellationToken cancel)
    {
        // Something left here by a crash is removed, not opened: it could be a link.
        if (SafeFiles.KindOf(temporary) != ItemKind.Missing) SafeFiles.Delete(temporary);
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0))
        {
            foreach (var hash in entry.Pieces ?? throw new RefusedException(Damaged))
            {
                cancel.ThrowIfCancellationRequested();
                file.Write(Read(hash));
                PieceWritten?.Invoke(target);
            }
            cancel.ThrowIfCancellationRequested();
            if (file.Length != entry.Size) throw new RefusedException(Damaged);
            // Otherwise a power cut just after the rename could leave a file full of zeros.
            file.Flush(flushToDisk: true);
        }
        SetTime(temporary, entry.ModifiedUtc, isFolder: false);
        SafeFiles.SetAttributes(temporary, entry.Attributes);
    }

    private byte[] Read(string hash)
    {
        try { return repo.Get(hash); }
        catch (Exception e) when (e is ArgumentException or NullReferenceException) { throw new DamagedPieceException(hash); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new BackupUnreadableException(e); }
    }

    private sealed class BackupUnreadableException(Exception inner) : Exception("Couldn't be read from the backup", inner);

    private void RestoreLink(FileEntry entry, Place place, RestoreReport report)
    {
        CheckParents(place);
        if (SafeFiles.KindOf(place.Target) != ItemKind.Missing)
        {
            report.Kept.Add(new ReportLine(place.Target, "Something with this name is already here"));
            return;
        }
        if (entry.LinkTarget is not { Length: >= 3 } to || !char.IsAsciiLetter(to[0]) || to[1] != ':' || to[2] != '\\' || to.Contains('\0'))
            throw new RefusedException("This link doesn't point to a folder on a drive, so it wasn't recreated");

        MakeFolder(Path.GetDirectoryName(place.Target)!);
        undo.SaveBeforeChange(place.Target);
        try
        {
            if (entry.Attributes.HasFlag(FileAttributes.Directory)) SafeFiles.CreateJunction(place.Target, Path.GetFullPath(to));
            else File.CreateSymbolicLink(place.Target, Path.GetFullPath(to));
        }
        catch
        {
            undo.Forget(place.Target);
            throw;
        }
        report.Restored.Add(new ReportLine(place.Target, "Restored"));
    }

    private Place PlaceOf(FileEntry entry, string? otherFolder)
    {
        if (string.IsNullOrEmpty(entry.Path)) throw new RefusedException(BadPlace);
        var local = tokens.ToLocal(entry.Path);
        var root = PathTokens.IsSameOrInside(local, tokens.UserProfile) ? tokens.UserProfile
            : PathTokens.IsSameOrInside(local, tokens.ProgramData) ? tokens.ProgramData
            : local[0] == '\\' ? string.Join('\\', local.Split('\\').Take(4)) + "\\" : local[..3];
        if (otherFolder is not null)
        {
            var inside = entry.Path[0] == '\\' ? entry.Path[2..]
                : entry.Path[0] != '%' ? $@"{entry.Path[0]}\{entry.Path[3..]}"
                : entry.Path.StartsWith("%PROGRAMDATA%", StringComparison.OrdinalIgnoreCase) ? "ProgramData" + entry.Path["%PROGRAMDATA%".Length..]
                : entry.Path["%USERPROFILE%".Length..].TrimStart('\\');
            local = inside.Length == 0 ? otherFolder : Path.Join(otherFolder, inside);
            root = otherFolder;
        }
        else if (root.Length == 3 && !Directory.Exists(root)) throw new RefusedException($"This PC has no drive {root[..2]}");

        // Windows quietly turns some names into others, "a.txt." into "a.txt" for example, which could hit the wrong file.
        var parts = local[root.Length..].TrimStart('\\');
        if (parts.Length > 0 && (parts.Split('\\').Any(IsBadName) || Path.GetFullPath(local) != local)) throw new RefusedException(BadPlace);
        return new Place(local, root);
    }

    private static bool IsBadName(string name) =>
        name.Length == 0 || name[^1] is '.' or ' ' || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;

    /// <summary>Refuses to write through a link, which could send files somewhere unexpected.</summary>
    private static void CheckParents(Place place)
    {
        for (var parent = Path.GetDirectoryName(place.Target); parent?.Length > place.Root.Length; parent = Path.GetDirectoryName(parent))
        {
            var kind = SafeFiles.KindOf(parent);
            if (kind == ItemKind.Link) throw new RefusedException("Its folder is a link to another place");
            if (kind == ItemKind.File) throw new RefusedException("A file is in the way of its folder");
        }
    }

    /// <summary>Creates a folder and any missing ones above it, each recorded so undo can remove it.</summary>
    private void MakeFolder(string folder)
    {
        if (Directory.Exists(folder)) return;
        if (Path.GetDirectoryName(folder) is { } parent) MakeFolder(parent);
        undo.SaveBeforeChange(folder);
        Directory.CreateDirectory(folder);
    }

    private static void SetTime(string path, DateTime modifiedUtc, bool isFolder)
    {
        // Windows can't store earlier times. The contents matter more than a damaged date.
        if (modifiedUtc.Year <= 1601) return;
        if (isFolder) Directory.SetLastWriteTimeUtc(path, modifiedUtc);
        else File.SetLastWriteTimeUtc(path, modifiedUtc);
    }

    private static bool IsFat32(string path)
    {
        try { return Path.GetPathRoot(path) is { Length: 3 } root && new DriveInfo(root).DriveFormat == "FAT32"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static RefusedException InTheWay(ItemKind kind) => new(kind switch
    {
        ItemKind.File => "A file with this name is in the way",
        ItemKind.Folder => "A folder with this name is in the way",
        _ => "A link with this name is in the way",
    });

    private static string NoteFor(Exception e) => e switch
    {
        RefusedException or BackupUnreadableException or InUseException => e.Message,
        DamagedPieceException => Damaged,
        InvalidDataException => BadPlace,
        UnauthorizedAccessException => "Windows didn't allow this",
        _ when SafeFiles.IsInUse(e) => "In use by another app",
        _ => "Couldn't be written",
    };
}
