using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rewind.Core.Restore;

/// <summary>Keeps what a restore replaces, so it can be undone. Survives restarts: everything is on disk.</summary>
/// <remarks>
/// The folder holds "journal.jsonl", one line per step, and the saved files, each named by its line's number.
/// A line is only written once the saved file it speaks of is complete.
/// </remarks>
public sealed partial class UndoStore(string folder)
{
    [JsonConverter(typeof(JsonStringEnumConverter<FileStep>))]
    private enum FileStep
    {
        /// <summary>A file existed and was copied.</summary>
        File,
        /// <summary>A folder existed.</summary>
        Folder,
        /// <summary>Nothing existed.</summary>
        Added,
        /// <summary>A file was edited by the user between two runs of the same restore. The edit was copied.</summary>
        Edited,
        /// <summary>What the restore is about to write.</summary>
        Result,
        /// <summary>The step with this number has been undone.</summary>
        Undone,
    }

    private sealed record FileLine(FileStep Step, int Id, string Path, long Size = 0, DateTime CreatedUtc = default,
        DateTime ModifiedUtc = default, FileAttributes Attributes = default);

    /// <summary>The journal, as read from disk and kept up to date.</summary>
    private sealed class FileState
    {
        public readonly SortedDictionary<int, FileLine> ToUndo = [];
        public readonly Dictionary<string, FileLine> First = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<FileLine>> Results = new(StringComparer.OrdinalIgnoreCase);
        public int LastId;
        public int DamagedLines;

        public void Apply(FileLine line)
        {
            LastId = Math.Max(LastId, line.Id);
            switch (line.Step)
            {
                case FileStep.Result:
                    if (!Results.TryGetValue(line.Path, out var results)) Results[line.Path] = results = [];
                    results.Add(line);
                    break;
                case FileStep.Undone:
                    if (!ToUndo.Remove(line.Id, out var undone) || undone.Step == FileStep.Edited) break;
                    First.Remove(undone.Path);
                    Results.Remove(undone.Path);
                    break;
                default:
                    ToUndo[line.Id] = line;
                    if (line.Step != FileStep.Edited) First[line.Path] = line;
                    break;
            }
        }

        /// <summary>False when the user has changed the file since the restore wrote it.</summary>
        public bool WroteThis(string path) =>
            Results.TryGetValue(path, out var results) && DescribeFile(FileStep.Result, 0, path) is var now && results.Any(result => IsSameFile(result, now));
    }

    private FileState? _fileState;

    public string Folder { get; } = folder;
    private string FileJournal => Path.Combine(Folder, "journal.jsonl");

    /// <summary>Call before a file, folder or link is created or replaced. The first call per path wins.</summary>
    /// <remarks>Throws when the old version can't be saved. The caller must then leave the path alone.
    /// Callers that write files should call <see cref="RecordResult"/> first, or undo treats what they wrote as the user's work.</remarks>
    public void SaveBeforeChange(string path)
    {
        path = TidyPath(path);
        var state = LoadFiles();
        var kind = SafeFiles.KindOf(path);
        if (kind == ItemKind.Link) throw new IOException("A link can't be replaced safely.");

        if (state.First.TryGetValue(path, out var first))
        {
            // The first version stays the one to go back to, but work done since then must not get lost either.
            if (kind != ItemKind.File || state.WroteThis(path)) return;
            var now = DescribeFile(FileStep.Edited, 0, path);
            if (first.Step == FileStep.File && IsSameFile(first, now)) return;
            if (state.ToUndo.Values.Any(line => line.Step == FileStep.Edited && IsPath(line, path) && IsSameFile(line, now))) return;
            SaveFileCopy(FileStep.Edited, path);
        }
        else if (kind == ItemKind.File) SaveFileCopy(FileStep.File, path);
        else if (kind == ItemKind.Folder) AppendFile(DescribeFile(FileStep.Folder, state.LastId + 1, path), flush: true);
        else AppendFile(new FileLine(FileStep.Added, state.LastId + 1, path), flush: true);
    }

    /// <summary>Notes what is about to be put at a path, so undo can tell it from later edits.
    /// Call before <see cref="SaveBeforeChange"/> and the change itself, so a crash in between can't leave a gap.</summary>
    /// <param name="ready">The finished file that will be moved to the path.</param>
    internal void RecordResult(string path, string ready)
    {
        path = TidyPath(path);
        var state = LoadFiles();
        var line = DescribeFile(FileStep.Result, 0, ready) with { Path = path };
        if (state.Results.TryGetValue(path, out var results) && results.Any(result => IsSameFile(result, line))) return;
        // On the first change, saving the old version comes next and flushes this line too.
        AppendFile(line, flush: state.First.ContainsKey(path));
    }

    internal bool Knows(string path) => LoadFiles().First.ContainsKey(TidyPath(path));

    /// <summary>Call when a change that was prepared for didn't happen, so undo won't roll back the user's later work.
    /// Does nothing unless the path is still exactly as it was saved.</summary>
    internal void Forget(string path)
    {
        try
        {
            path = TidyPath(path);
            if (!LoadFiles().First.TryGetValue(path, out var first)) return;
            var kind = SafeFiles.KindOf(path);
            var isUnchanged = first.Step == FileStep.Added ? kind == ItemKind.Missing
                : first.Step == FileStep.File && kind == ItemKind.File && IsSameFile(first, DescribeFile(FileStep.File, 0, path));
            if (!isUnchanged) return;
            AppendFile(new FileLine(FileStep.Undone, first.Id, path), flush: true);
            if (first.Step == FileStep.File) SafeFiles.TryDelete(CopyOf(first));
        }
        // Keeping the record is always safe.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Puts everything back, newest change first.</summary>
    public void UndoAll()
    {
        var failures = new List<(string Item, Exception Error)>();
        try { UndoFiles(failures); }
        catch (Exception e) { failures.Add(("the list of saved files", e)); }

        Exception? registryFailure = null;
        try { UndoRegistry(); }
        catch (Exception e) { registryFailure = e; }

        if (failures.Count == 0)
        {
            if (registryFailure is not null) ExceptionDispatchInfo.Throw(registryFailure);
            return;
        }
        const int named = 5;
        var message = $"{failures.Count} {(failures.Count == 1 ? "item" : "items")} couldn't be put back: "
            + string.Join(", ", failures.Take(named).Select(failure => failure.Item))
            + (failures.Count > named ? $" and {failures.Count - named} more." : ".");
        if (registryFailure is not null) message += " " + registryFailure.Message;
        throw new IOException(message, new AggregateException(
            failures.Select(failure => failure.Error).Concat(registryFailure is null ? [] : [registryFailure])));
    }

    partial void UndoRegistry();

    /// <summary>Links above these are part of how the PC is set up. Anything below them may have been swapped since the restore.</summary>
    private static readonly string[] KnownPlaces =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
    ];

    private static void RefuseLinks(string path)
    {
        var root = KnownPlaces.FirstOrDefault(place => place.Length > 0 && Rewind.Core.Paths.PathTokens.IsSameOrInside(path, place)) ?? Path.GetPathRoot(path)!;
        for (var parent = Path.GetDirectoryName(path); parent?.Length > root.Length; parent = Path.GetDirectoryName(parent))
            if (SafeFiles.KindOf(parent) == ItemKind.Link) throw new IOException("Its folder is now a link to another place.");
    }

    private void UndoFiles(List<(string Item, Exception Error)> failures)
    {
        var state = LoadFiles();
        for (var i = 0; i < state.DamagedLines; i++) failures.Add(("a damaged undo record", new InvalidDataException()));

        // Folders wait until everything inside them is done.
        var folders = new List<FileLine>();
        foreach (var line in state.ToUndo.Values.Reverse().ToList())
        {
            Attempt(line, () =>
            {
                if (SafeFiles.KindOf(line.Path) == ItemKind.Folder && line.Step is FileStep.Added or FileStep.Folder)
                {
                    folders.Add(line);
                    return false;
                }
                switch (line.Step)
                {
                    case FileStep.File: SafeFiles.WhenFree(() => PutFileBack(state, line)); break;
                    case FileStep.Edited: PutEditBeside(line); break;
                    case FileStep.Added: SafeFiles.WhenFree(() => RemoveAdded(state, line.Path)); break;
                }
                return true;
            });
        }
        foreach (var line in folders.OrderByDescending(line => line.Path.Length))
        {
            Attempt(line, () => line.Step == FileStep.Added ? RemoveFolderIfEmpty(line.Path) : PutFolderBack(line));
        }

        void Attempt(FileLine line, Func<bool> undo)
        {
            try
            {
                RefuseLinks(line.Path);
                if (undo()) AppendFile(new FileLine(FileStep.Undone, line.Id, line.Path), flush: false);
            }
            catch (Exception e) { failures.Add((line.Path, e)); }
        }
    }

    private void PutFileBack(FileState state, FileLine saved)
    {
        var path = saved.Path;
        var kind = SafeFiles.KindOf(path);
        if (kind is ItemKind.Folder or ItemKind.Link) throw new IOException("Something else is in its place now.");
        if (kind == ItemKind.File && IsSameFile(saved, DescribeFile(FileStep.File, 0, path)))
        {
            SafeFiles.SetAttributes(path, saved.Attributes);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = SafeFiles.TemporaryFor(path);
        try
        {
            CopyOut(saved, temporary);
            if (kind == ItemKind.File)
            {
                SafeFiles.CopySpecialPermissions(path, temporary);
                if (!state.WroteThis(path))
                {
                    File.Move(path, FreeNameBeside(path));
                    kind = ItemKind.Missing;
                }
            }
            SafeFiles.Replace(temporary, path, overwrite: kind == ItemKind.File);
        }
        finally { SafeFiles.TryDelete(temporary); }
    }

    private void PutEditBeside(FileLine edited)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(edited.Path)!);
        var temporary = SafeFiles.TemporaryFor(edited.Path);
        try
        {
            CopyOut(edited, temporary);
            File.Move(temporary, FreeNameBeside(edited.Path));
        }
        finally { SafeFiles.TryDelete(temporary); }
    }

    private static void RemoveAdded(FileState state, string path)
    {
        switch (SafeFiles.KindOf(path))
        {
            case ItemKind.Link: SafeFiles.DeleteLink(path); break;
            case ItemKind.File when state.WroteThis(path): SafeFiles.Delete(path); break;
            case ItemKind.File: File.Move(path, FreeNameBeside(path)); break;
        }
    }

    /// <summary>Returns false when something is still inside, so a later undo tries again.</summary>
    private static bool RemoveFolderIfEmpty(string path)
    {
        if (Directory.EnumerateFileSystemEntries(path).Any()) return false;
        // Windows won't remove a read-only folder.
        File.SetAttributes(path, FileAttributes.Directory);
        Directory.Delete(path, recursive: false);
        return true;
    }

    private static bool PutFolderBack(FileLine saved)
    {
        Directory.SetLastWriteTimeUtc(saved.Path, saved.ModifiedUtc);
        SafeFiles.SetAttributes(saved.Path, saved.Attributes);
        return true;
    }

    private void SaveFileCopy(FileStep step, string path)
    {
        Directory.CreateDirectory(Folder);
        var line = DescribeFile(step, LoadFiles().LastId + 1, path);
        var copy = CopyOf(line);
        try
        {
            File.Copy(path, copy, overwrite: true);
            File.SetAttributes(copy, FileAttributes.Normal);
            SafeFiles.Flush(copy);
            // Someone saving the file at this very moment could leave us with half of it.
            if (!IsSameFile(line, DescribeFile(step, 0, path)) || new FileInfo(copy).Length != line.Size) throw new InUseException();
            AppendFile(line, flush: true);
        }
        catch
        {
            SafeFiles.TryDelete(copy);
            throw;
        }
    }

    private void CopyOut(FileLine saved, string to)
    {
        var copy = new FileInfo(CopyOf(saved));
        if (!copy.Exists || copy.Length != saved.Size) throw new IOException("The saved copy is missing or damaged.");
        if (SafeFiles.KindOf(to) != ItemKind.Missing) SafeFiles.Delete(to);
        File.Copy(copy.FullName, to);
        SafeFiles.Flush(to);
        File.SetCreationTimeUtc(to, saved.CreatedUtc);
        File.SetLastWriteTimeUtc(to, saved.ModifiedUtc);
        SafeFiles.SetAttributes(to, saved.Attributes);
    }

    private string CopyOf(FileLine line) => Path.Combine(Folder, line.Id.ToString("D6", System.Globalization.CultureInfo.InvariantCulture));

    private static string FreeNameBeside(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        // ".gitconfig" is a name, not an extension.
        if (name.Length == 0) (name, extension) = (extension, "");
        for (var number = 1; ; number++)
        {
            var note = number == 1 ? " (changed after restore)" : $" (changed after restore {number})";
            var room = 255 - note.Length - extension.Length;
            var shortened = room > 0 && name.Length > room ? name[..room] : name;
            var candidate = Path.Join(Path.GetDirectoryName(path), shortened + note + extension);
            if (SafeFiles.KindOf(candidate) == ItemKind.Missing) return candidate;
        }
    }

    private static FileLine DescribeFile(FileStep step, int id, string path)
    {
        FileSystemInfo info = step == FileStep.Folder ? new DirectoryInfo(path) : new FileInfo(path);
        return new FileLine(step, id, path, (info as FileInfo)?.Length ?? 0, info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);
    }

    private static bool IsSameFile(FileLine a, FileLine b) => a.Size == b.Size && SafeFiles.SameTime(a.ModifiedUtc, b.ModifiedUtc);

    private static bool IsPath(FileLine line, string path) => line.Path.Equals(path, StringComparison.OrdinalIgnoreCase);

    private static string TidyPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private FileState LoadFiles()
    {
        if (_fileState is not null) return _fileState;
        var state = new FileState();
        if (Directory.Exists(Folder))
        {
            // A copy without a journal line, left by a crash, must not share its number with a new one.
            foreach (var file in Directory.EnumerateFiles(Folder))
                if (int.TryParse(Path.GetFileName(file), out var id)) state.LastId = Math.Max(state.LastId, id);
        }
        if (File.Exists(FileJournal))
        {
            var bytes = File.ReadAllBytes(FileJournal);
            var complete = bytes.AsSpan().LastIndexOf((byte)'\n') + 1;
            // A half-written last line belongs to a change that never happened.
            if (complete < bytes.Length)
            {
                using var file = new FileStream(FileJournal, FileMode.Open, FileAccess.Write, FileShare.None);
                file.SetLength(complete);
            }
            for (int at = 0, end; at < complete; at = end + 1)
            {
                end = at + bytes.AsSpan(at).IndexOf((byte)'\n');
                if (ParseFileLine(bytes.AsSpan(at, end - at)) is { } line) state.Apply(line);
                else state.DamagedLines++;
            }
        }
        return _fileState = state;
    }

    private static FileLine? ParseFileLine(ReadOnlySpan<byte> json)
    {
        try { return JsonSerializer.Deserialize<FileLine>(json) is { Path.Length: > 0 } line ? line : null; }
        catch (JsonException) { return null; }
    }

    private void AppendFile(FileLine line, bool flush)
    {
        var state = LoadFiles();
        try
        {
            Directory.CreateDirectory(Folder);
            using var file = new FileStream(FileJournal, FileMode.Append, FileAccess.Write, FileShare.Read, 0);
            file.Write([.. JsonSerializer.SerializeToUtf8Bytes(line), (byte)'\n']);
            if (flush) file.Flush(flushToDisk: true);
        }
        catch
        {
            // Part of the line may be on disk. Reading the journal again removes it.
            _fileState = null;
            throw;
        }
        state.Apply(line);
    }
}
