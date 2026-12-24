using Rewind.App.Mvvm;
using Rewind.Core.Service;

namespace Rewind.App.ViewModels;

/// <summary>The offer to carry on with a restore that a restart stopped.</summary>
public sealed class UnfinishedViewModel : ObservableObject
{
    private RestoreSelection? _selection;
    private string? _problem;

    public UnfinishedViewModel(MainViewModel main)
    {
        ContinueCommand = new AsyncCommand(async () =>
        {
            try
            {
                // After a restart the .rewind file, or a drive on a PC without its own backups, has to be opened again.
                if (await Task.Run(main.Host.Service.UnfinishedNeeds) is { } place && !await main.OpenBackupsAsync(place)) return;
            }
            catch (Exception e)
            {
                Problem = "The backup this restore came from couldn't be opened. " + e.Message;
                return;
            }
            await main.ShowRestoreAsync(_selection!);
        }, () => _selection is not null);
        ForgetCommand = new AsyncCommand(async () =>
        {
            try
            {
                await Task.Run(main.Host.Service.ForgetUnfinished);
                Show(null);
            }
            catch (Exception e) { Problem = e.Message; }
        }, () => _selection is not null);
        _service = main.Host.Service;
    }

    private readonly IRewindService _service;

    public AsyncCommand ContinueCommand { get; }
    public AsyncCommand ForgetCommand { get; }
    public bool IsVisible => _selection is not null;
    public string? Problem { get => _problem; private set => Set(ref _problem, value); }

    public async Task LoadAsync()
    {
        try { Show(await Task.Run(_service.Unfinished)); }
        catch (Exception e) { Problem = e.Message; }
    }

    private void Show(RestoreSelection? selection)
    {
        _selection = selection;
        Raise(nameof(IsVisible));
        ContinueCommand.Refresh();
        ForgetCommand.Refresh();
    }
}
