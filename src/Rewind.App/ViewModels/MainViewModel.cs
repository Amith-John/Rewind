using Rewind.App.Mvvm;
using Rewind.Core.Restore;
using Rewind.Core.Service;

namespace Rewind.App.ViewModels;

/// <summary>Holds the page being shown and moves between pages.</summary>
public sealed class MainViewModel(Host host) : ObservableObject
{
    private PageViewModel? _current;

    public Host Host { get; } = host;

    public PageViewModel? Current { get => _current; private set => Set(ref _current, value); }

    /// <summary>True after opening backups only to restore from them, on a PC that isn't set up.</summary>
    public bool RestoreOnly { get; set; }

    public Task StartAsync() => ShowHomeAsync();

    public Task ShowAsync(PageViewModel page)
    {
        Current = page;
        return page.LoadAsync();
    }

    public async Task ShowHomeAsync()
    {
        ServiceStatus? status = null;
        string? problem = null;
        try { status = await Task.Run(Host.Service.Status); }
        catch (Exception e) { problem = e.Message; }

        PageViewModel home = status?.Destination is not null || RestoreOnly
            ? new TimelineViewModel(this)
            : new WelcomeViewModel(this) { Message = problem };
        await ShowAsync(home);
    }

    public Task ShowSetupAsync(SetupMode mode) => ShowAsync(new SetupViewModel(this, mode));

    public Task ShowRestoreAsync(RestoreSelection selection) => ShowAsync(new RestoreViewModel(this, selection));

    public Task ShowReportAsync(RestoreReport report, bool stopped) => ShowAsync(new ReportViewModel(this, report, stopped));
}
