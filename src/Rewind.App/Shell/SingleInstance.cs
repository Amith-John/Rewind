using System.Windows;
using System.Windows.Threading;

namespace Rewind.App.Shell;

/// <summary>Keeps one window open: starting Rewind again brings the first one to the front.</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle show) => (_mutex, _show) = (mutex, show);

    /// <summary>Null when Rewind is already open, after asking that window to come forward.</summary>
    public static SingleInstance? Claim(string name)
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Show");
        var mutex = new Mutex(true, $@"Local\{name}", out var first);
        if (first) return new SingleInstance(mutex, show);
        show.Set();
        mutex.Dispose();
        show.Dispose();
        return null;
    }

    public void Watch(Window window, Dispatcher dispatcher) =>
        _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => dispatcher.BeginInvoke(() =>
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
        }), null, Timeout.Infinite, false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
        _mutex.Dispose();
    }
}
