using System.Security;
using Rewind.Core.Paths;
using Rewind.Core.Storage;

namespace Rewind.Core.Scan;

public record ScannedItem(string FullPath, EntryKind Kind, long Size, DateTime ModifiedUtc, FileAttributes Attributes, string? LinkTarget);

/// <summary>Lists everything under a folder that should be backed up.</summary>
public class FileScanner(ExclusionRules rules, PathTokens tokens, IEnumerable<string> neverEnter)
{
    private const FileAttributes CloudOnly = (FileAttributes)0x400000 | (FileAttributes)0x40000 | FileAttributes.Offline;
    private const FileAttributes HiddenSystem = FileAttributes.Hidden | FileAttributes.System;
    private readonly string[] _neverEnter = [.. neverEnter.Select(Path.TrimEndingDirectorySeparator)];

    /// <param name="map">Turns a live path into the one to read from, such as inside a shadow copy.</param>
    public IEnumerable<ScannedItem> Scan(string root, Action<SkippedItem> onSkipped, Func<string, string>? map = null)
    {
        map ??= path => path;
        var pending = new Stack<string>();
        if (!IsLeftOut(root)) pending.Push(Path.TrimEndingDirectorySeparator(root));

        while (pending.TryPop(out var folder))
        {
            FileSystemInfo[] children;
            try { children = new DirectoryInfo(map(folder)).GetFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
                onSkipped(new SkippedItem(folder, e is DirectoryNotFoundException ? "Not found" : "Windows didn't allow this folder to be read"));
                continue;
            }

            foreach (var child in children)
            {
                var path = Path.Join(folder, child.Name);
                if (IsLeftOut(path)) continue;
                if (Describe(child, path, onSkipped) is not { } item) continue;
                if (item.Kind == EntryKind.Directory) pending.Push(path);
                yield return item;
            }
        }
    }

    protected virtual FileAttributes AttributesOf(FileSystemInfo info) => info.Attributes;

    private ScannedItem? Describe(FileSystemInfo info, string path, Action<SkippedItem> onSkipped)
    {
        try
        {
            var attributes = AttributesOf(info);
            var isFolder = attributes.HasFlag(FileAttributes.Directory);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is { } target)
            {
                // Windows' own compatibility links, such as "My Documents", exist on every PC.
                if ((attributes & HiddenSystem) == HiddenSystem) return null;
                return new ScannedItem(path, EntryKind.Link, 0, info.LastWriteTimeUtc, attributes, target);
            }
            if (isFolder) return new ScannedItem(path, EntryKind.Directory, 0, info.LastWriteTimeUtc, attributes, null);
            // It holds copies of these same files, so including it would make every backup hugely bigger.
            if (ArchiveFile.IsName(path))
            {
                onSkipped(new SkippedItem(path, "Rewind's own backup file"));
                return null;
            }
            if ((attributes & CloudOnly) != 0)
            {
                onSkipped(new SkippedItem(path, "Stored only in the cloud"));
                return null;
            }
            return new ScannedItem(path, EntryKind.File, ((FileInfo)info).Length, info.LastWriteTimeUtc, attributes, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            onSkipped(new SkippedItem(path, "Couldn't be read"));
            return null;
        }
    }

    private bool IsLeftOut(string path) =>
        _neverEnter.Any(folder => PathTokens.IsSameOrInside(path, folder)) || rules.IsExcluded(tokens.ToPortable(path));
}
