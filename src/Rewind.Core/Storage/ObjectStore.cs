namespace Rewind.Core.Storage;

public sealed class DamagedPieceException(string hash)
    : Exception("Part of this backup is damaged or missing.")
{
    public string Hash { get; } = hash;
}

/// <summary>Stores file contents once each, named by the SHA-256 of the contents.</summary>
public class ObjectStore(string root)
{
    public const int MaxPieceBytes = 67_108_864;
    /// <summary>Set for an encrypted backup. Pieces are then encrypted, and their names on the drive too.</summary>
    internal BackupKey? Key { get; init; }

    private List<string> _unflushed = [];
    private const int LargePiece = 1 << 20;
    // Two large pieces written at once would make the drive jump between them.
    private readonly Lock _largeWrite = new();

    /// <summary>Pieces left by a backup that was cut short. They are only trusted after being checked.</summary>
    public HashSet<string> Suspects { get; } = [];

    /// <summary>Whether an existing piece can be reused. Checking here, and not all at once, keeps restarted backups quick.</summary>
    private bool IsUsable(string hash, string path)
    {
        if (!File.Exists(path)) return false;
        lock (Suspects) if (!Suspects.Contains(hash)) return true;
        try { Get(hash); }
        catch (Exception e) when (e is DamagedPieceException or IOException or UnauthorizedAccessException) { return false; }
        lock (Suspects) Suspects.Remove(hash);
        return true;
    }

    public virtual string Put(ReadOnlySpan<byte> piece)
    {
        if (piece.Length > MaxPieceBytes) throw new ArgumentException("Piece is larger than 64 MB.", nameof(piece));

        var hash = PieceCodec.NameOf(piece);
        var path = PathOf(hash);
        if (IsUsable(hash, path)) return hash;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        PieceCodec.Pack(piece, hash, Key, stored =>
        {
            // Several files are stored at once, and two of them may hold the same piece.
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            if (stored.Length > LargePiece) lock (_largeWrite) Write(temporary, stored);
            else Write(temporary, stored);
            try { File.Move(temporary, path, overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(path) && !IsSuspect(hash))
            {
                // Another worker has just stored the same piece.
                File.Delete(temporary);
            }
        });
        lock (Suspects)
        {
            _unflushed.Add(path);
            Suspects.Remove(hash);
        }
        return hash;
    }

    private static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 0);
        file.Write(bytes);
    }

    /// <summary>Makes sure everything written so far has really reached the drive.</summary>
    public void Flush()
    {
        // Taken out first, because a cancelled backup may leave this running while the next one starts.
        var written = Interlocked.Exchange(ref _unflushed, []);
        if (written.Count == 0) return;
        if (!TryFlushWholeDrive())
        {
            foreach (var path in written)
            {
                if (!File.Exists(path)) continue;
                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Write);
                RandomAccess.FlushToDisk(file);
            }
        }
    }

    // Much faster than flushing thousands of small files, but only works on local drives as administrator.
    private bool TryFlushWholeDrive()
    {
        var drive = Path.GetPathRoot(Path.GetFullPath(root));
        if (drive is not { Length: 3 } || drive[1] != ':') return false;
        try
        {
            using var volume = File.OpenHandle($@"\\.\{drive[..2]}", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            RandomAccess.FlushToDisk(volume);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; }
    }

    public byte[] Get(string hash)
    {
        byte[] stored;
        try { stored = File.ReadAllBytes(PathOf(hash)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw new DamagedPieceException(hash); }

        return PieceCodec.Unpack(stored, hash, Key) ?? throw new DamagedPieceException(hash);
    }

    public bool Exists(string hash) => File.Exists(PathOf(hash));

    private bool IsSuspect(string hash)
    {
        lock (Suspects) return Suspects.Contains(hash);
    }

    /// <summary>Removes half-written files left by a backup that was cut short.</summary>
    public void RemoveTemporary()
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateDirectories(root).SelectMany(folder => Directory.EnumerateFiles(folder, "*.tmp")).ToList())
            if (Path.GetFileName(file) is { Length: > 64 } name && IsHash(name[..64])) File.Delete(file);
    }

    public long SizeOf(string hash) => new FileInfo(PathOf(hash)).Length;

    public IEnumerable<string> List()
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root)
            .SelectMany(Directory.EnumerateFiles)
            .Where(file => IsHash(Path.GetFileName(file)) && Path.GetFileName(file)[..2] == Path.GetFileName(Path.GetDirectoryName(file)))
            .Select(file => Path.GetFileName(file))
            .Select(name => Key?.RevealName(name) ?? name);
    }

    public void Delete(string hash) => File.Delete(PathOf(hash));

    private string PathOf(string hash)
    {
        if (!IsHash(hash)) throw new ArgumentException("Not a piece name.", nameof(hash));
        var name = Key?.HideName(hash) ?? hash;
        return Path.Combine(root, name[..2], name);
    }

    internal static bool IsHash(string name) => name.Length == 64 && name.All(char.IsAsciiHexDigitLower);
}
