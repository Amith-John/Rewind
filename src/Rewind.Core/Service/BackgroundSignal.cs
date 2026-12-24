namespace Rewind.Core.Service;

/// <summary>Lets the window ask the background app to close, for example so a new version can replace it.</summary>
public sealed class BackgroundSignal(string name)
{
    private string StopName => $@"Local\{name}.Stop";
    private string RunningName => $@"Local\{name}";

    /// <summary>Held by the background app while it runs. Null when it is running already.</summary>
    public IDisposable? Claim(Action onStop)
    {
        var running = new Mutex(false, RunningName, out var first);
        if (!first)
        {
            running.Dispose();
            return null;
        }
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName);
        stop.Reset();
        var wait = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => onStop(), null, Timeout.Infinite, executeOnlyOnce: true);
        return new Claimed(running, stop, wait);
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

    private sealed class Claimed(Mutex running, EventWaitHandle stop, RegisteredWaitHandle wait) : IDisposable
    {
        public void Dispose()
        {
            wait.Unregister(null);
            stop.Dispose();
            running.Dispose();
        }
    }
}
