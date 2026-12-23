using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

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
    private const byte Raw = 0;
    private const byte Brotli = 1;
    private readonly List<string> _unflushed = [];

    public virtual string Put(ReadOnlySpan<byte> piece)
    {
        if (piece.Length > MaxPieceBytes) throw new ArgumentException("Piece is larger than 64 MB.", nameof(piece));

        var hash = Convert.ToHexStringLower(SHA256.HashData(piece));
        var path = PathOf(hash);
        if (File.Exists(path)) return hash;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var buffer = ArrayPool<byte>.Shared.Rent(piece.Length + 1);
        try
        {
            // Compression only wins if the result fits in less room than the original.
            var room = Math.Max(0, piece.Length - 1);
            int length;
            if (BrotliEncoder.TryCompress(piece, buffer.AsSpan(1, room), out var written, quality: 1, window: 22))
            {
                buffer[0] = Brotli;
                length = written + 1;
            }
            else
            {
                buffer[0] = Raw;
                piece.CopyTo(buffer.AsSpan(1));
                length = piece.Length + 1;
            }

            var temporary = path + ".tmp";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 0))
            {
                file.Write(buffer, 0, length);
            }
            File.Move(temporary, path, overwrite: true);
            _unflushed.Add(path);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return hash;
    }

    /// <summary>Makes sure everything written so far has really reached the drive.</summary>
    public void Flush()
    {
        if (_unflushed.Count == 0) return;
        if (!TryFlushWholeDrive())
        {
            foreach (var path in _unflushed)
            {
                if (!File.Exists(path)) continue;
                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Write);
                RandomAccess.FlushToDisk(file);
            }
        }
        _unflushed.Clear();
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

        var piece = Unpack(stored);
        if (piece is null || Convert.ToHexStringLower(SHA256.HashData(piece)) != hash) throw new DamagedPieceException(hash);
        return piece;
    }

    public bool Exists(string hash) => File.Exists(PathOf(hash));

    public long SizeOf(string hash) => new FileInfo(PathOf(hash)).Length;

    public IEnumerable<string> List()
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root)
            .SelectMany(Directory.EnumerateFiles)
            .Where(file => IsHash(Path.GetFileName(file)) && Path.GetFileName(file)[..2] == Path.GetFileName(Path.GetDirectoryName(file)))
            .Select(file => Path.GetFileName(file));
    }

    public void Delete(string hash) => File.Delete(PathOf(hash));

    private static byte[]? Unpack(byte[] stored)
    {
        if (stored.Length == 0) return null;
        if (stored[0] == Raw) return stored[1..];
        if (stored[0] != Brotli) return null;
        try
        {
            using var input = new BrotliStream(new MemoryStream(stored, 1, stored.Length - 1), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[81_920];
            for (int read; (read = input.Read(chunk)) > 0;)
            {
                if (output.Length + read > MaxPieceBytes) return null;
                output.Write(chunk, 0, read);
            }
            return output.ToArray();
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException) { return null; }
    }

    private string PathOf(string hash) => IsHash(hash)
        ? Path.Combine(root, hash[..2], hash)
        : throw new ArgumentException("Not a piece name.", nameof(hash));

    private static bool IsHash(string name) => name.Length == 64 && name.All(char.IsAsciiHexDigitLower);
}
