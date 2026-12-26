using Rewind.App.Mvvm;
using Rewind.Core.Restore;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.ViewModels;

/// <summary>Holds the page being shown and moves between pages.</summary>
public sealed class MainViewModel : ObservableObject
{
    private PageViewModel? _current;

    public MainViewModel(Host host)
    {
        Host = host;
        Job = new BackupJob(host);
        HomeCommand = new AsyncCommand(ShowHomeAsync);
        Job.Changed += outcome =>
        {
            Raise(nameof(ShowsStrip));
            Reacting = Current?.JobChangedAsync(outcome) ?? Task.CompletedTask;
        };
    }

    public Host Host { get; }

    /// <summary>The backup that is running, whichever page is open.</summary>
    public BackupJob Job { get; }

    /// <summary>The page's answer to the start or end of a backup, so callers can wait for it.</summary>
    public Task Reacting { get; private set; } = Task.CompletedTask;

    /// <summary>What to ask before closing the window, or null when closing is harmless.</summary>
    public string? CloseQuestion => Job.CloseQuestion ?? Current?.CloseQuestion;

    public async Task StopAsync()
    {
        await Job.StopAsync();
        if (Current is { } page) await page.StopAsync();
    }

    public PageViewModel? Current
    {
        get => _current;
        private set
        {
            if (Set(ref _current, value)) Raise(nameof(ShowsStrip));
        }
    }

    /// <summary>The home page has the large view instead.</summary>
    public bool ShowsStrip => Job.IsRunning && Current is not TimelineViewModel;
    public AsyncCommand HomeCommand { get; }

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

    /// <summary>Opens backups on a drive or in a .rewind file to restore from, asking for a password if one is needed.
    /// False when the person changed their mind.</summary>
    public async Task<bool> OpenBackupsAsync(string place)
    {
        var info = await Task.Run(() => Host.Service.Inspect(place));
        if (!await WithPasswordAsync(info.Backups == BackupsHere.NeedsPassword, password => Host.Service.OpenBackups(place, password))) return false;
        RestoreOnly = true;
        return true;
    }

    /// <summary>Runs something that may need the password of an encrypted backup, asking again while it is wrong.</summary>
    public async Task<bool> WithPasswordAsync(bool isNeeded, Action<string?> work)
    {
        var message = "This backup is encrypted. Type its password, or the recovery key you saved when you made it.";
        while (true)
        {
            string? password = null;
            if (isNeeded && (password = Host.Dialogs.AskPassword("Password", message)) is null) return false;
            try
            {
                await Task.Run(() => work(password));
                return true;
            }
            catch (WrongPasswordException e) when (isNeeded) { message = e.Message + " Try again."; }
        }
    }

    /// <summary>For a .rewind file that was double-clicked.</summary>
    public async Task OpenFileAsync(string file)
    {
        string? problem = null;
        try { await OpenBackupsAsync(file); }
        catch (Exception e) { problem = e.Message; }
        await ShowHomeAsync();
        if (problem is not null) Current!.Message = problem;
    }

    public Task ShowSetupAsync(SetupMode mode) => ShowAsync(new SetupViewModel(this, mode));

    public Task ShowRestoreAsync(RestoreSelection selection) => ShowAsync(new RestoreViewModel(this, selection));

    public Task ShowReportAsync(RestoreReport report, bool stopped) => ShowAsync(new ReportViewModel(this, report, stopped));
}
