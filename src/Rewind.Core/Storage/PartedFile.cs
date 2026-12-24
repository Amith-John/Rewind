using Microsoft.Win32.SafeHandles;

namespace Rewind.Core.Storage;

/// <summary>One long file, kept in several parts on drives that can't hold files over 4 GB. The first part has the plain name.</summary>
internal sealed class PartedFile : IDisposable
{
    private readonly string _path;
    private readonly bool _writable;
    private readonly List<SafeFileHandle> _parts = [];
    private readonly Lock _gate = new();

    /// <param name="create">Fails when the file already exists.</param>
    public PartedFile(string path, bool writable, bool create = false)
    {
        (_path, _writable) = (path, writable);
        _parts.Add(Open(path, create ? FileMode.CreateNew : FileMode.Open));
    }

    /// <summary>Longest length of a part, or 0 for a file in one piece. Known once the header has been read.</summary>
    public long PartBytes { get; set; }

    public static string NameOfPart(string path, int index) => index == 0 ? path : $"{path}.{index + 1:000}";

    // Nobody may read while it is being written, because freed space is used again.
    private SafeFileHandle Open(string path, FileMode mode) => File.OpenHandle(path, mode, _writable ? FileAccess.ReadWrite : FileAccess.Read,
        _writable ? FileShare.None : FileShare.Read);

    /// <summary>Fills as much of the buffer as the file holds, and says how much that was.</summary>
    public int Read(long offset, Span<byte> buffer)
    {
        var done = 0;
        while (done < buffer.Length)
        {
            var (part, at, room) = Locate(offset + done);
            var handle = Part(part, forWriting: false);
            if (handle is null) break;
            var read = RandomAccess.Read(handle, buffer.Slice(done, (int)Math.Min(room, buffer.Length - done)), at);
            if (read == 0) break;
            done += read;
        }
        return done;
    }

    public void Write(long offset, ReadOnlySpan<byte> bytes)
    {
        for (var done = 0; done < bytes.Length;)
        {
            var (part, at, room) = Locate(offset + done);
            var count = (int)Math.Min(room, bytes.Length - done);
            RandomAccess.Write(Part(part, forWriting: true)!, bytes.Slice(done, count), at);
            done += count;
        }
    }

    public void Flush()
    {
        lock (_gate) foreach (var part in _parts) RandomAccess.FlushToDisk(part);
    }

    /// <summary>Whether every place given lies inside the parts that are here.</summary>
    public bool Holds(IEnumerable<(long Offset, int Length)> places)
    {
        var ends = new Dictionary<int, long>();
        foreach (var (offset, length) in places)
        {
            for (long done = 0; done < length;)
            {
                var (part, at, room) = Locate(offset + done);
                var count = Math.Min(room, length - done);
                ends[part] = Math.Max(ends.GetValueOrDefault(part), at + count);
                done += count;
            }
        }
        for (var part = 0; ends.Count > 0; part++)
        {
            if (Part(part, forWriting: false) is not { } handle) return false;
            if (ends.Remove(part, out var end) && RandomAccess.GetLength(handle) < end) return false;
        }
        return true;
    }

    /// <summary>Gives back the space after the last byte in use.</summary>
    public void CutTo(long length)
    {
        var (part, at, _) = Locate(length);
        lock (_gate)
        {
            for (var index = 0; File.Exists(NameOfPart(_path, index)); index++)
            {
                if (index < part || (index == part && at > 0))
                {
                    if (index == part && Part(index, forWriting: true) is { } last && RandomAccess.GetLength(last) > at) RandomAccess.SetLength(last, at);
                    continue;
                }
                if (index < _parts.Count)
                {
                    foreach (var extra in _parts.Skip(index)) extra.Dispose();
                    _parts.RemoveRange(index, _parts.Count - index);
                }
                File.Delete(NameOfPart(_path, index));
            }
        }
    }

    private (int Part, long At, long Room) Locate(long offset) => PartBytes == 0
        ? (0, offset, long.MaxValue)
        : (checked((int)(offset / PartBytes)), offset % PartBytes, PartBytes - offset % PartBytes);

    private SafeFileHandle? Part(int index, bool forWriting)
    {
        lock (_gate)
        {
            while (_parts.Count <= index)
            {
                var name = NameOfPart(_path, _parts.Count);
                if (!forWriting && !File.Exists(name)) return null;
                _parts.Add(Open(name, forWriting ? FileMode.OpenOrCreate : FileMode.Open));
            }
            return _parts[index];
        }
    }

    public void Dispose()
    {
        foreach (var part in _parts) part.Dispose();
    }
}
