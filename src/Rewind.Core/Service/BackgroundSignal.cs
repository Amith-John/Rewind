using System.Security.AccessControl;

namespace Rewind.Core.Service;

/// <summary>Whether Rewind near the clock is there, and whether it understands the window.</summary>
public enum BackgroundState { NotRunning, Older, Ready }

/// <summary>Lets the window talk to the background app: ask it to close, for example so a new version can replace it, or to back up now.
/// These are bare signals. Nothing the background app does depends on anything the asker says.</summary>
public sealed class BackgroundSignal(string name)
{
    private string StopName => $@"Local\{name}.Stop";
    private string RunningName => $@"Local\{name}";
    private string BackUpName => $@"Local\{name}.BackUpNow";

    /// <summary>Held by the background app while it runs. Null when it is running already.</summary>
    /// <param name="onBackUp">Somebody asks for the backup that is set up. It may come at any time.</param>
    public IDisposable? Claim(Action onStop, Action? onBackUp = null)
    {
        var running = new Mutex(false, RunningName, out var first);
        if (!first)
        {
            running.Dispose();
            return null;
        }
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName);
        stop.Reset();
        var parts = new List<IDisposable> { running, stop };
        var waits = new List<RegisteredWaitHandle> { ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => onStop(), null, Timeout.Infinite, executeOnlyOnce: true) };
        if (onBackUp is not null)
        {
            LetUser.Do(running.SafeWaitHandle, LetUser.Wait);
            var ask = new EventWaitHandle(false, EventResetMode.AutoReset, BackUpName);
            LetUser.Do(ask.SafeWaitHandle, LetUser.Signal | LetUser.Wait);
            ask.Reset();
            parts.Add(ask);
            waits.Add(ThreadPool.RegisterWaitForSingleObject(ask, (_, _) => onBackUp(), null, Timeout.Infinite, executeOnlyOnce: false));
        }
        return new Claimed(parts, waits);
    }

    public BackgroundState State()
    {
        if (!Exists(() => MutexAcl.TryOpenExisting(RunningName, MutexRights.Synchronize, out var running) ? running : null)) return BackgroundState.NotRunning;
        // The first versions don't have this one.
        try
        {
            if (!EventWaitHandleAcl.TryOpenExisting(BackUpName, EventWaitHandleRights.Modify, out var ask)) return BackgroundState.Older;
            ask.Dispose();
            return BackgroundState.Ready;
        }
        catch (UnauthorizedAccessException) { return BackgroundState.Older; }
    }

    /// <summary>Asks for a backup now. False when nobody is there who understands it.</summary>
    public bool AskForBackup()
    {
        try
        {
            if (State() != BackgroundState.Ready || !EventWaitHandleAcl.TryOpenExisting(BackUpName, EventWaitHandleRights.Modify, out var ask)) return false;
            using (ask) return ask.Set();
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool Exists(Func<IDisposable?> open)
    {
        try
        {
            using var found = open();
            return found is not null;
        }
        // An older one doesn't let the window in, but it is there.
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>Asks the background app to close and gives it a few seconds. It finishes a backup first, so it may take longer.</summary>
    public void Stop()
    {
        if (!EventWaitHandle.TryOpenExisting(StopName, out var stop)) return;
        using (stop) stop.Set();
        for (var i = 0; i < 25 && Mutex.TryOpenExisting(RunningName, out var running); i++)
        {
            running.Dispose();
            Thread.Sleep(200);
        }
    }

    private sealed class Claimed(List<IDisposable> parts, List<RegisteredWaitHandle> waits) : IDisposable
    {
        public void Dispose()
        {
            foreach (var wait in waits) wait.Unregister(null);
            foreach (var part in parts) part.Dispose();
        }
    }
}
