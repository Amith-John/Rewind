using System.Collections.ObjectModel;
using Rewind.App.Mvvm;
using Rewind.App.Text;
using Rewind.Core.Schedule;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.ViewModels;

public enum SetupMode { SetUp, Restore, Settings }

public sealed class DestinationRow(string path, string label, string free, bool hasBackups) : ObservableObject
{
    private string? _reason;

    public string Path { get; } = path;
    public string Label { get; } = label;
    public string Free { get; } = free;
    public bool HasBackups { get; } = hasBackups;
    public string? Reason { get => _reason; set => Set(ref _reason, value); }
    public string Spoken => string.Join(", ", new[] { Label, Free, HasBackups ? "Has Rewind backups" : null }.Where(part => part is { Length: > 0 }));
}

/// <summary>An app that can be copied whole.</summary>
public sealed class CopyRow(string name, string info, long bytes, bool isTicked, bool isSuitable, Action changed) : ObservableObject
{
    private bool _isTicked = isTicked;

    public long Bytes { get; } = bytes;
    /// <summary>Only a choice that differs from Rewind's own is remembered; the rest follows its judgement.</summary>
    public bool IsOwnChoice => IsTicked != isSuitable;

    public string Name { get; } = name;
    public string Info { get; } = info;
    public bool IsTicked
    {
        get => _isTicked;
        set
        {
            if (Set(ref _isTicked, value)) changed();
        }
    }
    public string Spoken => $"Copy {Name} whole, {Info}";
}

/// <summary>Choosing where backups go. Also used for Settings, and for finding backups to restore from.</summary>
public sealed class SetupViewModel : PageViewModel
{
    private DestinationRow? _selected;
    private bool _checked, _encrypt;
    private PlaceInfo _place = new(BackupsHere.None, false);

    public SetupViewModel(MainViewModel main, SetupMode mode) : base(main)
    {
        Mode = mode;
        RefreshCommand = new AsyncCommand(() => FillAsync(Selected?.Path));
        ContinueCommand = new AsyncCommand(ContinueAsync, () => _checked && Selected is { Reason: null } && !IsBusy && (Schedule.EveryHours is not null || !IsChoosingForBackup));
        Schedule.PropertyChanged += (_, _) =>
        {
            ContinueCommand.Refresh();
            Raise(nameof(NextText));
        };
        ChooseAnotherCommand = new RelayCommand(() => IsChoosing = !IsChoosing, () => !Main.Job.IsRunning);
        BackCommand = new AsyncCommand(main.ShowHomeAsync);
        ChooseFolderCommand = new RelayCommand(ChooseFolder);
        OpenFileCommand = new RelayCommand(OpenFile);
        AddFolderCommand = new RelayCommand(AddFolder);
        RemoveFolderCommand = new RelayCommand(folder => ExtraFolders.Remove((string)folder!));
    }

    private bool _isChoosing;
    private Overview _drive = new();
    private DateTime? _last;

    /// <summary>The drive in use, for Settings.</summary>
    public Overview Drive { get => _drive; private set => Set(ref _drive, value); }
    /// <summary>True while the list of other drives is open.</summary>
    public bool IsChoosing { get => _isChoosing; private set => Set(ref _isChoosing, value); }
    public RelayCommand ChooseAnotherCommand { get; }
    public string Standing => Main.Job.IsRunning ? "A backup is running. You can still look around and change things." : "Changes count once you press Save.";
    public string? WhyNoChoice => Main.Job.IsRunning ? "Available after this backup" : null;
    public string NextText
    {
        get
        {
            if (Schedule.EveryHours is not > 0 and var none) return none == 0 ? "Rewind makes no backups by itself." : "";
            if (_last is not { } last) return "The first one starts by itself.";
            var next = last + TimeSpan.FromHours(Schedule.EveryHours!.Value);
            return next <= Host.UtcNow ? "The next one is due now." : $"Next one: {Words.DateLabel(Host.Local(next), Host.LocalNow, Host.Culture)}";
        }
    }

    public override Task JobChangedAsync(string? outcome)
    {
        if (Main.Job.IsRunning) IsChoosing = false;
        ChooseAnotherCommand.Refresh();
        Raise(nameof(Standing));
        Raise(nameof(WhyNoChoice));
        return base.JobChangedAsync(outcome);
    }

    /// <summary>For the small shield on the button.</summary>
    public bool Asks => Host.Service.AsksFirst && IsChoosingForBackup;

    public SetupMode Mode { get; }
    public bool IsChoosingForBackup => Mode != SetupMode.Restore;

    public string Title => Mode switch
    {
        SetupMode.Restore => "Find your backup",
        SetupMode.Settings => "Settings",
        _ => "Set up backups",
    };

    public string Intro => Mode == SetupMode.Restore
        ? "Plug in the drive that holds your backups, then choose it. You can also open a .rewind file."
        : "Choose where your backups should be kept.";

    public string ContinueText => Mode switch
    {
        SetupMode.Restore => "Open backups",
        SetupMode.Settings => "Save",
        _ => "Start using Rewind",
    };

    /// <summary>Only new backups can be encrypted.</summary>
    public bool CanEncrypt => IsChoosingForBackup && _place.Backups == BackupsHere.None;
    public bool Encrypt { get => _encrypt; set { if (Set(ref _encrypt, value)) Raise(nameof(EncryptionWarning)); } }
    private bool WillEncrypt => CanEncrypt && Encrypt;

    public string EncryptionWarning => WillEncrypt ? "You will choose a password next, and get a recovery key. If you lose both, nobody can open these backups."
        : _place.IsEncrypted ? "These backups are encrypted."
        : _place.Backups != BackupsHere.None ? "Backups are not encrypted. Anyone with this drive can read them. To encrypt them, choose another folder and start new ones."
        : "Backups are not encrypted. Anyone with this drive can read them.";
    public bool IsEncryptionAWarning => !_place.IsEncrypted;

    public ObservableCollection<DestinationRow> Choices { get; } = [];
    public ObservableCollection<string> ExtraFolders { get; } = [];
    public ObservableCollection<CopyRow> CopyApps { get; } = [];
    private bool _foundApps;
    public string? CopyTotal => !_foundApps || CopyApps.Count == 0 ? null
        : CopyApps.Count(app => app.IsTicked) is var count && count == 1 ? $"1 app, {TotalSize} in total" : $"{count.ToString("N0", Host.Culture)} apps, {TotalSize} in total";
    private string TotalSize => Words.Size(CopyApps.Where(app => app.IsTicked).Sum(app => app.Bytes), Host.Culture);
    public bool IsFindingApps => IsChoosingForBackup && !_foundApps;
    public bool HasNoCopyApps => _foundApps && CopyApps.Count == 0;

    /// <summary>The search for apps, which can take a while, so callers can wait for it.</summary>
    public Task FindingApps { get; private set; } = Task.CompletedTask;

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ContinueCommand { get; }
    public AsyncCommand BackCommand { get; }
    public RelayCommand ChooseFolderCommand { get; }
    public RelayCommand OpenFileCommand { get; }
    public RelayCommand AddFolderCommand { get; }
    public RelayCommand RemoveFolderCommand { get; }

    public ScheduleViewModel Schedule { get; } = new();
    public bool HasNoChoices => !IsBusy && Choices.Count == 0;
    public string? Reason => Selected?.Reason;

    /// <summary>The check of the chosen place, so callers can wait for it.</summary>
    public Task Checking { get; private set; } = Task.CompletedTask;

    public DestinationRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            _checked = false;
            Raise(nameof(Reason));
            ContinueCommand.Refresh();
            Checking = CheckAsync(value);
        }
    }

    public override async Task LoadAsync()
    {
        string? current = null;
        if (Mode == SetupMode.Settings)
        {
            await Try(async () =>
            {
                var status = await Task.Run(Host.Service.Status);
                current = status.Destination;
                _last = status.LastBackupUtc;
                Drive = Overview.Make(Host, status, await Task.Run(Host.Service.History), [], null, false);
                Schedule.EveryHours = status.EveryHours;
                foreach (var folder in Host.Folders.Load()) ExtraFolders.Add(folder);
            });
        }
        if (IsChoosingForBackup) FindingApps = FindAppsAsync();
        await FillAsync(current);
    }

    private async Task FindAppsAsync()
    {
        try
        {
            foreach (var app in await Task.Run(Host.Service.FindCopyableApps))
                CopyApps.Add(new CopyRow(app.Name, Words.Size(app.Bytes, Host.Culture) + (app.Warning is null ? "" : ". " + app.Warning), app.Bytes, app.IsChosen, app.Warning is null, () => Raise(nameof(CopyTotal))));
            _foundApps = true;
        }
        catch (Exception e) { Message = e.Message; }
        Raise(nameof(IsFindingApps));
        Raise(nameof(HasNoCopyApps));
        Raise(nameof(CopyTotal));
    }

    private async Task FillAsync(string? keep)
    {
        IsBusy = true;
        Message = null;
        Raise(nameof(HasNoChoices));
        await Try(async () =>
        {
            var found = await Task.Run(Host.Service.FindDestinations);
            var chosen = Selected;
            Selected = null;
            Choices.Clear();
            foreach (var place in found) Choices.Add(Row(place));
            // Keep a folder that was picked by hand, which the list of drives doesn't know about.
            if (keep is not null && Choices.All(row => row.Path != keep))
                Choices.Add(chosen?.Path == keep ? chosen : Manual(keep));
            Selected = Choices.FirstOrDefault(row => row.Path == keep);
        });
        IsBusy = false;
        Raise(nameof(HasNoChoices));
        ContinueCommand.Refresh();
    }

    private DestinationRow Row(DestinationChoice place) => new(place.Path, place.Label,
        $"{Words.Size(place.BytesFree, Host.Culture)} free of {Words.Size(place.BytesTotal, Host.Culture)}", place.HasBackups);

    // When restoring, only opening it can tell whether a hand-picked folder holds backups.
    private DestinationRow Manual(string folder) => new(folder, folder, "", Mode == SetupMode.Restore);

    private void ChooseFolder()
    {
        if (Host.Dialogs.PickFolder("Choose where backups are kept") is { } folder) Choose(folder);
    }

    private void OpenFile()
    {
        if (Host.Dialogs.PickFileToOpen() is { } file) Choose(file);
    }

    private void Choose(string folder)
    {
        var row = Choices.FirstOrDefault(choice => choice.Path.Equals(folder, StringComparison.OrdinalIgnoreCase));
        if (row is null) Choices.Add(row = Manual(folder));
        Raise(nameof(HasNoChoices));
        Selected = row;
    }

    private void AddFolder()
    {
        if (Host.Dialogs.PickFolder("Choose a folder to back up as well") is { } folder
            && !ExtraFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            ExtraFolders.Add(folder);
    }

    private async Task CheckAsync(DestinationRow? row)
    {
        if (row is null) return;
        string? reason;
        var place = new PlaceInfo(BackupsHere.None, false);
        try
        {
            place = await Task.Run(() => Host.Service.Inspect(row.Path));
            reason = Mode == SetupMode.Restore
                ? place.Backups != BackupsHere.None ? null : "There are no Rewind backups here."
                : await Task.Run(() => Host.Service.WhyNotUsable(row.Path));
        }
        catch (Exception e) { reason = e.Message; }
        if (row != Selected) return;
        row.Reason = reason;
        _place = place;
        _checked = true;
        Raise(nameof(Reason));
        Raise(nameof(CanEncrypt));
        Raise(nameof(EncryptionWarning));
        Raise(nameof(IsEncryptionAWarning));
        ContinueCommand.Refresh();
    }

    private async Task ContinueAsync()
    {
        var path = Selected!.Path;
        var folders = ExtraFolders.ToList();
        var everyHours = Schedule.EveryHours ?? 0;
        // Until the list is there the earlier choice stands.
        var copy = _foundApps ? new CopyChoices(Names(app => app.IsTicked), Names(app => !app.IsTicked)) : null;
        List<string> Names(Func<CopyRow, bool> which) => [.. CopyApps.Where(app => app.IsOwnChoice && which(app)).Select(app => app.Name)];
        NewKey? newKey = null;
        Message = null;
        if (WillEncrypt)
        {
            if (Host.Dialogs.AskNewPassword("Encrypt backups",
                "You need this password to restore on another PC or a fresh Windows. This PC remembers it for automatic backups.", optional: false)?.Password is not { } password) return;
            // Shown before anything is written, so the key can't get lost if something goes wrong halfway.
            if (!await Try(async () => newKey = await Task.Run(() => Host.Service.MakeKey(password)))) return;
            Host.Dialogs.ShowRecoveryKey(newKey!.RecoveryKey);
        }
        IsBusy = true;
        var finished = false;
        await Try(async () =>
        {
            if (Mode == SetupMode.Restore)
            {
                finished = await Main.OpenBackupsAsync(path);
                return;
            }
            finished = await Main.WithPasswordAsync(_place.Backups == BackupsHere.NeedsPassword,
                password => Host.Service.SetUp(path, folders, everyHours, copy, password, newKey, Main.Job.IsRunning));
            if (!finished) return;
            Main.RestoreOnly = false;
            await Task.Run(() => Host.Folders.Save(folders));
        });
        IsBusy = false;
        if (finished) await Main.ShowHomeAsync();
        // The place may hold new backups now, even if a later step failed.
        else if (newKey is not null) await (Checking = CheckAsync(Selected));
    }
}
