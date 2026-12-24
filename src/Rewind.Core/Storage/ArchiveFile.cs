using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rewind.Core.Storage;

public sealed class NotAnArchiveException(Exception? inner = null, string? message = null)
    : Exception(message ?? "This isn't a Rewind backup file, or it is damaged.", inner);
public sealed class ArchiveInUseException(Exception inner) : IOException("This .rewind file is open somewhere else. Close it there and try again.", inner);

/// <summary>
/// Backups and their history in one .rewind file: a header, two commit slots, a copy of the header, then pieces, backup records and an index.
/// Writing only touches space that the last commit doesn't use, so stopping at any moment leaves that commit whole.
/// </summary>
public sealed class ArchiveFile : IBackupSource, IDisposable
{
    public const string Extension = ".rewind";
    /// <summary>1 was only ever used while building this, and had one header.</summary>
    public const int FormatVersion = 2;
    /// <summary>Just under the largest file FAT32 can hold.</summary>
    public const long Fat32PartBytes = 4_000_000_000;

    private const int Block = 4096;
    // The header is kept twice: without it, not even the password could open the file.
    private const long FirstSlot = Block, HeaderCopy = 3 * Block, DataStart = 4 * Block;
    private const int SlotBytes = 96, MostRecordBytes = 1 << 30;
    private const string IndexLabel = "index";
    private static readonly byte[] Magic = "REWIND\x1A\n"u8.ToArray();

    private sealed record Header(Guid Id, int FormatVersion, long PartBytes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KeyInfo? Lock = null);

    private readonly record struct Extent(long Offset, int Length)
    {
        public long End => Offset + Length;
    }

    private readonly record struct Slot(long Generation, Extent Index, byte[] Check);

    private readonly PartedFile _file;
    private readonly bool _writable;
    private readonly Lock _gate = new();
    private Dictionary<string, Extent> _pieces = [];
    private Dictionary<string, Extent> _snapshots = [];
    private HashSet<string> _incomplete = [];
    private Slot _current;
    private bool _isLoaded;
    private BackupKey? _key;

    // Space nothing in the last commit uses, by size. Anything after _end is free too.
    private readonly SortedSet<(long Length, long Offset)> _gaps = [];
    private long _end = DataStart;

    private ArchiveFile(string path, PartedFile file, Header header, bool writable)
    {
        (Path, _file, _writable) = (path, file, writable);
        (Id, KeyInfo) = (header.Id, header.Lock);
        _file.PartBytes = header.PartBytes;
    }

    public string Path { get; }
    public Guid Id { get; }
    public KeyInfo? KeyInfo { get; }
    public bool IsEncrypted => KeyInfo is not null;
    public bool IsLocked => IsEncrypted && _key is null;
    public bool IsReachable => File.Exists(Path);

    /// <summary>True for "x.rewind" and its parts, such as "x.rewind.002".</summary>
    public static bool IsName(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        if (name.Length > 4 && name[^4] == '.' && name[^3..].All(char.IsAsciiDigit)) name = name[..^4];
        return name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="partBytes">Longest part, or 0 to keep it in one piece.</param>
    public static ArchiveFile Create(string path, KeyInfo? lockWith = null, BackupKey? key = null, long partBytes = 0)
    {
        if (partBytes is not 0 and < DataStart) throw new ArgumentOutOfRangeException(nameof(partBytes));
        var header = new Header(Guid.NewGuid(), FormatVersion, partBytes, lockWith);
        // A leftover second part from a deleted file would otherwise be taken for part of this one.
        if (partBytes > 0 && File.Exists(PartedFile.NameOfPart(path, 1)))
            throw new IOException("Parts of another .rewind file with this name are in the way. Choose another name.");
        var file = new PartedFile(path, writable: true, create: true);
        var archive = new ArchiveFile(path, file, header, writable: true) { _key = key, _isLoaded = true };
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(header);
            var block = new byte[Block];
            Magic.CopyTo(block, 0);
            BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(8), json.Length);
            json.CopyTo(block, 12);
            SHA256.HashData(block.AsSpan(0, Block - 32), block.AsSpan(Block - 32));
            file.Write(0, block);
            file.Write(HeaderCopy, block);
            archive.Commit();
            return archive;
        }
        catch
        {
            archive.Dispose();
            File.Delete(path);
            throw;
        }
    }

    /// <summary>An encrypted file must be unlocked before it can be used.</summary>
    public static ArchiveFile Open(string path, bool writable = false)
    {
        PartedFile file;
        try { file = new PartedFile(path, writable); }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33) { throw new ArchiveInUseException(e); }
        try
        {
            var archive = new ArchiveFile(path, file, ReadHeader(file, repair: writable), writable);
            if (!archive.IsEncrypted) archive.LoadIndex();
            return archive;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static Header ReadHeader(PartedFile file, bool repair)
    {
        Header? Try(long at, out byte[] block)
        {
            block = [];
            try { return ReadHeader(file, at, out block); }
            catch (Exception e) when (e is NotAnArchiveException or IOException) { return null; }
        }
        // Both copies are looked at, so a bad one is mended while the other is still good.
        var (first, second) = (Try(0, out var block1), Try(HeaderCopy, out var block2));
        if (repair && first is null != second is null) file.Write(first is null ? 0 : HeaderCopy, first is null ? block2 : block1);
        return first ?? second ?? throw new NotAnArchiveException();
    }

    private static Header ReadHeader(PartedFile file, long at, out byte[] block)
    {
        block = new byte[Block];
        if (file.Read(at, block) < Block || !block.AsSpan(0, Magic.Length).SequenceEqual(Magic)
            || !SHA256.HashData(block.AsSpan(0, Block - 32)).AsSpan().SequenceEqual(block.AsSpan(Block - 32))) throw new NotAnArchiveException();
        var length = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(8));
        if (length is <= 0 or > Block - 44) throw new NotAnArchiveException();
        Header header;
        try { header = JsonSerializer.Deserialize<Header>(block.AsSpan(12, length)) ?? throw new NotAnArchiveException(); }
        catch (JsonException e) { throw new NotAnArchiveException(e); }
        if (header.FormatVersion > FormatVersion) throw new NewerFormatException();
        if (header.FormatVersion < FormatVersion) throw new NotAnArchiveException();
        return header.PartBytes is 0 or >= DataStart ? header : throw new NotAnArchiveException();
    }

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
        LoadIndex();
    }

    // ---- Reading

    public IReadOnlyList<string> ListIds()
    {
        CheckLoaded();
        return [.. _snapshots.Keys.OrderDescending(StringComparer.Ordinal)];
    }

    public Snapshot Load(string id)
    {
        CheckLoaded();
        if (!_snapshots.TryGetValue(id, out var place)) throw new ArgumentException("Not a backup name.", nameof(id));
        try { return Repository.Unpack(new MemoryStream(ReadExactly(place)), id, _key); }
        catch (Exception e) when (e is JsonException or InvalidDataException) { throw new DamagedSnapshotException(id, e); }
    }

    public bool Exists(string hash)
    {
        CheckLoaded();
        lock (_gate) return _pieces.ContainsKey(hash);
    }

    public byte[] Get(string hash)
    {
        CheckLoaded();
        Extent place;
        lock (_gate) if (!_pieces.TryGetValue(hash, out place)) throw new DamagedPieceException(hash);
        byte[] stored;
        try { stored = ReadExactly(place); }
        catch (InvalidDataException) { throw new DamagedPieceException(hash); }
        return PieceCodec.Unpack(stored, hash, _key) ?? throw new DamagedPieceException(hash);
    }

    /// <summary>The open file is itself the lock.</summary>
    public IDisposable Lock() => new Nothing();

    private sealed class Nothing : IDisposable { public void Dispose() { } }

    private void CheckLoaded()
    {
        if (!_isLoaded) throw new LockedBackupException();
    }

    private byte[] ReadExactly(Extent place)
    {
        var bytes = new byte[place.Length];
        if (_file.Read(place.Offset, bytes) < bytes.Length) throw new InvalidDataException("The file ends too early.");
        return bytes;
    }

    // ---- Writing

    /// <summary>Stores a piece unless it is already here. Several may be stored at once.</summary>
    public void Put(string hash, ReadOnlySpan<byte> piece)
    {
        CheckWritable();
        if (Exists(hash)) return;
        PieceCodec.Pack(piece, hash, _key, stored =>
        {
            Extent place;
            lock (_gate) place = Allocate(stored.Length);
            _file.Write(place.Offset, stored);
            // Two workers may bring the same piece. The second copy is simply forgotten, and its space reused.
            lock (_gate) _pieces.TryAdd(hash, place);
        });
    }

    /// <summary>Backups with pieces that couldn't be read when they were added. Later saves try to fill the holes.</summary>
    public IReadOnlySet<string> Incomplete => _incomplete;

    public void MarkIncomplete(string id, bool isIncomplete)
    {
        CheckWritable();
        if (isIncomplete) _incomplete.Add(id);
        else _incomplete.Remove(id);
    }

    public void Save(Snapshot snapshot)
    {
        CheckWritable();
        if (!Repository.IsId(snapshot.Id)) throw new ArgumentException("Not a backup name.", nameof(snapshot));
        _snapshots[snapshot.Id] = Store(Repository.Pack(snapshot, _key));
    }

    /// <summary>Forgets backups and pieces. Their space is used again after the next commit.</summary>
    public void Keep(IReadOnlySet<string> ids, IReadOnlySet<string> pieces)
    {
        CheckWritable();
        _snapshots = _snapshots.Where(item => ids.Contains(item.Key)).ToDictionary();
        _pieces = _pieces.Where(item => pieces.Contains(item.Key)).ToDictionary();
    }

    /// <summary>Makes everything so far permanent, all at once.</summary>
    public void Commit()
    {
        CheckWritable();
        var index = PackIndex();
        var place = Store(_key is null ? index : _key.Seal(index, IndexLabel));
        _file.Flush();

        var next = new Slot(_current.Generation + 1, place, _key is null ? SHA256.HashData(index) : new byte[32]);
        var slot = new byte[SlotBytes];
        Magic.CopyTo(slot, 0);
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(8), next.Generation);
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(16), place.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(24), place.Length);
        next.Check.CopyTo(slot, 32);
        SHA256.HashData(slot.AsSpan(0, 64), slot.AsSpan(64));
        // The other slot still describes the last commit until this one is safely written.
        _file.Write(FirstSlot + next.Generation % 2 * Block, slot);
        _file.Flush();
        _current = next;
        FindGaps();
    }

    /// <summary>Gives unused space at the end back to the drive.</summary>
    public void Trim()
    {
        CheckWritable();
        _file.CutTo(_end);
    }

    /// <summary>Forgets everything since the last commit and gives its space back, after a save that failed.</summary>
    public void GoBack()
    {
        CheckWritable();
        LoadIndex();
        Trim();
    }

    /// <summary>Room inside the file that can be filled without making it longer.</summary>
    public long FreeInside => _gaps.Sum(gap => gap.Length);

    private void CheckWritable()
    {
        CheckLoaded();
        if (!_writable) throw new InvalidOperationException("This file was opened for reading only.");
    }

    private Extent Store(byte[] bytes)
    {
        Extent place;
        lock (_gate) place = Allocate(bytes.Length);
        _file.Write(place.Offset, bytes);
        return place;
    }

    private Extent Allocate(int length)
    {
        // The smallest gap that is big enough leaves the large ones for large pieces.
        var gap = _gaps.GetViewBetween((length, 0), (long.MaxValue, long.MaxValue)).Min;
        if (gap.Length < length)
        {
            var atEnd = new Extent(_end, length);
            _end += length;
            return atEnd;
        }
        _gaps.Remove(gap);
        if (gap.Length > length) _gaps.Add((gap.Length - length, gap.Offset + length));
        return new Extent(gap.Offset, length);
    }

    private void FindGaps()
    {
        _gaps.Clear();
        _end = DataStart;
        foreach (var used in _pieces.Values.Concat(_snapshots.Values).Append(_current.Index).OrderBy(place => place.Offset))
        {
            if (used.Offset > _end) _gaps.Add((used.Offset - _end, _end));
            _end = Math.Max(_end, used.End);
        }
    }

    // ---- The index

    private byte[] PackIndex()
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory, Encoding.UTF8);
        writer.Write(_snapshots.Count);
        foreach (var (id, place) in _snapshots)
        {
            writer.Write(id);
            writer.Write(_incomplete.Contains(id));
            writer.Write(place.Offset);
            writer.Write(place.Length);
        }
        writer.Write(_pieces.Count);
        foreach (var (hash, place) in _pieces)
        {
            writer.Write(Convert.FromHexString(hash));
            writer.Write(place.Offset);
            writer.Write(place.Length);
        }
        writer.Flush();
        return memory.ToArray();
    }

    private void LoadIndex()
    {
        var slots = new[] { ReadSlot(0), ReadSlot(1) }.OfType<Slot>().OrderByDescending(slot => slot.Generation).ToList();
        foreach (var slot in slots)
        {
            try
            {
                var stored = ReadExactly(slot.Index);
                var index = _key is null ? stored : _key.Open(stored, IndexLabel);
                if (index is null || (_key is null && !SHA256.HashData(index).AsSpan().SequenceEqual(slot.Check))) throw new InvalidDataException("The index is damaged.");
                UnpackIndex(index);
                // Adding to a file with a piece missing would make new backups that can't be restored. Reading what is left is fine.
                if (_writable && !_file.Holds(_pieces.Values.Concat(_snapshots.Values).Select(place => (place.Offset, place.Length))))
                    throw new NotAnArchiveException(null, _file.PartBytes == 0 ? "The end of this file is missing, so Rewind won't add to it. Save to a new file instead."
                        : MissingPart());
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException or ArgumentException or FormatException)
            {
                // The older index may point at space that has been used again. Every piece is checked when it is read, so
                // it is good enough to rescue files with, but not to build on.
                if (_writable) break;
                continue;
            }
            _current = slot;
            _isLoaded = true;
            if (_writable) FindGaps();
            return;
        }
        throw new NotAnArchiveException(null, _file.PartBytes == 0 ? null : MissingPart());
        string MissingPart() =>
            $"Part of this backup is missing or damaged. Keep all its parts together in one folder: {System.IO.Path.GetFileName(Path)}, {System.IO.Path.GetFileName(Path)}.002 and so on.";
    }

    private Slot? ReadSlot(int number)
    {
        var slot = new byte[SlotBytes];
        if (_file.Read(FirstSlot + number * Block, slot) < SlotBytes || !slot.AsSpan(0, Magic.Length).SequenceEqual(Magic)
            || !SHA256.HashData(slot.AsSpan(0, 64)).AsSpan().SequenceEqual(slot.AsSpan(64))) return null;
        var offset = BinaryPrimitives.ReadInt64LittleEndian(slot.AsSpan(16));
        var length = BinaryPrimitives.ReadInt64LittleEndian(slot.AsSpan(24));
        return IsSensible(offset, length, MostRecordBytes)
            ? new Slot(BinaryPrimitives.ReadInt64LittleEndian(slot.AsSpan(8)), new Extent(offset, (int)length), slot[32..64]) : null;
    }

    private void UnpackIndex(byte[] index)
    {
        using var reader = new BinaryReader(new MemoryStream(index), Encoding.UTF8);
        Extent Place(int most)
        {
            var (offset, length) = (reader.ReadInt64(), reader.ReadInt32());
            return IsSensible(offset, length, most) ? new Extent(offset, length) : throw new InvalidDataException("The index is damaged.");
        }
        var snapshots = new Dictionary<string, Extent>();
        var incomplete = new HashSet<string>();
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var id = reader.ReadString();
            if (!Repository.IsId(id)) throw new InvalidDataException("The index is damaged.");
            if (reader.ReadBoolean()) incomplete.Add(id);
            snapshots.Add(id, Place(MostRecordBytes));
        }
        var pieces = new Dictionary<string, Extent>();
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var hash = reader.ReadBytes(32);
            if (hash.Length < 32) throw new EndOfStreamException();
            pieces.Add(Convert.ToHexStringLower(hash), Place(PieceCodec.MostStored));
        }
        (_snapshots, _pieces, _incomplete) = (snapshots, pieces, incomplete);
    }

    private static bool IsSensible(long offset, long length, int most) => offset >= DataStart && length > 0 && length <= most && offset <= long.MaxValue - length;

    public void Dispose() => _file.Dispose();

    /// <summary>Removes a file with all its parts.</summary>
    public static void Delete(string path)
    {
        for (var part = 1; File.Exists(PartedFile.NameOfPart(path, part)); part++) File.Delete(PartedFile.NameOfPart(path, part));
        File.Delete(path);
    }
}
