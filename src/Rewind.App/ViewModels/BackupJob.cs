using Rewind.App.Mvvm;
using Rewind.App.Text;
using Rewind.Core.Backup;

namespace Rewind.App.ViewModels;

/// <summary>A backup, or the saving of a file, that is running now. It belongs to the window and not to a page, so pages can change meanwhile.
/// It also follows a backup made by the background app.</summary>
public sealed class BackupJob : ObservableObject
{
    private static readonly TimeSpan ShowEvery = TimeSpan.FromMilliseconds(100);
    private readonly Host _host;
    private BackupPace _pace;
    private CancellationTokenSource? _cancel;
    private Task _running = Task.CompletedTask;
    private bool _isRunning, _isElsewhere, _isIndeterminate, _stopping;
    private double _percent;
    private string _title = "", _currentItem = "", _detail = "";
    private DateTime _shown;
    private BackupPhase? _phase;

    public BackupJob(Host host)
    {
        _host = host;
        _pace = new BackupPace(host.Culture);
        CancelCommand = new RelayCommand(Cancel, () => IsRunning && !_stopping);
    }

    /// <summary>Raised when something starts or ends. The text is what to tell the person, if anything.</summary>
    public event Action<string?>? Changed;

    public RelayCommand CancelCommand { get; }
    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }
    public string Title { get => _title; private set => Set(ref _title, value); }
    public double Percent { get => _percent; private set => Set(ref _percent, value); }
    public string PercentText => _pace.PercentText;
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }
    public string CurrentItem { get => _currentItem; private set => Set(ref _currentItem, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Note => "You can keep using Rewind. New settings count from the next backup. Restoring and changing the drive must wait.";

    public string? CloseQuestion => !IsRunning || _isElsewhere ? null
        : Title == SavingTitle ? "A file is still being saved. Stop it and close Rewind?" : "A backup is still running. Stop it and close Rewind?";

    public const string SavingTitle = "Saving to a file";

    /// <param name="work">Returns what to say when it is done.</param>
    public Task RunAsync(string title, Func<IProgress<BackupProgress>, CancellationToken, string> work, string whenCancelled) =>
        IsRunning ? Task.CompletedTask : _running = WorkAsync(title, work, whenCancelled);

    private async Task WorkAsync(string title, Func<IProgress<BackupProgress>, CancellationToken, string> work, string whenCancelled)
    {
        using var cancel = _cancel = new CancellationTokenSource();
        Begin(title, elsewhere: false);
        var progress = new Reporter<BackupProgress>(Show);
        string? outcome;
        try { outcome = await Task.Run(() => work(progress, cancel.Token)); }
        catch (OperationCanceledException) { outcome = whenCancelled; }
        catch (Exception e) { outcome = e.Message; }
        _cancel = null;
        End(outcome);
    }

    private void Begin(string title, bool elsewhere)
    {
        _pace = new BackupPace(_host.Culture);
        (_isElsewhere, _stopping, _phase, _shown) = (elsewhere, false, null, default);
        Title = title;
        Percent = 0;
        IsIndeterminate = true;
        CurrentItem = "";
        Detail = "Getting ready";
        IsRunning = true;
        Raise(nameof(PercentText));
        CancelCommand.Refresh();
        Changed?.Invoke(null);
    }

    private void End(string? outcome)
    {
        IsRunning = false;
        CancelCommand.Refresh();
        Changed?.Invoke(outcome);
    }

    private void Show(BackupProgress progress)
    {
        if (!IsRunning) return;
        var now = _host.UtcNow;
        _pace.Add(progress, now);
        if (progress.Phase == _phase && (now - _shown).Duration() < ShowEvery && _shown != default) return;
        (_phase, _shown) = (progress.Phase, now);
        IsIndeterminate = _pace.IsOpenEnded;
        Percent = _pace.Percent;
        if (!_stopping) CurrentItem = progress.CurrentItem;
        Raise(nameof(PercentText));
        Describe();
    }

    private void Describe() => Detail = _stopping ? "Stopping..." : _pace.Describe(_host.UtcNow) is { Length: > 0 } words ? words : "Getting ready";

    /// <summary>Called every second: keeps the times moving, and notices a backup that the background app started or ended.</summary>
    public async Task LookAsync()
    {
        if (IsRunning && !_isElsewhere)
        {
            Describe();
            return;
        }
        var news = await Task.Run(_host.Service.BackupElsewhere);
        if (news is null)
        {
            if (IsRunning && _isElsewhere) End(_stopping ? "Backup cancelled. Your earlier backups are safe." : "The automatic backup has ended.");
            return;
        }
        // One may have been started here meanwhile.
        if (IsRunning && !_isElsewhere) return;
        if (!IsRunning) Begin("Automatic backup", elsewhere: true);
        Show(news);
    }

    private void Cancel()
    {
        _stopping = true;
        CurrentItem = "";
        Describe();
        CancelCommand.Refresh();
        if (_isElsewhere) _host.Service.StopBackupElsewhere();
        else _cancel?.Cancel();
    }

    public async Task StopAsync()
    {
        if (!IsRunning || _isElsewhere) return;
        Cancel();
        await _running;
    }
}
