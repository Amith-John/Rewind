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
    public string? CloseQuestion => !IsRunning || _isElsewhere ? null
        : Title == SavingTitle ? "A file is still being saved. Stop it and close Rewind?" : "A backup is still running. Stop it and close Rewind?";

    public const string SavingTitle = "Saving to a file";

    // For the large view on the home page.
    private BackupProgress? _latest;
    public double Fraction => Percent / 100;
    public bool ShowsPhases => Title != SavingTitle;
    /// <summary>The percentage, or what is going on while there is none yet.</summary>
    public string Headline => PercentText.Length > 0 ? PercentText : _phase switch
    {
        BackupPhase.Scanning => "Looking for files",
        BackupPhase.Finishing => "Finishing",
        _ => "Getting ready",
    };
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);
    private DateTime _movedAt;
    public string LeftText => _stopping ? "Stopping..."
        : IsRunning && _host.UtcNow - _movedAt is var still && still >= Quiet ? $"Nothing has moved for {BackupPace.Duration(still)}. The drive may be slow or stuck."
        : _pace.Step ?? _pace.LeftText(_host.UtcNow);
    public string StartedText => _latest?.StartedUtc is { } started ? $"Started {_host.Local(started).ToString("t", _host.Culture)}" : "";
    public IReadOnlyList<PhaseStep> Phases => [.. new[] { "Getting ready", "Looking for files", "Copying", "Finishing" }
        .Select((name, at) => new PhaseStep($"{at + 1:00} {name}" + (at < (int)(_phase ?? 0) ? " · Done" : ""), at < (int)(_phase ?? 0), at == (int)(_phase ?? 0)))];
    private bool HasTotals => _latest is { Phase: BackupPhase.Copying or BackupPhase.Finishing };
    public string FilesText => _latest is null or { Phase: BackupPhase.Preparing } ? "-" : _latest.FilesDone.ToString("N0", _host.Culture);
    public string FilesOf => HasTotals && _latest!.FilesTotal > 0 ? $"of {_latest.FilesTotal.ToString("N0", _host.Culture)} done" : _latest?.Phase == BackupPhase.Scanning ? "found so far" : "";
    public double FilesShare => HasTotals && _latest!.FilesTotal > 0 ? (double)_latest.FilesDone / _latest.FilesTotal : 0;
    public string DataText => HasTotals ? Words.Size(_latest!.BytesDone, _host.Culture) : "-";
    public string DataOf => HasTotals ? $"of {Words.Size(_latest!.BytesTotal, _host.Culture)} done" : "";
    public double DataShare => HasTotals && _latest!.BytesTotal > 0 ? (double)_latest.BytesDone / _latest.BytesTotal : 0;
    public string SpeedText => _pace.Speed(_host.UtcNow) is { } speed ? Words.Size((long)speed, _host.Culture) + "/s" : "-";
    public string PeakText => _pace.Peak > 0 ? $"Peak {Words.Size((long)_pace.Peak, _host.Culture)}/s" : "";
    public IReadOnlyList<double> Speeds => [.. _pace.Speeds];
    /// <summary>For the strip on the other pages.</summary>
    public string Brief => string.Join("  ·  ", new[] { SpeedText == "-" ? "" : SpeedText, LeftText, HasTotals ? "" : _stopping ? "" : Headline }.Where(part => part.Length > 0));

    private void RaiseLarge()
    {
        foreach (var name in new[] { nameof(Fraction), nameof(Headline), nameof(LeftText), nameof(StartedText), nameof(Phases), nameof(FilesText), nameof(FilesOf), nameof(FilesShare),
            nameof(DataText), nameof(DataOf), nameof(DataShare), nameof(SpeedText), nameof(PeakText), nameof(Speeds), nameof(Brief), nameof(ShowsPhases) }) Raise(name);
    }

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
        (_isElsewhere, _stopping, _phase, _shown, _latest) = (elsewhere, false, null, default, null);
        (_newest, _movedAt) = (null, _host.UtcNow);
        Title = title;
        Percent = 0;
        IsIndeterminate = true;
        CurrentItem = "";
        Detail = "Getting ready";
        IsRunning = true;
        Raise(nameof(PercentText));
        RaiseLarge();
        CancelCommand.Refresh();
        Changed?.Invoke(null);
    }

    private void End(string? outcome)
    {
        IsRunning = false;
        CancelCommand.Refresh();
        Changed?.Invoke(outcome);
    }

    private BackupProgress? _newest;

    private void Show(BackupProgress progress)
    {
        if (!IsRunning) return;
        var now = _host.UtcNow;
        _pace.Add(progress, now);
        if (progress != _newest) (_newest, _movedAt) = (progress, now);
        if (progress.Phase == _phase && progress.Step == _latest?.Step && (now - _shown).Duration() < ShowEvery && _shown != default) return;
        (_phase, _shown, _latest) = (progress.Phase, now, progress);
        IsIndeterminate = _pace.IsOpenEnded;
        Percent = _pace.Percent;
        if (!_stopping) CurrentItem = progress.CurrentItem;
        Raise(nameof(PercentText));
        Describe();
    }

    private void Describe()
    {
        Detail = _stopping ? "Stopping..." : _pace.Describe(_host.UtcNow) is { Length: > 0 } words ? words : "Getting ready";
        RaiseLarge();
    }

    private static readonly TimeSpan ToBegin = TimeSpan.FromSeconds(20);
    private DateTime? _askedAt;
    private DateTime? _lastBefore;

    /// <summary>After the background app was asked for a backup: shows it from the start, though it may need a moment to begin.</summary>
    public async Task FollowAsync()
    {
        if (IsRunning) return;
        _lastBefore = await LastAsync();
        _askedAt = _host.UtcNow;
        Begin("Backing up", elsewhere: true);
    }

    private async Task<DateTime?> LastAsync()
    {
        try { return (await Task.Run(_host.Service.Status)).LastBackupUtc; }
        catch (Exception) { return null; }
    }

    private async Task<string> OutcomeAsync() => await LastAsync() is { } now && now != _lastBefore ? "Backup finished."
        : _stopping ? "Backup cancelled. Your earlier backups are safe."
        : _askedAt is not null ? "Rewind near the clock didn't start the backup. Look for its message, or try again."
        : "The backup ended early. Your earlier backups are safe.";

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
            if (!IsRunning || !_isElsewhere) return;
            // It was asked a moment ago and is still waking up.
            if (_askedAt is { } asked && _host.UtcNow - asked < ToBegin && await LastAsync() == _lastBefore) return;
            var outcome = await OutcomeAsync();
            _askedAt = null;
            if (IsRunning) End(outcome);
            return;
        }
        // One may have been started here meanwhile.
        if (IsRunning && !_isElsewhere) return;
        if (!IsRunning)
        {
            var last = await LastAsync();
            if (IsRunning) return;
            _lastBefore = last;
            Begin("Automatic backup", elsewhere: true);
        }
        // Cancelled before it had begun.
        else if (_stopping && _askedAt is not null) _host.Service.StopBackupElsewhere();
        _askedAt = null;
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

/// <summary>One of the four parts of a backup.</summary>
public sealed record PhaseStep(string Name, bool IsDone, bool IsNow);
