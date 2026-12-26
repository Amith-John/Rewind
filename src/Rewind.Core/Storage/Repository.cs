using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rewind.Core.Storage;

public sealed class BackupInUseException() : Exception("Another backup is already running on this drive.");
public sealed class NewerFormatException() : Exception("This backup was made by a newer version of Rewind.");
public sealed class DamagedSnapshotException(string id, Exception inner) : Exception($"The backup from {id} is damaged and can't be read.", inner);

/// <summary>The "Rewind Backups" folder on a backup drive.</summary>
public sealed class Repository : IBackupSource
{
    public const string FolderName = "Rewind Backups";
    public const int FormatVersion = 3;
    /// <summary>Without packs nothing has changed, so older versions can still read those backups.</summary>
    private const int UnencryptedVersion = 1, EncryptedVersion = 2;
    private const string IdFormat = "yyyy-MM-dd'T'HHmmss'Z'";
    private const string Extension = ".json.gz";

    private record Info(Guid Id, int FormatVersion,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KeyInfo? Lock = null);

    private ObjectStore? _objects;
    private BackupKey? _key;
    private int _version;

    private Repository(string destination, Guid id, KeyInfo? keyInfo, int version = UnencryptedVersion)
    {
        _version = Math.Max(version, keyInfo is null ? UnencryptedVersion : EncryptedVersion);
        Id = id;
        KeyInfo = keyInfo;
        Folder = FolderIn(destination);
        Space = () => DriveSpace.Of(Folder);
        if (keyInfo is null) _objects = NewStore(null);
    }

    public Guid Id { get; }
    public string Folder { get; }
    public ObjectStore Objects { get => _objects ?? throw new LockedBackupException(); internal set => _objects = value; }

    /// <summary>Null when the backup isn't encrypted.</summary>
    public KeyInfo? KeyInfo { get; }
    public bool IsEncrypted => KeyInfo is not null;
    /// <summary>True while an encrypted backup still needs its password.</summary>
    public bool IsLocked => IsEncrypted && _key is null;

    /// <param name="secret">The password or the recovery key.</param>
    public BackupKey Unlock(string secret)
    {
        var key = KeyInfo?.Unlock(secret) ?? throw new WrongPasswordException();
        UseKey(key);
        return key;
    }

    public void UseKey(BackupKey key)
    {
        _key = key;
        _objects = NewStore(key);
    }

    private ObjectStore NewStore(BackupKey? key)
    {
        var store = new ObjectStore(Path.Combine(Folder, "objects")) { Key = key, UsePacks = true };
        store.Packs.Free = () => Space().Free;
        store.Packs.BeforeFirst = () =>
        {
            _version = FormatVersion;
            WriteInfo();
        };
        return store;
    }

    public bool IsReachable => File.Exists(Path.Combine(Folder, "repo.json"));

    /// <summary>False when another backup drive now sits where this one was, for example under the same letter.</summary>
    public bool IsStillThere()
    {
        try
        {
            return Open(Path.GetDirectoryName(Folder)!) is { } now && now.Id == Id
                && (KeyInfo is null ? now.KeyInfo is null : now.KeyInfo?.Check is { } check && check.AsSpan().SequenceEqual(KeyInfo.Check));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NewerFormatException) { return false; }
    }
    public byte[] Get(string hash) => Objects.Get(hash);
    public Func<(long Free, long Total)> Space { get; internal set; }
    private string Snapshots => Path.Combine(Folder, "snapshots");

    public static string FolderIn(string destination) => Path.Combine(destination, FolderName);

    /// <param name="lockWith">Given for a new encrypted backup.</param>
    public static Repository Create(string destination, KeyInfo? lockWith = null)
    {
        if (Open(destination) is { } existing) return existing;
        var repository = new Repository(destination, Guid.NewGuid(), lockWith);
        if (repository.HasLeftovers()) throw new InvalidOperationException(
            "There are older backups here, but the file that describes them (repo.json) is missing. Choose another folder, so they aren't lost.");
        Directory.CreateDirectory(repository.Snapshots);
        repository.WriteInfo();
        return repository;
    }

    /// <summary>Writes the information file and its copy, unless they are right already.</summary>
    private void WriteInfo()
    {
        var info = JsonSerializer.SerializeToUtf8Bytes(new Info(Id, _version, KeyInfo));
        foreach (var path in new[] { CopyName, "repo.json" }.Select(name => Path.Combine(Folder, name)))
        {
            try { if (File.ReadAllBytes(path).AsSpan().SequenceEqual(info)) continue; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            WriteThenRename(path, stream => stream.Write(info));
        }
    }

    // An encrypted backup can't be opened without this file, so there are two of it.
    private const string CopyName = "repo-copy.json";

    /// <summary>Records this new backup couldn't read. They would be taken for damaged ones and thinned away.</summary>
    private bool HasLeftovers()
    {
        if (ListIds() is not [var newest, ..]) return false;
        if (IsEncrypted) return true;
        try { return Load(newest) is null; }
        catch (Exception e) when (e is DamagedSnapshotException or IOException) { return true; }
    }

    public static Repository? Open(string destination)
    {
        var file = Path.Combine(FolderIn(destination), "repo.json");
        var copy = Path.Combine(FolderIn(destination), CopyName);
        Info info;
        try
        {
            if (!File.Exists(file) && !File.Exists(copy)) return null;
            info = Read(file);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException && File.Exists(copy))
        {
            info = Read(copy);
            try { File.Copy(copy, file, overwrite: true); }
            catch (Exception stuck) when (stuck is IOException or UnauthorizedAccessException) { } // Reading works without it.
        }
        catch (JsonException e) { throw new InvalidDataException("The backup folder's information file is damaged.", e); }
        static Info Read(string path)
        {
            try { return JsonSerializer.Deserialize<Info>(File.ReadAllBytes(path)) is { } read && read.Id != Guid.Empty ? read : throw new JsonException("Empty."); }
            catch (JsonException e) when (Path.GetFileName(path) == CopyName) { throw new InvalidDataException("The backup folder's information file is damaged.", e); }
        }
        return info.FormatVersion > FormatVersion ? throw new NewerFormatException() : new Repository(destination, info.Id, info.Lock, info.FormatVersion);
    }

    /// <summary>A backup's name: its time, then the PC it came from, so several PCs can share a drive.</summary>
    public static string IdFor(DateTime utc, string? pcName = null)
    {
        var pc = new string([.. (pcName ?? "").Where(IsPcCharacter).Take(63)]);
        // Letters that can't be in the name still have to tell two PCs apart.
        if (pcName is not null && pc.Length != pcName.Length)
            pc = pc[..Math.Min(pc.Length, 50)] + "-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pcName)))[..8];
        return utc.ToString(IdFormat, CultureInfo.InvariantCulture) + (pc.Length > 0 ? "~" + pc : "");
    }

    /// <summary>The PC a backup came from, or an empty text.</summary>
    public static string PcOf(string id) => id.IndexOf('~') is >= 0 and var at ? id[(at + 1)..] : "";

    private static bool IsPcCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    public static DateTime TimeOf(string id) =>
        DateTime.ParseExact(id.Split('~')[0], IdFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public void Save(Snapshot snapshot)
    {
        if (IsLocked) throw new LockedBackupException();
        // A record must never name pieces that aren't safely on the drive.
        Objects.Packs.FinishWriting();
        Directory.CreateDirectory(Snapshots);
        WriteThenRename(PathOf(snapshot.Id), stream => stream.Write(Pack(snapshot, _key)));
    }

    internal static byte[] Pack(Snapshot snapshot, BackupKey? key)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true)) JsonSerializer.Serialize(gzip, snapshot);
        var packed = memory.GetBuffer().AsSpan(0, (int)memory.Length);
        return key is null ? packed.ToArray() : key.Seal(packed, "backup " + snapshot.Id);
    }

    internal static Snapshot Unpack(Stream stored, string id, BackupKey? key)
    {
        if (key is not null)
        {
            using var all = new MemoryStream();
            stored.CopyTo(all);
            stored = new MemoryStream(key.Open(all.GetBuffer().AsSpan(0, (int)all.Length), "backup " + id) ?? throw new InvalidDataException("The backup record was changed."));
        }
        using var gzip = new GZipStream(stored, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Snapshot>(gzip) ?? throw new InvalidDataException("Empty backup record.");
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
        if (IsLocked) throw new LockedBackupException();
        try
        {
            using var file = File.OpenRead(PathOf(id));
            return Unpack(file, id, _key);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException) { throw new DamagedSnapshotException(id, e); }
    }

    /// <summary>Moves an unreadable record out of the way, so it no longer blocks new backups or clean-up.</summary>
    public void SetAside(string id)
    {
        // Another drive's records can't be read with this one's key, but there is nothing wrong with them.
        if (!IsStillThere()) throw new IOException("Another backup drive is connected now.");
        File.Move(PathOf(id), PathOf(id) + ".damaged", overwrite: true);
    }

    private string Unfinished => Path.Combine(Folder, "unfinished");

    /// <summary>True when the last backup didn't end properly, so its newest pieces may be half-written.</summary>
    public bool WasInterrupted => File.Exists(Unfinished);

    /// <summary>Leaves a mark on the drive that stays if the backup is cut short.</summary>
    public void BeginWriting()
    {
        if (!IsStillThere()) throw new IOException("Another backup drive is connected now.");
        if (Objects.Packs.HasAny) _version = FormatVersion;
        // Backups made by the first version have only one of these, and either may have gone bad since.
        WriteInfo();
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

    internal static bool IsId(string id) =>
        DateTime.TryParseExact(id.Split('~')[0], IdFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        && (!id.Contains('~') || (PcOf(id).Length > 0 && PcOf(id).All(IsPcCharacter)));
}
