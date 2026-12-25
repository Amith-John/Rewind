using Rewind.App.Mvvm;

namespace Rewind.App.ViewModels;

public abstract class PageViewModel(MainViewModel main) : ObservableObject
{
    private string? _message;
    private bool _isBusy;

    protected MainViewModel Main { get; } = main;
    protected Host Host => Main.Host;

    /// <summary>Something the person should read, such as why the last thing didn't work.</summary>
    public string? Message { get => _message; set => Set(ref _message, value); }

    /// <summary>True while the page is waiting for something.</summary>
    public bool IsBusy { get => _isBusy; protected set => Set(ref _isBusy, value); }

    /// <summary>What to ask before closing the window, or null when closing is harmless.</summary>
    public virtual string? CloseQuestion => null;

    /// <summary>Stops whatever is running and waits for it to end.</summary>
    public virtual Task StopAsync() => Task.CompletedTask;

    /// <summary>A backup started or ended.</summary>
    /// <param name="outcome">What to tell the person, or null.</param>
    public virtual Task JobChangedAsync(string? outcome)
    {
        if (outcome is not null) Message = outcome;
        return Task.CompletedTask;
    }

    public virtual Task LoadAsync() => Task.CompletedTask;

    /// <summary>Runs something, showing its message if it fails. False when it didn't finish.</summary>
    protected async Task<bool> Try(Func<Task> work)
    {
        try
        {
            await work();
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception e)
        {
            Message = e.Message;
            return false;
        }
    }
}
