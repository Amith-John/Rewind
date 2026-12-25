using Microsoft.Win32.SafeHandles;

namespace Rewind.Core.Storage;

/// <summary>All packs of a backup folder: finds pieces in them, fills a new one, and cleans up.</summary>
internal sealed class PackShelf(string folder)
{
    /// <summary>Below this, a pack is rewritten for any waste. Otherwise only when more than half of it is waste.</summary>
    private const long CheapToRewrite = 1 << 20;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, PackFile> _packs = new(StringComparer.OrdinalIgnoreCase);
    // The newest copy of each piece, and older copies in case that one is damaged.
    private readonly Dictionary<PieceName, PackFile> _where = [];
    private readonly Dictionary<PieceName, List<PackFile>> _more = [];
    private PackFile.Writer? _writing;
    private bool _looked, _wasAnnounced;

    /// <summary>Called once before the first pack is written, so older versions of Rewind know to keep away.</summary>
    public Action BeforeFirst { get; set; } = () => { };
    /// <summary>For tests: called before each step on the drive.</summary>
    public Action<string>? Step { get; set; }
    /// <summary>For tests: small packs make many of them.</summary>
    public int FullAt { get; set; } = PackFile.FullAt;
    public Func<long> Free { get; set; } = () => long.MaxValue;

    public bool HasAny
    {
        get
        {
            try { return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*" + PackFile.Extension).Any(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Looks at the folder again, because another Rewind may have cleaned up meanwhile.</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            _looked = true;
            var there = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*" + PackFile.Extension).Where(path => path.EndsWith(PackFile.Extension)).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
            foreach (var gone in _packs.Values.Where(pack => !there.Contains(pack.Path)).ToList()) Forget(gone);
            foreach (var path in there.Where(path => !_packs.ContainsKey(path)))
            {
                // One that can't be read now is left alone, and tried again next time.
                try { if (PackFile.Open(path) is { } pack) Remember(pack); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void Remember(PackFile pack)
    {
        _packs[pack.Path] = pack;
        foreach (var name in pack.Pieces.Keys)
        {
            if (_where.TryGetValue(name, out var older))
            {
                if (!_more.TryGetValue(name, out var list)) _more[name] = list = [];
                list.Add(older);
            }
            _where[name] = pack;
        }
    }

    private void Forget(PackFile pack)
    {
        _packs.Remove(pack.Path);
        foreach (var name in pack.Pieces.Keys)
        {
            _more.TryGetValue(name, out var others);
            others?.Remove(pack);
            if (_where.GetValueOrDefault(name) == pack)
            {
                if (others is { Count: > 0 })
                {
                    _where[name] = others[^1];
                    others.RemoveAt(others.Count - 1);
                }
                else _where.Remove(name);
            }
            if (others is { Count: 0 }) _more.Remove(name);
        }
    }

    private void LookOnce()
    {
        if (!_looked) Refresh();
    }

    public bool Has(PieceName name)
    {
        lock (_gate)
        {
            LookOnce();
            return _writing?.Pieces.ContainsKey(name) == true || _where.ContainsKey(name);
        }
    }

    public bool IsWaiting(PieceName name)
    {
        lock (_gate) return _writing?.Pieces.ContainsKey(name) == true;
    }

    public int? LengthOf(PieceName name)
    {
        lock (_gate)
        {
            LookOnce();
            return _writing?.Pieces.TryGetValue(name, out var place) == true ? place.Length : _where.TryGetValue(name, out var pack) ? pack.Pieces[name].Length : null;
        }
    }

    public List<PieceName> Names()
    {
        lock (_gate)
        {
            Refresh();
            return [.. _where.Keys.Concat(_writing?.Pieces.Keys.Where(name => !_where.ContainsKey(name)) ?? [])];
        }
    }

    /// <summary>Puts a piece in the pack being filled.</summary>
    /// <param name="again">Store it even if an earlier pack has it, because that copy isn't trusted.</param>
    /// <returns>The path of a pack that this one filled up, or null.</returns>
    public string? Add(PieceName name, ReadOnlySpan<byte> stored, bool again)
    {
        lock (_gate)
        {
            LookOnce();
            if (_writing?.Pieces.ContainsKey(name) == true || (!again && _where.ContainsKey(name))) return null;
            // First, so that a full drive meets a piece that hasn't been accepted yet.
            var finished = _writing?.IsFull == true ? FinishWriting() : null;
            (_writing ??= NewWriter()).Add(name, stored);
            return finished;
        }
    }

    private PackFile.Writer NewWriter()
    {
        if (!_wasAnnounced) BeforeFirst();
        _wasAnnounced = true;
        return new PackFile.Writer(folder, Step, FullAt, Math.Min(FullAt, 4 << 20));
    }

    /// <summary>Completes the pack being filled, if any. Until then its pieces don't count as saved.</summary>
    public string? FinishWriting()
    {
        lock (_gate)
        {
            if (_writing is null) return null;
            var pack = _writing.Finish();
            _writing = null;
            Remember(pack);
            return pack.Path;
        }
    }

    public void Abandon()
    {
        lock (_gate)
        {
            _writing?.Dispose();
            _writing = null;
        }
    }

    public void RemoveTemporary()
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*" + PackFile.Extension + ".tmp").ToList()) File.Delete(file);
    }

    /// <summary>The first copy that passes the check. Null when there is none.</summary>
    public byte[]? Read(PieceName name, Func<byte[], byte[]?> check)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            List<PackFile> copies = [];
            lock (_gate)
            {
                if (attempt == 0) LookOnce();
                else Refresh();
                if (_writing?.Read(name) is { } waiting && check(waiting) is { } fresh) return fresh;
                if (_where.TryGetValue(name, out var pack)) copies = [pack, .. _more.GetValueOrDefault(name) ?? []];
            }
            Exception? trouble = null;
            foreach (var pack in copies)
            {
                try { if (_reader.Read(pack.Path, pack.Pieces[name]) is { } stored && check(stored) is { } piece) return piece; }
                // Cleaned up by another Rewind. Its pieces are in a newer pack.
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { trouble = e; }
            }
            if (trouble is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(trouble);
        }
        return null;
    }

    private readonly Reader _reader = new();

    /// <summary>Closes the pack that was read last.</summary>
    public void LetGo() => _reader.Close();

    /// <summary>Keeps the last pack open for a moment, because pieces that are read together are usually stored together.
    /// Not for longer, or Windows couldn't eject the drive.</summary>
    private sealed class Reader
    {
        private static readonly TimeSpan Keep = TimeSpan.FromSeconds(2);
        private readonly Lock _gate = new();
        private readonly Timer _timer;
        private SafeFileHandle? _file;
        private string? _path;

        public Reader() => _timer = new Timer(_ => Close());

        public byte[]? Read(string path, Place place)
        {
            lock (_gate)
            {
                if (_path != path)
                {
                    Close();
                    _file = PackFile.OpenToRead(path);
                    _path = path;
                }
                _timer.Change(Keep, Timeout.InfiniteTimeSpan);
                try { return PackFile.Read(_file!, place); }
                catch
                {
                    Close();
                    throw;
                }
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _file?.Dispose();
                (_file, _path) = (null, null);
            }
        }
    }

    private sealed record Judged(PackFile Pack, List<PieceName> Live, long LiveBytes)
    {
        public bool IsWorthIt => Live.Count == 0 || (Live.Count < Pack.Pieces.Count && (LiveBytes < CheapToRewrite || LiveBytes * 2 < Pack.Size));
    }

    /// <summary>What could be cleaned up, with the packs first that give room without needing any.</summary>
    /// <param name="isGood">Checks a newer copy before an older one counts as waste. Null leaves older copies alone.</param>
    private List<Judged> Judge(Func<PieceName, bool> isNeeded, Func<PieceName, bool>? isGood)
    {
        Refresh();
        return [.. _packs.Values.Where(pack => pack.IsWhole).Select(pack =>
        {
            var live = pack.Pieces.Keys.Where(name => isNeeded(name) && (_where[name] == pack || isGood is null || !isGood(name))).ToList();
            return new Judged(pack, live, live.Sum(name => (long)pack.Pieces[name].Length + PackFile.RecordHead));
        }).Where(judged => judged.IsWorthIt).OrderBy(judged => judged.LiveBytes)];
    }

    /// <summary>How much <see cref="Sweep"/> would free, given the room it needs for rewriting.</summary>
    public long Reclaimable(Func<PieceName, bool> isNeeded, long alsoFreed)
    {
        lock (_gate)
        {
            var free = Free();
            long freed = 0;
            foreach (var judged in Judge(isNeeded, null))
                if (HasRoomFor(judged, free < long.MaxValue / 2 ? free + alsoFreed + freed : free)) freed += judged.Pack.Size - judged.LiveBytes;
            return freed;
        }
    }

    private static bool HasRoomFor(Judged judged, long free) => judged.Live.Count == 0 || judged.LiveBytes + (1 << 20) + judged.Live.Count * 64L < free;

    /// <summary>Deletes packs that nobody needs, and rewrites those that are mostly waste. A new pack is safely on the drive before the old one goes.</summary>
    /// <param name="check">Whether stored bytes really are the piece with that name.</param>
    public void Sweep(Func<PieceName, bool> isNeeded, Func<PieceName, byte[], bool> check, CancellationToken cancel)
    {
        lock (_gate)
        {
            bool IsGood(PieceName name)
            {
                try { return _reader.Read(_where[name].Path, _where[name].Pieces[name]) is { } stored && check(name, stored); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            }
            foreach (var judged in Judge(isNeeded, IsGood))
            {
                if (cancel.IsCancellationRequested) return;
                if (HasRoomFor(judged, Free())) Rewrite(judged.Pack, judged.Live, check);
            }
        }
    }

    /// <summary>Takes one piece out of every finished pack.</summary>
    public void Remove(PieceName name, Func<PieceName, byte[], bool> check)
    {
        lock (_gate)
        {
            FinishWriting();
            Refresh();
            foreach (var pack in _packs.Values.Where(pack => pack.Pieces.ContainsKey(name)).ToList())
                Rewrite(pack, [.. pack.Pieces.Keys.Where(other => other != name)], check);
        }
    }

    private void Rewrite(PackFile pack, List<PieceName> live, Func<PieceName, byte[], bool> check)
    {
        if (live.Count > 0)
        {
            using var writer = new PackFile.Writer(folder, Step);
            try
            {
                using var old = PackFile.OpenToRead(pack.Path);
                foreach (var name in live.OrderBy(name => pack.Pieces[name].Offset))
                {
                    // With damage inside, the old pack stays as it is. Someone may still rescue something from it.
                    if (PackFile.Read(old, pack.Pieces[name]) is not { } stored || !check(name, stored)) return;
                    writer.Add(name, stored);
                }
                Remember(writer.Finish());
            }
            // No room after all. The old pack is still there, so nothing is lost.
            catch (IOException e) when ((e.HResult & 0xFFFF) is 112 or 39) { return; }
        }
        Step?.Invoke("delete");
        _reader.Close();
        try { File.Delete(pack.Path); }
        // Someone is reading it. It goes next time.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(pack.Path)) { return; }
        Forget(pack);
    }
}
