using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Rewind.Core.Storage;

/// <summary>The name a piece has on the drive: 32 bytes, encrypted in an encrypted backup.</summary>
internal readonly record struct PieceName(UInt128 High, UInt128 Low)
{
    public const int Size = 32;
    public static PieceName Of(ReadOnlySpan<byte> bytes) => new(BinaryPrimitives.ReadUInt128BigEndian(bytes), BinaryPrimitives.ReadUInt128BigEndian(bytes[16..]));
    public static PieceName Parse(string hex) => Of(Convert.FromHexString(hex));
    public void WriteTo(Span<byte> bytes)
    {
        BinaryPrimitives.WriteUInt128BigEndian(bytes, High);
        BinaryPrimitives.WriteUInt128BigEndian(bytes[16..], Low);
    }
    public override string ToString()
    {
        Span<byte> bytes = stackalloc byte[Size];
        WriteTo(bytes);
        return Convert.ToHexStringLower(bytes);
    }
}

/// <summary>Where a piece's stored bytes are inside a pack.</summary>
internal readonly record struct Place(long Offset, int Length);

/// <summary>
/// Many small pieces in one file, because a hard disk needs about as long for a tiny file as for half a megabyte.
/// The file is: a start mark, then for each piece a mark, its name, its length and its stored bytes, then an index with a checksum.
/// If the index is damaged, it is made again from the pieces themselves.
/// </summary>
internal sealed class PackFile
{
    public const string Extension = ".pack";
    public const int MostInRecord = 256 * 1024, FullAt = 64 << 20, RecordHead = 4 + PieceName.Size + 4;
    private const int IndexEntry = PieceName.Size + 8 + 4, Tail = 8 + 32 + 8;
    private const uint RecordMark = 0x43505752, IndexMark = 0x58495752; // "RWPC" and "RWIX"
    private static ReadOnlySpan<byte> StartMark => "RWPACK01"u8;
    private static ReadOnlySpan<byte> EndMark => "RWPACKED"u8;

    public required string Path { get; init; }
    public required long Size { get; init; }
    public required IReadOnlyDictionary<PieceName, Place> Pieces { get; init; }
    /// <summary>False when some of its pieces may be missing from the list. Such a pack is only read, never cleaned up.</summary>
    public required bool IsWhole { get; init; }

    public static SafeFileHandle OpenToRead(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);

    /// <summary>Reads what a pack holds. Null when it isn't a pack at all.</summary>
    public static PackFile? Open(string path)
    {
        using var file = OpenToRead(path);
        var size = RandomAccess.GetLength(file);
        Span<byte> start = stackalloc byte[8];
        if (!TryRead(file, start, 0) || !start.SequenceEqual(StartMark)) return null;
        if (ReadIndex(file, size) is { } index) return new PackFile { Path = path, Size = size, Pieces = index, IsWhole = true };
        var (found, isWhole) = Scan(file, size);
        return new PackFile { Path = path, Size = size, Pieces = found, IsWhole = isWhole };
    }

    private static bool TryRead(SafeFileHandle file, Span<byte> into, long at)
    {
        while (into.Length > 0)
        {
            var read = RandomAccess.Read(file, into, at);
            if (read == 0) return false;
            into = into[read..];
            at += read;
        }
        return true;
    }

    /// <summary>The stored bytes of a piece. Null when the file ends too early.</summary>
    public static byte[]? Read(SafeFileHandle file, Place place)
    {
        var bytes = new byte[place.Length];
        return TryRead(file, bytes, place.Offset) ? bytes : null;
    }

    private static Dictionary<PieceName, Place>? ReadIndex(SafeFileHandle file, long size)
    {
        if (size < StartMark.Length + 8 + Tail) return null;
        var tail = new byte[Tail];
        if (!TryRead(file, tail, size - Tail) || !tail.AsSpan(40).SequenceEqual(EndMark)) return null;
        var at = BinaryPrimitives.ReadInt64LittleEndian(tail);
        var length = size - Tail - at;
        if (at < StartMark.Length || length is < 8 or > 256 << 20) return null;
        var bytes = new byte[length];
        if (!TryRead(file, bytes, at) || !SHA256.HashData(bytes).AsSpan().SequenceEqual(tail.AsSpan(8, 32))) return null;
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != IndexMark || count < 0 || length != 8 + (long)count * IndexEntry) return null;
        var pieces = new Dictionary<PieceName, Place>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = bytes.AsSpan(8 + i * IndexEntry, IndexEntry);
            var place = new Place(BinaryPrimitives.ReadInt64LittleEndian(entry[PieceName.Size..]), BinaryPrimitives.ReadInt32LittleEndian(entry[(PieceName.Size + 8)..]));
            // The checksum isn't a secret, so the numbers still aren't trusted.
            if (place.Offset < StartMark.Length || place.Length is < 0 or > MostInRecord || place.Offset + place.Length > at) return null;
            pieces[PieceName.Of(entry)] = place;
        }
        return pieces;
    }

    /// <summary>Goes through the pieces one by one. Whatever is found is still checked against its name when it is read.</summary>
    private static (Dictionary<PieceName, Place> Found, bool IsWhole) Scan(SafeFileHandle file, long size)
    {
        var found = new Dictionary<PieceName, Place>();
        var head = new byte[RecordHead];
        var hasGaps = false;
        for (long at = StartMark.Length; at + 4 <= size;)
        {
            var isRecord = TryRead(file, head, at) && BinaryPrimitives.ReadUInt32LittleEndian(head) == RecordMark;
            var length = isRecord ? BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4 + PieceName.Size)) : 0;
            if (isRecord && length is >= 0 and <= MostInRecord && at + RecordHead + length <= size)
            {
                found[PieceName.Of(head.AsSpan(4))] = new Place(at + RecordHead, length);
                at += RecordHead + length;
                continue;
            }
            if (!hasGaps && TryRead(file, head.AsSpan(0, 4), at) && BinaryPrimitives.ReadUInt32LittleEndian(head) == IndexMark) return (found, true);
            hasGaps = true;
            at = NextMark(file, at + 1, size);
        }
        return (found, false);
    }

    private static long NextMark(SafeFileHandle file, long at, long size)
    {
        var chunk = new byte[1 << 16];
        Span<byte> mark = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(mark, RecordMark);
        while (at + 4 <= size)
        {
            var part = chunk.AsSpan(0, (int)Math.Min(chunk.Length, size - at));
            if (!TryRead(file, part, at)) return size;
            if (part.IndexOf(mark) is >= 0 and var here) return at + here;
            at += Math.Max(1, part.Length - 3);
        }
        return size;
    }

    /// <summary>
    /// Writes one pack. Every write can be tried again after it failed, at the same place in the file, so a full drive
    /// loses nothing that was accepted before. The file gets its real name only once all of it has reached the drive.
    /// </summary>
    public sealed class Writer : IDisposable
    {
        private readonly string _path, _temporary;
        private readonly SafeFileHandle _file;
        private readonly byte[] _waiting;
        private readonly long _fullAt;
        private readonly Dictionary<PieceName, Place> _pieces = [];
        private readonly Action<string>? _step;
        private int _waitingBytes;
        private long _written, _size;
        private bool _isComplete;

        public Writer(string folder, Action<string>? step, int fullAt = FullAt, int waiting = 4 << 20)
        {
            (_step, _fullAt, _waiting) = (step, fullAt, new byte[Math.Max(waiting, StartMark.Length + RecordHead + MostInRecord)]);
            Directory.CreateDirectory(folder);
            _path = System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + Extension);
            _temporary = _path + ".tmp";
            _file = File.OpenHandle(_temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
            StartMark.CopyTo(_waiting);
            _waitingBytes = StartMark.Length;
        }

        public bool IsFull => _written + _waitingBytes >= _fullAt;
        public IReadOnlyDictionary<PieceName, Place> Pieces => _pieces;

        public void Add(PieceName name, ReadOnlySpan<byte> stored)
        {
            var needed = RecordHead + stored.Length;
            // If this fails, the new piece wasn't accepted and the earlier ones are still waiting.
            if (_waitingBytes + needed > _waiting.Length) WriteWaiting();
            var room = _waiting.AsSpan(_waitingBytes, needed);
            BinaryPrimitives.WriteUInt32LittleEndian(room, RecordMark);
            name.WriteTo(room[4..]);
            BinaryPrimitives.WriteInt32LittleEndian(room[(4 + PieceName.Size)..], stored.Length);
            stored.CopyTo(room[RecordHead..]);
            _pieces[name] = new Place(_written + _waitingBytes + RecordHead, stored.Length);
            _waitingBytes += needed;
        }

        private void WriteWaiting()
        {
            _step?.Invoke("write");
            RandomAccess.Write(_file, _waiting.AsSpan(0, _waitingBytes), _written);
            _written += _waitingBytes;
            _waitingBytes = 0;
        }

        /// <summary>A piece that isn't in a finished pack yet.</summary>
        public byte[]? Read(PieceName name)
        {
            if (!_pieces.TryGetValue(name, out var place)) return null;
            return place.Offset >= _written ? _waiting.AsSpan((int)(place.Offset - _written), place.Length).ToArray() : PackFile.Read(_file, place);
        }

        /// <summary>Completes the pack. Safe to call again when it failed.</summary>
        public PackFile Finish()
        {
            if (!_isComplete)
            {
                if (_waitingBytes > 0) WriteWaiting();
                var end = new byte[8 + _pieces.Count * IndexEntry + Tail];
                var index = end.AsSpan(0, end.Length - Tail);
                BinaryPrimitives.WriteUInt32LittleEndian(index, IndexMark);
                BinaryPrimitives.WriteInt32LittleEndian(index[4..], _pieces.Count);
                var at = 8;
                foreach (var (name, place) in _pieces)
                {
                    name.WriteTo(index[at..]);
                    BinaryPrimitives.WriteInt64LittleEndian(index[(at + PieceName.Size)..], place.Offset);
                    BinaryPrimitives.WriteInt32LittleEndian(index[(at + PieceName.Size + 8)..], place.Length);
                    at += IndexEntry;
                }
                var tail = end.AsSpan(index.Length);
                BinaryPrimitives.WriteInt64LittleEndian(tail, _written);
                SHA256.HashData(index, tail[8..]);
                EndMark.CopyTo(tail[40..]);
                _step?.Invoke("index");
                RandomAccess.Write(_file, end, _written);
                _step?.Invoke("flush");
                RandomAccess.FlushToDisk(_file);
                _size = _written + end.Length;
                _isComplete = true;
                _file.Dispose();
            }
            _step?.Invoke("rename");
            if (!File.Exists(_path)) File.Move(_temporary, _path);
            return new PackFile { Path = _path, Size = _size, Pieces = _pieces, IsWhole = true };
        }

        /// <summary>Throws away a pack that wasn't finished.</summary>
        public void Dispose()
        {
            _file.Dispose();
            // On a drive that is gone, the next backup clears it away.
            try { File.Delete(_temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
