using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using Rewind.Core.Backup;

namespace Rewind.Core.Service;

/// <summary>Lets the window show and stop a backup that the background app is making. Windows forgets it when that app ends, even after a crash.</summary>
public sealed class BackupNews(string name)
{
    private const int Size = 65_536, Start = 8, Longest = 2000;
    private string NewsName => $@"Local\{name}.News";
    private string StopName => $@"Local\{name}.StopBackup";

    /// <summary>Called by whoever makes the backup. Null when another one is telling already.</summary>
    public Teller? Tell(Action onStop)
    {
        try
        {
            var memory = MemoryMappedFile.CreateNew(NewsName, Size);
            var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName);
            // The window may look and may ask to stop, and that is all.
            LetUser.Do(memory.SafeMemoryMappedFileHandle, LetUser.Read);
            LetUser.Do(stop.SafeWaitHandle, LetUser.Signal | LetUser.Wait);
            stop.Reset();
            return new Teller(memory, stop, onStop);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { return null; }
    }

    /// <summary>The latest from a running backup, or null when there is none.</summary>
    public BackupProgress? Read()
    {
        try
        {
            using var memory = MemoryMappedFile.OpenExisting(NewsName, MemoryMappedFileRights.Read);
            using var view = memory.CreateViewAccessor(0, Size, MemoryMappedFileAccess.Read);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var before = view.ReadInt32(0);
                var length = view.ReadInt32(4);
                if (before % 2 == 0 && length is > 0 and <= Size - Start)
                {
                    var bytes = new byte[length];
                    view.ReadArray(Start, bytes, 0, length);
                    Thread.MemoryBarrier();
                    // An odd or changed number means it was being written meanwhile.
                    if (view.ReadInt32(0) == before) return JsonSerializer.Deserialize<BackupProgress>(bytes);
                }
                Thread.Sleep(1);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    public void AskToStop()
    {
        try
        {
            if (!EventWaitHandleAcl.TryOpenExisting(StopName, System.Security.AccessControl.EventWaitHandleRights.Modify, out var stop)) return;
            using (stop) stop.Set();
        }
        catch (UnauthorizedAccessException) { }
    }

    public sealed class Teller : IDisposable
    {
        private readonly MemoryMappedFile _memory;
        private readonly MemoryMappedViewAccessor _view;
        private readonly EventWaitHandle _stop;
        private readonly RegisteredWaitHandle _wait;
        private readonly Lock _gate = new();
        private BackupPhase? _phase;
        private long _last;
        private int _version;
        private bool _gone;

        internal Teller(MemoryMappedFile memory, EventWaitHandle stop, Action onStop)
        {
            (_memory, _stop) = (memory, stop);
            _view = memory.CreateViewAccessor(0, Size);
            _wait = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => { lock (_gate) if (!_gone) onStop(); }, null, Timeout.Infinite, executeOnlyOnce: true);
        }

        public void Report(BackupProgress progress)
        {
            lock (_gate)
            {
                // A few times a second is enough to look at.
                if (_gone || (progress.Phase == _phase && Stopwatch.GetElapsedTime(_last) < TimeSpan.FromMilliseconds(250))) return;
                (_phase, _last) = (progress.Phase, Stopwatch.GetTimestamp());
                var item = progress.CurrentItem;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(progress with { CurrentItem = item.Length > Longest ? item[..Longest] : item });
                _view.Write(0, ++_version);
                Thread.MemoryBarrier();
                _view.Write(4, bytes.Length);
                _view.WriteArray(Start, bytes, 0, bytes.Length);
                Thread.MemoryBarrier();
                _view.Write(0, ++_version);
            }
        }

        public void Dispose()
        {
            lock (_gate) _gone = true;
            _wait.Unregister(null);
            _view.Dispose();
            _memory.Dispose();
            _stop.Dispose();
        }
    }
}
