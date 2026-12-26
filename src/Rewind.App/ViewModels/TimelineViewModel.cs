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
    private bool _isCopying, _isDisconnected, _showSkipped, _hasStatus, _canBackUp;
    private int _selectedTab;
    private string _currentItem = "", _driveText = "", _lastBackupText = "";

    public TimelineViewModel(MainViewModel main) : base(main)
    {
        Unfinished = new UnfinishedViewModel(main);
        BackUpCommand = new AsyncCommand(BackUpAsync, () => _canBackUp && !IsWorking);
        CancelCommand = new RelayCommand(Cancel, () => IsCopying);
        RefreshCommand = new AsyncCommand(LoadAsync, () => !IsCopying);
        SaveFileCommand = new AsyncCommand(SaveFileAsync, () => _canBackUp && HasBackups && !IsWorking);
        SettingsCommand = new AsyncCommand(() => main.ShowSetupAsync(SetupMode.Settings), () => !IsCopying && !main.RestoreOnly);
        SetUpCommand = new AsyncCommand(() => main.ShowSetupAsync(SetupMode.SetUp), () => !IsCopying);
        CopyCommand = new AsyncCommand(() => _running = CopyAsync(), () => SelectedFile is { Portable.Length: > 0 } && !IsCopying);
        RestoreCommand = new AsyncCommand(RestoreAsync, CanRestore);
        OlderCommand = new RelayCommand(() => Step(1), () => CanStep(1));
        NewerCommand = new RelayCommand(() => Step(-1), () => CanStep(-1));
        ToggleSkippedCommand = new RelayCommand(() => ShowSkipped = !ShowSkipped);
    }

    private Overview _overview = new();
    private ServiceStatus? _status;
    private HistoryInfo? _history;
    private IReadOnlyList<SnapshotInfo> _snapshots = [];

    /// <summary>The panels at the top.</summary>
    public Overview Overview { get => _overview; private set => Set(ref _overview, value); }
    public BackupJob Job => Main.Job;
    public string JobTitle => Job.Title == "Backing up" && _status?.Destination is { } place ? $"Backing up to {place}" : Job.Title;
    public string BackUpText => Job.IsRunning ? "Backing up" : "Back up now";
    /// <summary>Why Restore is off, or how much would be restored.</summary>
    public string RestoreText => Job.IsRunning ? "Restoring is available after this backup" : IsDisconnected ? $"Connect {_status?.Destination ?? "the drive"} to restore"
        : Apps.Count == 0 ? "" : $"{Apps.Where(row => row.IsTicked).Sum(row => row.Members.Count).ToString("N0", Host.Culture)} of {Words.Count(Apps.Sum(row => row.Members.Count), "app", "apps", Host.Culture)}{SelectedFolders} selected{SelectedSize}";

    private IReadOnlyList<AppShare>? _sizes;

    /// <summary>The working out of what each app takes up, so callers can wait for it.</summary>
    public Task Sizing { get; private set; } = Task.CompletedTask;

    private string SelectedFolders => Folders.Count(folder => folder.IsTicked) is > 0 and var count ? $" and {Words.Count(count, "folder", "folders", Host.Culture)}" : "";

    /// <summary>Everything ticked, each file once. Folders of files never hold what belongs to an app.</summary>
    private string SelectedSize
    {
        get
        {
            if (_sizes is null || _details is null) return "";
            var names = Apps.Where(row => row.IsTicked).SelectMany(row => row.Members).Select(app => app.Name).ToHashSet();
            var folders = Folders.Where(folder => folder.IsTicked).Select(folder => folder.Portable).ToHashSet();
            var bytes = _sizes.Where(share => share.Apps.Any(names.Contains)).Sum(share => share.Bytes) + _details.Folders.Where(folder => folders.Contains(folder.Portable)).Sum(folder => folder.Bytes);
            return $"  ·  {Words.Size(bytes, Host.Culture)}";
        }
    }

    private async Task SizeAsync(string id)
    {
        IReadOnlyList<AppShare>? sizes;
        // A backup that can't be read has already said so.
        try { sizes = await Task.Run(() => Host.Service.AppSizes(id)); }
        catch (Exception) { return; }
        if (sizes is null || SelectedDate?.Id != id || _details?.Id != id) return;
        _sizes = sizes;
        foreach (var row in Apps)
        {
            var bytes = sizes.Where(share => row.Members.Any(app => share.Apps.Contains(app.Name))).Sum(share => share.Bytes);
            row.ShowSize(bytes > 0 ? Words.Size(bytes, Host.Culture) : null);
        }
        Raise(nameof(HasSizes));
        Raise(nameof(RestoreText));
    }
    public string? WhyOff => Job.IsRunning ? "Available after this backup" : IsDisconnected ? "Connect the backup drive first" : null;
    public bool HasSizes => Apps.Any(row => row.Size.Length > 0);
    public string AppsCount => Apps.Sum(row => row.Members.Count).ToString("N0", Host.Culture);
    public string FilesCount => _details is { FileCount: > 0 } ? _details.FileCount.ToString("N0", Host.Culture) : "";
    public string PreferencesCount => Preferences.Count.ToString("N0", Host.Culture);

    /// <summary>The measuring of the backup folder, so callers can wait for it.</summary>
    public Task Measuring { get; private set; } = Task.CompletedTask;

    private void ShowOverview()
    {
        Overview = Overview.Make(Host, _status, _history, _snapshots, _details, Main.RestoreOnly);
        foreach (var name in new[] { nameof(JobTitle), nameof(BackUpText), nameof(RestoreText), nameof(WhyOff) }) Raise(name);
    }

    private async Task MeasureAsync()
    {
        _measuring?.Cancel();
        if (IsDisconnected || Job.IsRunning || _history is null) return;
        using var stop = _measuring = new CancellationTokenSource();
        // It can take a while on a large backup, and nothing waits for it.
        try
        {
            if (await Task.Run(() => Host.Service.MeasureBackups(stop.Token)) is not { } known) return;
            _history = known;
            ShowOverview();
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException) { }
        finally { if (_measuring == stop) _measuring = null; }
    }

    private CancellationTokenSource? _measuring;

    /// <summary>Called every few seconds: notices when the drive is plugged in.</summary>
    public async Task LookForDriveAsync()
    {
        if (!IsBusy) await LookAtBackgroundAsync();
        if (!IsDisconnected || IsBusy || IsWorking) return;
        try { if (!(await Task.Run(Host.Service.Status)).Connected) return; }
        catch (Exception) { return; }
        if (IsDisconnected && !IsBusy) await LoadAsync();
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
    public bool IsCopying { get => _isCopying; private set => Set(ref _isCopying, value); }
    private bool IsWorking => Main.Job.IsRunning || IsCopying;
    public string CurrentItem { get => _currentItem; private set => Set(ref _currentItem, value); }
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

    public override string? CloseQuestion => IsCopying ? "Files are still being copied. Stop and close Rewind?" : null;

    public override async Task StopAsync()
    {
        Cancel();
        await _running;
    }

    public override async Task JobChangedAsync(string? outcome)
    {
        // It would fight with the backup over the same hard disk.
        if (Main.Job.IsRunning) _measuring?.Cancel();
        if (Main.Job.IsRunning) Message = null;
        else await LoadAsync();
        ShowOverview();
        RefreshCommands();
        if (outcome is not null) Message = outcome;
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
            _history = await Task.Run(Host.Service.History);
            // While the drive is away, the dates this PC remembers are still true.
            var snapshots = _snapshots = status.Connected ? await Task.Run(Host.Service.Timeline) : [.. _history?.Backups.Select(note => new SnapshotInfo(note.Id, note.TakenUtc)) ?? []];
            var sizes = _history?.Backups.ToDictionary(note => note.Id, note => note.NewBytes) ?? [];
            ShowStatus(status);
            var now = Host.LocalNow;
            SelectedDate = null;
            Dates.Clear();
            foreach (var snapshot in snapshots.OrderByDescending(s => s.TakenUtc))
            {
                var local = Host.Local(snapshot.TakenUtc);
                Dates.Add(new DateEntry(snapshot.Id, Words.DateLabel(local, now, Host.Culture), Words.Ago(local, now))
                {
                    Day = Words.Day(local, now, Host.Culture), Time = local.ToString("t", Host.Culture),
                    Size = sizes.GetValueOrDefault(snapshot.Id) is { } bytes ? Words.Size(bytes, Host.Culture) : "-",
                });
            }
            SelectedDate = Dates.FirstOrDefault(date => date.Id == keep) ?? Dates.FirstOrDefault();
            await Loading;
        });
        IsBusy = false;
        Raise(nameof(HasNoBackups));
        Raise(nameof(HasBackups));
        ShowOverview();
        RefreshCommands();
        Measuring = MeasureAsync();
        await LookAtBackgroundAsync();
    }

    private bool CanStep(int by) => SelectedDate is { } date && Dates.IndexOf(date) + by is >= 0 and var at && at < Dates.Count;

    private void Step(int by) => SelectedDate = Dates[Dates.IndexOf(SelectedDate!) + by];

    private void ShowStatus(ServiceStatus status)
    {
        (_hasStatus, _status) = (true, status);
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
        _sizes = null;
        SelectedFile = null;
        ShowSkipped = false;
        Apps.Clear();
        Folders.Clear();
        Preferences.Clear();
        Skipped.Clear();
        RaiseDetails();
        if (date is null || IsDisconnected) return;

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
            Sizing = SizeAsync(date.Id);
        });
    }

    private void Add<T>(ObservableCollection<T> list, T item) where T : ObservableObject
    {
        item.PropertyChanged += (_, _) =>
        {
            RestoreCommand.Refresh();
            Raise(nameof(RestoreText));
        };
        list.Add(item);
    }

    private void RaiseDetails()
    {
        Raise(nameof(HasDetails));
        Raise(nameof(SkippedSummary));
        Raise(nameof(DetailsTitle));
        foreach (var name in new[] { nameof(HasSizes), nameof(AppsCount), nameof(FilesCount), nameof(PreferencesCount) }) Raise(name);
        ShowOverview();
        RestoreCommand.Refresh();
    }

    private IEnumerable<AppRow> Rows(IReadOnlyList<AppInBackup> apps)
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

    /// <summary>True when Windows will ask first, for the small shield on the buttons.</summary>
    public bool BackUpAsks { get; private set; }
    public bool SavingAsks => Host.Service.AsksFirst;
    /// <summary>Automatic backups still use an older Rewind.</summary>
    public bool IsAutomaticOlder { get; private set; }

    private async Task LookAtBackgroundAsync()
    {
        try
        {
            (BackUpAsks, IsAutomaticOlder) = await Task.Run(() =>
            {
                var older = Host.Service.IsAutomaticOlder();
                return (Host.Service.AsksFirst && (older || Host.Service.Background() != BackgroundState.Ready), older && !Main.RestoreOnly);
            });
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { return; }
        Raise(nameof(BackUpAsks));
        Raise(nameof(IsAutomaticOlder));
    }

    private async Task BackUpAsync()
    {
        Message = null;
        // Rewind near the clock has the rights already, so Windows needn't ask.
        if (await Task.Run(Host.Service.AskForBackup)) await Main.Job.FollowAsync();
        else await BackUpHereAsync();
    }

    private Task BackUpHereAsync() => RunAsync("Backing up", (progress, cancel) =>
    {
        Host.Service.BackUpNow(progress, cancel);
        return "Backup finished.";
    }, "Backup cancelled. Your earlier backups are safe.");

    private async Task RunAsync(string title, Func<IProgress<BackupProgress>, CancellationToken, string> work, string whenCancelled)
    {
        await Main.Job.RunAsync(title, work, whenCancelled);
        await Main.Reacting;
    }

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
        await RunAsync(BackupJob.SavingTitle, (progress, cancel) =>
        {
            var saved = Host.Service.SaveToFile(file, password, newKey, progress, cancel);
            var text = saved.Added == 0 ? $"{file} was already up to date."
                : $"Added {Words.Count(saved.Added, "backup", "backups", Host.Culture)} to {file}.";
            return saved.Problems == 0 ? text : text + $" {Words.Count(saved.Problems, "damaged part", "damaged parts", Host.Culture)} of the backup couldn't be read.";
        }, there.Backups == BackupsHere.None ? "Stopped. No file was made." : "Stopped. The file still holds what was saved before.");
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
