using System.Collections.ObjectModel;
using Rewind.App.Mvvm;
using Rewind.App.Text;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.ViewModels;

/// <summary>The home page: the dates that were backed up, and what each one holds.</summary>
public sealed class TimelineViewModel : PageViewModel
{
    private DateEntry? _selectedDate;
    private SnapshotDetails? _details;
    private FileNode? _selectedFile;
    private CancellationTokenSource? _cancel;
    private Task _running = Task.CompletedTask;
    private bool _isBackingUp, _isCopying, _isDisconnected, _showSkipped, _isIndeterminate, _hasStatus, _canBackUp;
    private double _percent;
    private int _selectedTab;
    private string _workTitle = "", _currentItem = "", _driveText = "", _lastBackupText = "";

    public TimelineViewModel(MainViewModel main) : base(main)
    {
        Unfinished = new UnfinishedViewModel(main);
        BackUpCommand = new AsyncCommand(() => _running = BackUpAsync(), () => _canBackUp && !IsWorking);
        CancelCommand = new RelayCommand(Cancel, () => IsWorking);
        RefreshCommand = new AsyncCommand(LoadAsync, () => !IsWorking);
        SaveFileCommand = new AsyncCommand(() => _running = SaveFileAsync(), () => _canBackUp && HasBackups && !IsWorking);
        SettingsCommand = new AsyncCommand(() => main.ShowSetupAsync(SetupMode.Settings), () => !IsWorking && !main.RestoreOnly);
        SetUpCommand = new AsyncCommand(() => main.ShowSetupAsync(SetupMode.SetUp), () => !IsWorking);
        CopyCommand = new AsyncCommand(() => _running = CopyAsync(), () => SelectedFile is { Portable.Length: > 0 } && !IsWorking);
        RestoreCommand = new AsyncCommand(RestoreAsync, CanRestore);
        OlderCommand = new RelayCommand(() => Step(1), () => CanStep(1));
        NewerCommand = new RelayCommand(() => Step(-1), () => CanStep(-1));
        ToggleSkippedCommand = new RelayCommand(() => ShowSkipped = !ShowSkipped);
    }

    public UnfinishedViewModel Unfinished { get; }
    public AsyncCommand BackUpCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand SaveFileCommand { get; }
    public AsyncCommand SettingsCommand { get; }
    public AsyncCommand SetUpCommand { get; }
    public AsyncCommand CopyCommand { get; }
    public AsyncCommand RestoreCommand { get; }
    public RelayCommand ToggleSkippedCommand { get; }

    public RelayCommand OlderCommand { get; }
    public RelayCommand NewerCommand { get; }

    /// <summary>The same dates for the ruler at the side, where now is at the bottom.</summary>
    public ObservableCollection<DateEntry> OldestFirst { get; } = [];
    public bool HasBackups => Dates.Count > 0;
    public ObservableCollection<DateEntry> Dates { get; } = [];
    public ObservableCollection<AppRow> Apps { get; } = [];
    public ObservableCollection<FileNode> Folders { get; } = [];
    public ObservableCollection<PreferenceRow> Preferences { get; } = [];
    public ObservableCollection<SkippedItem> Skipped { get; } = [];

    /// <summary>Apps, Files or Windows settings.</summary>
    public int SelectedTab { get => _selectedTab; set => Set(ref _selectedTab, value); }
    public bool IsRestoreOnly => Main.RestoreOnly;
    public bool CanShowBackUp => !Main.RestoreOnly;
    public string DriveText { get => _driveText; private set => Set(ref _driveText, value); }
    public string LastBackupText { get => _lastBackupText; private set => Set(ref _lastBackupText, value); }
    public bool IsDisconnected { get => _isDisconnected; private set => Set(ref _isDisconnected, value); }
    public bool HasNoBackups => _hasStatus && !IsDisconnected && !IsBusy && Dates.Count == 0;
    public bool HasDetails => _details is not null;
    public bool IsBackingUp { get => _isBackingUp; private set => Set(ref _isBackingUp, value); }
    /// <summary>What the progress bar is for.</summary>
    public string WorkTitle { get => _workTitle; private set => Set(ref _workTitle, value); }
    public bool IsCopying { get => _isCopying; private set => Set(ref _isCopying, value); }
    private bool IsWorking => IsBackingUp || IsCopying;
    public double Percent { get => _percent; private set => Set(ref _percent, value); }
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }
    public string CurrentItem { get => _currentItem; private set => Set(ref _currentItem, value); }
    public string PercentText => IsIndeterminate ? "" : (Percent / 100).ToString("P0", Host.Culture);
    public bool ShowSkipped { get => _showSkipped; set => Set(ref _showSkipped, value); }
    public string? SkippedSummary => Skipped.Count == 0 ? null : Words.SkippedSummary(Skipped.Count);
    public string DetailsTitle => _details is null ? "" : $"From {_details.PcName}, signed in as {_details.UserName}";

    /// <summary>The loading of the chosen date, so callers can wait for it.</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    public DateEntry? SelectedDate
    {
        get => _selectedDate;
        set
        {
            if (!Set(ref _selectedDate, value)) return;
            Loading = LoadDetailsAsync(value);
            OlderCommand.Refresh();
            NewerCommand.Refresh();
        }
    }

    public FileNode? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (Set(ref _selectedFile, value)) CopyCommand.Refresh();
        }
    }

    public override string? CloseQuestion =>
        IsSaving ? "A file is still being saved. Stop it and close Rewind?"
        : IsBackingUp ? "A backup is still running. Stop it and close Rewind?"
        : IsCopying ? "Files are still being copied. Stop and close Rewind?" : null;

    public override async Task StopAsync()
    {
        Cancel();
        await _running;
    }

    public override async Task LoadAsync()
    {
        var keep = SelectedDate?.Id;
        IsBusy = true;
        Message = null;
        await Unfinished.LoadAsync();
        await Try(async () =>
        {
            var status = await Task.Run(Host.Service.Status);
            var snapshots = status.Connected ? await Task.Run(Host.Service.Timeline) : [];
            ShowStatus(status);
            var now = Host.LocalNow;
            SelectedDate = null;
            Dates.Clear();
            OldestFirst.Clear();
            foreach (var snapshot in snapshots.OrderByDescending(s => s.TakenUtc))
            {
                var local = Host.Local(snapshot.TakenUtc);
                Dates.Add(new DateEntry(snapshot.Id, Words.DateLabel(local, now, Host.Culture), Words.Ago(local, now)));
                OldestFirst.Insert(0, Dates[^1]);
            }
            SelectedDate = Dates.FirstOrDefault(date => date.Id == keep) ?? Dates.FirstOrDefault();
            await Loading;
        });
        IsBusy = false;
        Raise(nameof(HasNoBackups));
        Raise(nameof(HasBackups));
        RefreshCommands();
    }

    private bool CanStep(int by) => SelectedDate is { } date && Dates.IndexOf(date) + by is >= 0 and var at && at < Dates.Count;

    private void Step(int by) => SelectedDate = Dates[Dates.IndexOf(SelectedDate!) + by];

    private void ShowStatus(ServiceStatus status)
    {
        _hasStatus = true;
        IsDisconnected = !status.Connected;
        _canBackUp = !Main.RestoreOnly && status.Connected && status.Destination is not null;
        var drive = status.Destination is null ? "Your backups" : $"Backups on {status.Destination}";
        DriveText = status.Connected && status.BytesTotal > 0
            ? $"{drive}  ·  {Words.Size(status.BytesFree, Host.Culture)} free of {Words.Size(status.BytesTotal, Host.Culture)}"
            : drive;
        LastBackupText = status.LastBackupUtc is { } last
            ? $"Last backup: {Words.DateLabel(Host.Local(last), Host.LocalNow, Host.Culture)}"
            : "No backup yet";
    }

    private async Task LoadDetailsAsync(DateEntry? date)
    {
        _details = null;
        SelectedFile = null;
        ShowSkipped = false;
        Apps.Clear();
        Folders.Clear();
        Preferences.Clear();
        Skipped.Clear();
        RaiseDetails();
        if (date is null) return;

        await Try(async () =>
        {
            var details = await Task.Run(() => Host.Service.Details(date.Id));
            if (date != SelectedDate) return;
            _details = details;
            foreach (var row in Rows(details.Apps)) Add(Apps, row);
            foreach (var folder in details.Folders)
            {
                var info = $"{Words.Count(folder.FileCount, "file", "files", Host.Culture)}, {Words.Size(folder.Bytes, Host.Culture)}";
                Add(Folders, new FileNode(folder.Portable, folder.Label, info, true, path => BrowseAsync(date.Id, path)));
            }
            foreach (var name in details.Preferences) Add(Preferences, new PreferenceRow(name));
            foreach (var item in details.Skipped) Skipped.Add(item);
            RaiseDetails();
        });
    }

    private void Add<T>(ObservableCollection<T> list, T item) where T : ObservableObject
    {
        item.PropertyChanged += (_, _) => RestoreCommand.Refresh();
        list.Add(item);
    }

    private void RaiseDetails()
    {
        Raise(nameof(HasDetails));
        Raise(nameof(SkippedSummary));
        Raise(nameof(DetailsTitle));
        RestoreCommand.Refresh();
    }

    private static IEnumerable<AppRow> Rows(IReadOnlyList<AppInBackup> apps)
    {
        foreach (var app in apps.Where(a => !a.IsRuntime).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var action = (app.CanInstall, app.HasSettings) switch
            {
                (true, true) when app.IsCopied => "Copy the whole app back, with settings",
                (true, false) when app.IsCopied => "Copy the whole app back",
                (true, true) => "Reinstall and restore settings",
                (false, true) => "Restore settings, install by hand",
                (true, false) => "Reinstall only",
                _ => "Install by hand",
            };
            if (app.IsGuess) action += " (best guess)";
            yield return new AppRow(app.Name, app.Version, action, app.CanInstall ? null : app.HowToInstall, [app]);
        }

        var runtimes = apps.Where(a => a.IsRuntime).ToList();
        if (runtimes.Count > 0)
            yield return new AppRow("Support components", null, "Reinstall what other apps need to run",
                string.Join(", ", runtimes.Select(a => a.Name)), runtimes);
    }

    private async Task<IReadOnlyList<FileNode>> BrowseAsync(string snapshotId, string folder)
    {
        var items = await Task.Run(() => Host.Service.Browse(snapshotId, folder));
        return [.. items.OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(i =>
            {
                var changed = Host.Local(i.ModifiedUtc).ToString("d", Host.Culture);
                return new FileNode(i.Portable, i.Name, i.IsFolder ? "" : $"{Words.Size(i.Bytes, Host.Culture)}, changed {changed}",
                    false, i.IsFolder ? path => BrowseAsync(snapshotId, path) : null);
            })];
    }

    private Task BackUpAsync() => WorkAsync("Backing up", (progress, cancel) =>
    {
        Host.Service.BackUpNow(progress, cancel);
        return "Backup finished.";
    }, "Backup cancelled. Your earlier backups are safe.");

    private bool IsSaving => IsBackingUp && WorkTitle == SavingTitle;
    private const string SavingTitle = "Saving to a file";

    private async Task SaveFileAsync()
    {
        string? last = null;
        await Try(async () => last = await Task.Run(Host.Service.LastSavedFile));
        if (Host.Dialogs.PickFileToSave(last) is not { } file) return;
        if (!ArchiveFile.IsName(file)) file += ArchiveFile.Extension;

        PlaceInfo? there = null;
        if (!await Try(async () => there = await Task.Run(() => Host.Service.Inspect(file)))) return;
        string? password = null;
        NewKey? newKey = null;
        if (there!.Backups == BackupsHere.None)
        {
            if (Host.Dialogs.AskNewPassword("Save as a file",
                "All your backups go into this one file. Next time, choose the same file and only the changes are added.", optional: true) is not { } answer) return;
            if (answer.Password is { } chosen)
            {
                // Shown before anything is written, so the key can't get lost if the save is cut short.
                if (!await Try(async () => newKey = await Task.Run(() => Host.Service.MakeKey(chosen)))) return;
                Host.Dialogs.ShowRecoveryKey(newKey!.RecoveryKey);
            }
        }

        if (there.Backups == BackupsHere.NeedsPassword)
        {
            // Opening it only checks the password, before the long part starts.
            string? right = null;
            if (!await Try(async () => { if (!await Main.WithPasswordAsync(true, typed => { Host.Service.CheckPassword(file, typed!); right = typed; })) throw new OperationCanceledException(); })) return;
            password = right;
        }
        await WorkAsync(SavingTitle, (progress, cancel) =>
        {
            var saved = Host.Service.SaveToFile(file, password, newKey, progress, cancel);
            var text = saved.Added == 0 ? $"{file} was already up to date."
                : $"Added {Words.Count(saved.Added, "backup", "backups", Host.Culture)} to {file}.";
            return saved.Problems == 0 ? text : text + $" {Words.Count(saved.Problems, "damaged part", "damaged parts", Host.Culture)} of the backup couldn't be read.";
        }, there.Backups == BackupsHere.None ? "Stopped. No file was made." : "Stopped. The file still holds what was saved before.");
    }

    /// <param name="work">Returns what to say when it is done.</param>
    private async Task WorkAsync(string title, Func<IProgress<BackupProgress>, CancellationToken, string> work, string whenCancelled)
    {
        using var cancel = _cancel = new CancellationTokenSource();
        Message = null;
        Percent = 0;
        IsIndeterminate = true;
        CurrentItem = "Getting ready...";
        WorkTitle = title;
        IsBackingUp = true;
        Raise(nameof(PercentText));
        RefreshCommands();
        var progress = new Reporter<BackupProgress>(Show);
        string? outcome = null;
        var done = await Try(async () => outcome = await Task.Run(() => work(progress, cancel.Token)));
        var cancelled = !done && cancel.IsCancellationRequested;
        _cancel = null;
        IsBackingUp = false;
        var failure = Message;
        await LoadAsync();
        Message = cancelled ? whenCancelled : failure ?? outcome;
    }

    private void Show(BackupProgress progress)
    {
        if (!IsBackingUp) return;
        IsIndeterminate = progress.BytesTotal <= 0;
        Percent = IsIndeterminate ? 0 : Math.Clamp(100.0 * progress.BytesDone / progress.BytesTotal, 0, 100);
        if (_cancel is { IsCancellationRequested: false }) CurrentItem = progress.CurrentItem;
        Raise(nameof(PercentText));
    }

    private void Cancel()
    {
        if (_cancel is null) return;
        CurrentItem = "Stopping...";
        _cancel.Cancel();
    }

    private async Task CopyAsync()
    {
        var file = SelectedFile!;
        var date = SelectedDate!.Id;
        if (Host.Dialogs.PickFolder($"Copy {file.Name} to") is not { } folder) return;

        using var cancel = _cancel = new CancellationTokenSource();
        Message = null;
        CurrentItem = $"Copying {file.Name}...";
        IsCopying = true;
        RefreshCommands();
        RestoreReport? report = null;
        var done = await Try(async () =>
            report = await Task.Run(() => Host.Service.CopyOut(date, [file.Portable], folder, cancel.Token)));
        _cancel = null;
        IsCopying = false;
        RefreshCommands();
        if (done) Message = Outcome(report!, folder);
        else if (cancel.IsCancellationRequested) Message = "Copying stopped.";
    }

    private string Outcome(RestoreReport report, string folder)
    {
        if (report.Failed.Count > 0)
            return $"{Words.Count(report.Failed.Count, "item", "items", Host.Culture)} couldn't be copied. "
                + $"{report.Failed[0].Item}: {report.Failed[0].Note}";
        return report.Restored.Count == 0 ? "Nothing was copied."
            : $"Copied {Words.Count(report.Restored.Count, "item", "items", Host.Culture)} to {folder}.";
    }

    private bool CanRestore() => _details is not null && !IsDisconnected && !IsWorking
        && (Apps.Any(a => a.IsTicked) || Folders.Any(f => f.IsTicked) || Preferences.Any(p => p.IsTicked));

    private Task RestoreAsync()
    {
        var ticked = Apps.Where(row => row.IsTicked).SelectMany(row => row.Members).ToList();
        return Main.ShowRestoreAsync(new RestoreSelection(_details!.Id,
            [.. ticked.Where(a => a.CanInstall).Select(a => a.Name)],
            [.. ticked.Where(a => a.HasSettings).Select(a => a.Name)],
            [.. Folders.Where(f => f.IsTicked).Select(f => f.Portable)],
            [.. Preferences.Where(p => p.IsTicked).Select(p => p.Name)],
            OverwriteRule.KeepNewer, false));
    }

    private void RefreshCommands()
    {
        BackUpCommand.Refresh();
        SaveFileCommand.Refresh();
        CancelCommand.Refresh();
        RefreshCommand.Refresh();
        SettingsCommand.Refresh();
        SetUpCommand.Refresh();
        CopyCommand.Refresh();
        RestoreCommand.Refresh();
    }
}
