using Rewind.App.Mvvm;
using Rewind.App.Text;
using Rewind.Core.Restore;
using Rewind.Core.Service;

namespace Rewind.App.ViewModels;

/// <summary>Shows what a restore will do, then does it.</summary>
public sealed class RestoreViewModel : PageViewModel
{
    private RestorePreview? _preview;
    private bool _licenceAccepted, _replaceEverything, _isRestoring;
    private string _step = "";
    private int _version;
    private CancellationTokenSource? _cancel;
    private Task _running = Task.CompletedTask;

    public RestoreViewModel(MainViewModel main, RestoreSelection selection) : base(main)
    {
        Selection = selection;
        _licenceAccepted = selection.LicenceTermsAccepted;
        _replaceEverything = selection.PersonalFiles == OverwriteRule.AlwaysReplace;
        RestoreCommand = new AsyncCommand(() => _running = RestoreAsync(), CanRestore);
        CancelCommand = new RelayCommand(Cancel, () => IsRestoring);
        BackCommand = new AsyncCommand(main.ShowHomeAsync, () => !IsRestoring);
    }

    /// <summary>For the small shield on the button.</summary>
    public bool Asks => Host.Service.AsksFirst;

    public RestoreSelection Selection { get; }
    public AsyncCommand RestoreCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncCommand BackCommand { get; }

    public RestorePreview? Preview => _preview;
    public bool HasPreview => _preview is not null;
    public bool NeedsLicence => Selection.Apps.Count > 0;
    public bool IsRestoring { get => _isRestoring; private set => Set(ref _isRestoring, value); }
    public bool IsChoosing => !IsRestoring;
    public string Step { get => _step; private set => Set(ref _step, value); }

    public bool LicenceAccepted
    {
        get => _licenceAccepted;
        set
        {
            if (Set(ref _licenceAccepted, value)) RestoreCommand.Refresh();
        }
    }

    public bool ReplaceEverything
    {
        get => _replaceEverything;
        set
        {
            if (!Set(ref _replaceEverything, value)) return;
            Raise(nameof(KeepNewer));
            Loading = PreviewAsync();
        }
    }

    public bool KeepNewer { get => !ReplaceEverything; set => ReplaceEverything = !value; }

    public bool HasInstalls => _preview?.Installs.Count > 0;
    public bool HasByHand => _preview?.ByHand.Count > 0;
    public bool HasAppsToClose => _preview?.AppsToClose.Count > 0;
    public string InstallsTitle => Count(_preview?.Installs.Count, "app will be installed", "apps will be installed");
    public string AddedText => Count(_preview?.FilesToAdd, "file will be added", "files will be added");
    public string ReplacedText => Count(_preview?.FilesToReplace, "file will be replaced", "files will be replaced");
    public string KeptText => Count(_preview?.NewerFilesKept, "newer file on this PC will be kept", "newer files on this PC will be kept");
    public string SpaceText => _preview is null ? ""
        : $"Needs {Words.Size(_preview.BytesNeeded, Host.Culture)}. This PC has {Words.Size(_preview.BytesFree, Host.Culture)} free.";

    public string? Shortfall => _preview is { } p && p.BytesNeeded > p.BytesFree
        ? $"Not enough space. Free up {Words.Gigabytes(p.BytesNeeded - p.BytesFree, Host.Culture)} more on this PC, or go back and untick something."
        : null;

    /// <summary>The working out of the summary, so callers can wait for it.</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    public override Task LoadAsync() => Loading = PreviewAsync();

    public override string? CloseQuestion =>
        IsRestoring ? "A restore is still running. Stop it and close Rewind? You can carry on with it next time." : null;

    public override async Task StopAsync()
    {
        Cancel();
        await _running;
    }

    private string Count(int? count, string one, string many) => Words.Count(count ?? 0, one, many, Host.Culture);

    private RestoreSelection Chosen() => Selection with
    {
        PersonalFiles = ReplaceEverything ? OverwriteRule.AlwaysReplace : OverwriteRule.KeepNewer,
        LicenceTermsAccepted = NeedsLicence && LicenceAccepted,
    };

    private async Task PreviewAsync()
    {
        var version = ++_version;
        Message = null;
        Show(null);
        IsBusy = true;
        var selection = Chosen();
        RestorePreview? preview = null;
        await Try(async () => preview = await Task.Run(() => Host.Service.Preview(selection)));
        if (version != _version) return;
        IsBusy = false;
        Show(preview);
    }

    private void Show(RestorePreview? preview)
    {
        _preview = preview;
        foreach (var name in new[] { nameof(Preview), nameof(HasPreview), nameof(HasInstalls), nameof(HasByHand), nameof(HasAppsToClose),
                     nameof(InstallsTitle), nameof(AddedText), nameof(ReplacedText), nameof(KeptText), nameof(SpaceText), nameof(Shortfall) })
            Raise(name);
        RestoreCommand.Refresh();
    }

    private bool CanRestore() => !IsRestoring && _preview is { } p && p.BytesNeeded <= p.BytesFree
        && (!NeedsLicence || LicenceAccepted);

    private async Task RestoreAsync()
    {
        var selection = Chosen();
        using var cancel = _cancel = new CancellationTokenSource();
        Message = null;
        Step = "Getting ready...";
        SetRestoring(true);
        var progress = new Reporter<string>(step =>
        {
            if (!cancel.IsCancellationRequested) Step = step;
        });
        RestoreReport? report = null;
        var done = await Try(async () =>
            report = await Task.Run(() => Host.Service.Restore(selection, progress, cancel.Token)));
        var stopped = cancel.IsCancellationRequested;
        _cancel = null;
        SetRestoring(false);
        // A stopped restore still shows the report page, which is where it can be undone.
        if (done || (stopped && Message is null)) await Main.ShowReportAsync(report ?? new RestoreReport(), stopped);
    }

    private void SetRestoring(bool restoring)
    {
        IsRestoring = restoring;
        Raise(nameof(IsChoosing));
        RestoreCommand.Refresh();
        CancelCommand.Refresh();
        BackCommand.Refresh();
    }

    private void Cancel()
    {
        if (_cancel is null) return;
        Step = "Stopping...";
        _cancel.Cancel();
    }
}
