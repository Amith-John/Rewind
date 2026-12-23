using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace Rewind.Core.Storage;

public sealed class BackupInUseException() : Exception("Another backup is already running on this drive.");
public sealed class NewerFormatException() : Exception("This backup was made by a newer version of Rewind.");
public sealed class DamagedSnapshotException(string id, Exception inner) : Exception($"The backup from {id} is damaged and can't be read.", inner);

/// <summary>The "Rewind Backups" folder on a backup drive.</summary>
public sealed class Repository
{
    public const string FolderName = "Rewind Backups";
    public const int FormatVersion = 1;
    private const string IdFormat = "yyyy-MM-dd'T'HHmmss'Z'";
    private const string Extension = ".json.gz";

    private record Info(Guid Id, int FormatVersion);

    private Repository(string destination, Guid id)
    {
        Id = id;
        Folder = FolderIn(destination);
        Objects = new ObjectStore(Path.Combine(Folder, "objects"));
        Space = () => DriveSpace.Of(Folder);
    }

    public Guid Id { get; }
    public string Folder { get; }
    public ObjectStore Objects { get; internal set; }
    public Func<(long Free, long Total)> Space { get; internal set; }
    private string Snapshots => Path.Combine(Folder, "snapshots");

    public static string FolderIn(string destination) => Path.Combine(destination, FolderName);

    public static Repository Create(string destination)
    {
        if (Open(destination) is { } existing) return existing;
        var repository = new Repository(destination, Guid.NewGuid());
        Directory.CreateDirectory(repository.Snapshots);
        WriteThenRename(Path.Combine(repository.Folder, "repo.json"),
            stream => JsonSerializer.Serialize(stream, new Info(repository.Id, FormatVersion)));
        return repository;
    }

    public static Repository? Open(string destination)
    {
        var file = Path.Combine(FolderIn(destination), "repo.json");
        if (!File.Exists(file)) return null;
        Info info;
        try { info = JsonSerializer.Deserialize<Info>(File.ReadAllBytes(file))!; }
        catch (JsonException e) { throw new InvalidDataException("The backup folder's information file is damaged.", e); }
        return info.FormatVersion > FormatVersion ? throw new NewerFormatException() : new Repository(destination, info.Id);
    }

    /// <summary>A backup's name: its time, then the PC it came from, so several PCs can share a drive.</summary>
    public static string IdFor(DateTime utc, string? pcName = null)
    {
        var pc = new string([.. (pcName ?? "").Where(IsPcCharacter).Take(63)]);
        return utc.ToString(IdFormat, CultureInfo.InvariantCulture) + (pc.Length > 0 ? "~" + pc : "");
    }

    /// <summary>The PC a backup came from, or an empty text.</summary>
    public static string PcOf(string id) => id.IndexOf('~') is >= 0 and var at ? id[(at + 1)..] : "";

    private static bool IsPcCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    public static DateTime TimeOf(string id) =>
        DateTime.ParseExact(id.Split('~')[0], IdFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public void Save(Snapshot snapshot)
    {
        Directory.CreateDirectory(Snapshots);
        WriteThenRename(PathOf(snapshot.Id), stream =>
        {
            using var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
            JsonSerializer.Serialize(gzip, snapshot);
        });
    }

    public IReadOnlyList<string> ListIds()
    {
        if (!Directory.Exists(Snapshots)) return [];
        return [.. Directory.EnumerateFiles(Snapshots)
            .Select(file => Path.GetFileName(file))
            .Where(name => name.EndsWith(Extension, StringComparison.Ordinal))
            .Select(name => name[..^Extension.Length])
            .Where(IsId)
            .OrderDescending(StringComparer.Ordinal)];
    }

    public Snapshot Load(string id)
    {
        try
        {
            using var file = File.OpenRead(PathOf(id));
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<Snapshot>(gzip) ?? throw new InvalidDataException("Empty backup record.");
        }
        catch (Exception e) when (e is JsonException or InvalidDataException) { throw new DamagedSnapshotException(id, e); }
    }

    /// <summary>Moves an unreadable record out of the way, so it no longer blocks new backups or clean-up.</summary>
    public void SetAside(string id) => File.Move(PathOf(id), PathOf(id) + ".damaged", overwrite: true);

    private string Unfinished => Path.Combine(Folder, "unfinished");

    /// <summary>True when the last backup didn't end properly, so its newest pieces may be half-written.</summary>
    public bool WasInterrupted => File.Exists(Unfinished);

    /// <summary>Leaves a mark on the drive that stays if the backup is cut short.</summary>
    public void BeginWriting()
    {
        using var file = new FileStream(Unfinished, FileMode.Create, FileAccess.Write);
        file.WriteByte(1);
        file.Flush(flushToDisk: true);
    }

    public void EndWriting() => File.Delete(Unfinished);

    public void DeleteSnapshot(string id) => File.Delete(PathOf(id));

    /// <summary>Held while writing. Windows releases it even if the app crashes.</summary>
    public IDisposable Lock()
    {
        const int sharingViolation = unchecked((int)0x80070020);
        try
        {
            return new FileStream(Path.Combine(Folder, "in-use"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException e) when (e.HResult == sharingViolation) { throw new BackupInUseException(); }
        catch (UnauthorizedAccessException) when (File.Exists(Path.Combine(Folder, "in-use"))) { throw new BackupInUseException(); }
    }

    private static void WriteThenRename(string path, Action<Stream> write)
    {
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            write(file);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private string PathOf(string id) => IsId(id)
        ? Path.Combine(Snapshots, id + Extension)
        : throw new ArgumentException("Not a backup name.", nameof(id));

    private static bool IsId(string id) =>
        DateTime.TryParseExact(id.Split('~')[0], IdFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        && (!id.Contains('~') || (PcOf(id).Length > 0 && PcOf(id).All(IsPcCharacter)));
}
