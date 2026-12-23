using System.Windows.Threading;

namespace Rewind.App.ViewModels;

/// <summary>Carries progress back to the window. Only the latest value is kept, so a fast backup can't swamp it.</summary>
internal sealed class Reporter<T>(Action<T> show) : IProgress<T>
{
    private readonly SynchronizationContext? _window = SynchronizationContext.Current as DispatcherSynchronizationContext;
    private readonly Lock _gate = new();
    private T _latest = default!;
    private bool _waiting;

    public void Report(T value)
    {
        if (_window is null)
        {
            show(value);
            return;
        }
        lock (_gate)
        {
            _latest = value;
            if (_waiting) return;
            _waiting = true;
        }
        _window.Post(_ =>
        {
            T latest;
            lock (_gate)
            {
                latest = _latest;
                _waiting = false;
            }
            show(latest);
        }, null);
    }
}
