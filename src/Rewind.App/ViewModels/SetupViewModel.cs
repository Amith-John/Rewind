using System.Collections.ObjectModel;
using Rewind.App.Mvvm;
using Rewind.App.Text;
using Rewind.Core.Service;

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

/// <summary>Choosing where backups go. Also used for Settings, and for finding backups to restore from.</summary>
public sealed class SetupViewModel : PageViewModel
{
    private DestinationRow? _selected;
    private bool _checked;
    private bool _daily = true;

    public SetupViewModel(MainViewModel main, SetupMode mode) : base(main)
    {
        Mode = mode;
        RefreshCommand = new AsyncCommand(() => FillAsync(Selected?.Path));
        ContinueCommand = new AsyncCommand(ContinueAsync, () => _checked && Selected is { Reason: null } && !IsBusy);
        BackCommand = new AsyncCommand(main.ShowHomeAsync);
        ChooseFolderCommand = new RelayCommand(ChooseFolder);
        AddFolderCommand = new RelayCommand(AddFolder);
        RemoveFolderCommand = new RelayCommand(folder => ExtraFolders.Remove((string)folder!));
    }

    public SetupMode Mode { get; }
    public bool IsChoosingForBackup => Mode != SetupMode.Restore;

    public string Title => Mode switch
    {
        SetupMode.Restore => "Find your backup",
        SetupMode.Settings => "Settings",
        _ => "Set up backups",
    };

    public string Intro => Mode == SetupMode.Restore
        ? "Plug in the drive that holds your backups, then choose it."
        : "Choose where your backups should be kept.";

    public string ContinueText => Mode switch
    {
        SetupMode.Restore => "Open backups",
        SetupMode.Settings => "Save",
        _ => "Start using Rewind",
    };

    public string EncryptionWarning => "Backups are not encrypted. Anyone with this drive can read them.";

    public ObservableCollection<DestinationRow> Choices { get; } = [];
    public ObservableCollection<string> ExtraFolders { get; } = [];

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ContinueCommand { get; }
    public AsyncCommand BackCommand { get; }
    public RelayCommand ChooseFolderCommand { get; }
    public RelayCommand AddFolderCommand { get; }
    public RelayCommand RemoveFolderCommand { get; }

    public bool Daily { get => _daily; set => Set(ref _daily, value); }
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
                Daily = status.Daily;
                foreach (var folder in Host.Folders.Load()) ExtraFolders.Add(folder);
            });
        }
        await FillAsync(current);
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
        if (Host.Dialogs.PickFolder("Choose where backups are kept") is not { } folder) return;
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
        try
        {
            reason = Mode == SetupMode.Restore
                ? row.HasBackups ? null : "There are no Rewind backups here."
                : await Task.Run(() => Host.Service.WhyNotUsable(row.Path));
        }
        catch (Exception e) { reason = e.Message; }
        if (row != Selected) return;
        row.Reason = reason;
        _checked = true;
        Raise(nameof(Reason));
        ContinueCommand.Refresh();
    }

    private async Task ContinueAsync()
    {
        var path = Selected!.Path;
        var folders = ExtraFolders.ToList();
        var daily = Daily;
        IsBusy = true;
        Message = null;
        var done = await Try(() => Task.Run(() =>
        {
            if (Mode == SetupMode.Restore) Host.Service.OpenBackups(path);
            else
            {
                Host.Service.SetUp(path, folders, daily);
                Host.Folders.Save(folders);
            }
        }));
        IsBusy = false;
        if (!done) return;
        Main.RestoreOnly = Mode == SetupMode.Restore;
        await Main.ShowHomeAsync();
    }
}
