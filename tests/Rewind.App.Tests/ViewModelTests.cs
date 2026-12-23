using System.Globalization;
using Rewind.App.Text;
using Rewind.App.ViewModels;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Service;

namespace Rewind.App.Tests;

public class WelcomeAndSetupTests
{
    [Fact]
    public async Task First_run_offers_set_up_and_restore()
    {
        var main = Make.Window(new FakeService());
        await main.StartAsync();

        var welcome = Assert.IsType<WelcomeViewModel>(main.Current);
        Assert.True(welcome.SetUpCommand.CanExecute(null));
        Assert.True(welcome.RestoreCommand.CanExecute(null));
        Assert.False(welcome.Unfinished.IsVisible);
    }

    [Fact]
    public async Task Unfinished_restore_is_offered_and_can_be_forgotten()
    {
        var service = new FakeService { Interrupted = new("s1", ["A"], [], [], [], OverwriteRule.KeepNewer, true) };
        var main = Make.Window(service);
        await main.StartAsync();
        var welcome = (WelcomeViewModel)main.Current!;
        Assert.True(welcome.Unfinished.IsVisible);

        await welcome.Unfinished.ForgetCommand.ExecuteAsync();

        Assert.False(welcome.Unfinished.IsVisible);
        Assert.Null(service.Interrupted);
    }

    [Fact]
    public async Task Continuing_an_unfinished_restore_opens_the_summary()
    {
        var main = Make.Window(new FakeService { Interrupted = new("s1", ["A"], [], [], [], OverwriteRule.KeepNewer, true) });
        await main.StartAsync();

        await ((WelcomeViewModel)main.Current!).Unfinished.ContinueCommand.ExecuteAsync();

        var restore = Assert.IsType<RestoreViewModel>(main.Current);
        Assert.True(restore.LicenceAccepted);
    }

    [Fact]
    public async Task A_drive_that_cannot_be_used_blocks_continuing_and_shows_why()
    {
        var service = new FakeService { Unusable = { [@"E:\"] = "Choose a drive other than the one Windows is on." } };
        var setup = new SetupViewModel(Make.Window(service), SetupMode.SetUp);
        await setup.LoadAsync();

        setup.Selected = setup.Choices[0];
        await setup.Checking;

        Assert.Equal("Choose a drive other than the one Windows is on.", setup.Reason);
        Assert.False(setup.ContinueCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_good_drive_is_set_up_with_the_choices_made()
    {
        var service = new FakeService();
        var main = Make.Window(service, new FakeDialogs { Folder = @"D:\Games" });
        var setup = new SetupViewModel(main, SetupMode.SetUp);
        await setup.LoadAsync();
        Assert.False(setup.ContinueCommand.CanExecute(null));
        setup.Selected = setup.Choices[0];
        await setup.Checking;
        setup.AddFolderCommand.Execute(null);

        await setup.ContinueCommand.ExecuteAsync();

        Assert.Equal(@"E:\", service.SetUpWith!.Value.Destination);
        Assert.Equal([@"D:\Games"], service.SetUpWith.Value.Extra);
        Assert.True(service.SetUpWith.Value.Daily);
        Assert.IsType<TimelineViewModel>(main.Current);
    }

    [Fact]
    public void The_encryption_warning_is_shown() =>
        Assert.Equal("Backups are not encrypted. Anyone with this drive can read them.",
            new SetupViewModel(Make.Window(new FakeService()), SetupMode.SetUp).EncryptionWarning);
}

public class WordingTests
{
    private static readonly CultureInfo British = CultureInfo.GetCultureInfo("en-GB");
    private static readonly DateTime Now = new(2026, 12, 24, 18, 0, 0);

    [Theory]
    [InlineData("2026-12-24T14:05", "Today 14:05")]
    [InlineData("2026-12-23T09:30", "Yesterday 09:30")]
    [InlineData("2026-12-22T14:05", "22 Dec 14:05")]
    [InlineData("2025-12-22T14:05", "22 Dec 2025 14:05")]
    public void Dates_read_naturally(string taken, string expected) =>
        Assert.Equal(expected, Words.DateLabel(DateTime.Parse(taken, CultureInfo.InvariantCulture), Now, British));

    [Fact]
    public void Dates_follow_the_regional_order() =>
        Assert.StartsWith("Dec 22", Words.DateLabel(new DateTime(2026, 12, 22, 14, 5, 0), Now, CultureInfo.GetCultureInfo("en-US")));

    [Theory]
    [InlineData(1, "1 file couldn't be backed up")]
    [InlineData(12, "12 files couldn't be backed up")]
    public void Skipped_count_wording(int count, string expected) => Assert.Equal(expected, Words.SkippedSummary(count));

    [Fact]
    public void Sizes_use_the_regional_decimal_mark() =>
        Assert.Equal("1,5 GB", Words.Size(1536L * 1024 * 1024, CultureInfo.GetCultureInfo("de-DE")));
}

public class TimelineTests
{
    [Fact]
    public async Task Arrows_step_through_the_dates_and_stop_at_the_ends()
    {
        var (_, page) = await Open(Make.SetUpService(0).With(service => service.Snapshots =
            [.. Enumerable.Range(1, 3).Select(day => new SnapshotInfo("s" + day, new DateTime(2026, 12, day, 9, 0, 0, DateTimeKind.Utc)))]));
        Assert.True(page.Dates.Count > 1);
        Assert.Equal(page.Dates.Reverse(), page.OldestFirst);
        Assert.False(page.NewerCommand.CanExecute(null));
        page.OlderCommand.Execute(null);
        Assert.Equal(page.Dates[1], page.SelectedDate);
        page.SelectedDate = page.Dates[^1];
        Assert.False(page.OlderCommand.CanExecute(null));
        page.NewerCommand.Execute(null);
        Assert.Equal(page.Dates[^2], page.SelectedDate);
    }

    private static async Task<(MainViewModel, TimelineViewModel)> Open(FakeService service, FakeDialogs? dialogs = null)
    {
        var main = Make.Window(service, dialogs);
        await main.StartAsync();
        return (main, Assert.IsType<TimelineViewModel>(main.Current));
    }

    [Fact]
    public async Task Apps_say_what_will_happen_and_mark_guesses()
    {
        var (_, page) = await Open(Make.SetUpService(0, Make.App("Both"), Make.App("Hand", install: false, guess: true),
            Make.App("Plain", settings: false), Make.App("Lib1", runtime: true), Make.App("Lib2", runtime: true)));

        Assert.Equal(["Both", "Hand", "Plain", "Support components"], page.Apps.Select(a => a.Name));
        Assert.Equal("Reinstall and restore settings", page.Apps[0].Action);
        Assert.Equal("Restore settings, install by hand (best guess)", page.Apps[1].Action);
        Assert.Equal("Reinstall only", page.Apps[2].Action);
        Assert.Equal("Today 14:00", page.SelectedDate!.Label);
    }

    [Fact]
    public async Task Restore_selected_carries_only_what_is_ticked()
    {
        var (main, page) = await Open(Make.SetUpService(0, Make.App("Both"), Make.App("Hand", install: false),
            Make.App("Lib1", runtime: true)));
        page.Apps[1].IsTicked = false;

        await page.RestoreCommand.ExecuteAsync();

        var restore = Assert.IsType<RestoreViewModel>(main.Current);
        Assert.Equal(["Both", "Lib1"], restore.Selection.Apps);
        Assert.Equal(["Both", "Lib1"], restore.Selection.SettingsFor);
        Assert.Equal([@"%USERPROFILE%\Documents"], restore.Selection.Folders);
        Assert.Equal(["Wallpaper"], restore.Selection.Preferences);
    }

    [Fact]
    public async Task Skipped_files_show_as_a_count_with_reasons()
    {
        var (_, page) = await Open(Make.SetUpService(12));

        Assert.Equal("12 files couldn't be backed up", page.SkippedSummary);
        Assert.Equal(12, page.Skipped.Count);
    }

    [Fact]
    public async Task A_missing_drive_asks_to_connect_it_and_allows_refresh()
    {
        var service = Make.SetUpService();
        service.State = service.State with { Connected = false };
        var (_, page) = await Open(service);

        Assert.True(page.IsDisconnected);
        Assert.False(page.BackUpCommand.CanExecute(null));
        Assert.True(page.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public async Task Back_up_now_cannot_run_twice_and_reports_progress()
    {
        var service = Make.SetUpService();
        using var release = new ManualResetEventSlim();
        using var reported = new ManualResetEventSlim();
        service.Backup = (progress, _) =>
        {
            progress.Report(new BackupProgress(25, 100, "photo.jpg"));
            reported.Set();
            release.Wait(5000);
        };
        var (_, page) = await Open(service);

        var first = page.BackUpCommand.ExecuteAsync();
        Assert.True(reported.Wait(5000));
        Assert.False(page.BackUpCommand.CanExecute(null));
        var second = page.BackUpCommand.ExecuteAsync();
        Assert.True(page.IsBackingUp);
        Assert.Equal(25, page.Percent);
        Assert.Equal("photo.jpg", page.CurrentItem);
        Assert.False(page.IsIndeterminate);

        release.Set();
        await Task.WhenAll(first, second);

        Assert.Equal(1, service.Backups);
        Assert.False(page.IsBackingUp);
    }

    [Fact]
    public async Task A_failed_backup_shows_its_message()
    {
        var service = Make.SetUpService();
        service.Backup = (_, _) => throw new InvalidOperationException("The backup drive was disconnected.");
        var (_, page) = await Open(service);

        await page.BackUpCommand.ExecuteAsync();

        Assert.Equal("The backup drive was disconnected.", page.Message);
        Assert.False(page.IsBackingUp);
        Assert.True(page.BackUpCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_backup_can_be_cancelled()
    {
        var service = Make.SetUpService();
        using var started = new ManualResetEventSlim();
        service.Backup = (progress, cancel) =>
        {
            progress.Report(new BackupProgress(0, 0, "Looking through your files"));
            started.Set();
            cancel.WaitHandle.WaitOne(5000);
            cancel.ThrowIfCancellationRequested();
        };
        var (_, page) = await Open(service);
        var run = page.BackUpCommand.ExecuteAsync();
        Assert.True(started.Wait(5000));
        Assert.True(page.IsIndeterminate);

        page.CancelCommand.Execute(null);
        await run;

        Assert.Equal("Backup cancelled. Your earlier backups are safe.", page.Message);
        Assert.False(page.IsBackingUp);
    }

    [Fact]
    public async Task A_file_can_be_copied_to_another_folder()
    {
        var service = Make.SetUpService();
        service.Report.Restored.Add(new ReportLine("notes.txt", ""));
        var (_, page) = await Open(service, new FakeDialogs { Folder = @"D:\Out" });
        await page.Folders[0].ExpandAsync();
        page.SelectedFile = page.Folders[0].Children[0];

        await page.CopyCommand.ExecuteAsync();

        Assert.Equal(@"Copied 1 item to D:\Out.", page.Message);
    }
}

public class RestoreTests
{
    private static RestoreSelection Selection(params string[] apps) => new("s1", apps, [], ["f"], [], OverwriteRule.KeepNewer, false);

    [Fact]
    public async Task Restore_needs_the_preview_and_the_licence_tick()
    {
        var page = new RestoreViewModel(Make.Window(new FakeService()), Selection("A"));
        Assert.False(page.RestoreCommand.CanExecute(null));

        await page.LoadAsync();
        Assert.True(page.NeedsLicence);
        Assert.False(page.RestoreCommand.CanExecute(null));

        page.LicenceAccepted = true;
        Assert.True(page.RestoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task No_licence_tick_is_needed_without_apps()
    {
        var page = new RestoreViewModel(Make.Window(new FakeService()), Selection());
        await page.LoadAsync();

        Assert.False(page.NeedsLicence);
        Assert.True(page.RestoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task Too_little_space_blocks_restore_and_says_how_much_is_missing()
    {
        var service = new FakeService { NextPreview = new([], 0, 0, 0, [], [], 10L << 30, 6L << 30) };
        var page = new RestoreViewModel(Make.Window(service), Selection());
        await page.LoadAsync();

        Assert.False(page.RestoreCommand.CanExecute(null));
        Assert.Equal("Not enough space. Free up 4.0 GB more on this PC, or go back and untick something.", page.Shortfall);
    }

    [Fact]
    public async Task Restoring_passes_the_choices_and_shows_the_report()
    {
        var service = new FakeService();
        var main = Make.Window(service);
        var page = new RestoreViewModel(main, Selection("A"));
        await page.LoadAsync();
        page.ReplaceEverything = true;
        await page.Loading;
        page.LicenceAccepted = true;

        await page.RestoreCommand.ExecuteAsync();

        Assert.Equal(OverwriteRule.AlwaysReplace, service.Restored!.PersonalFiles);
        Assert.True(service.Restored.LicenceTermsAccepted);
        Assert.IsType<ReportViewModel>(main.Current);
    }

    [Fact]
    public async Task Undo_uses_the_newest_point_after_asking()
    {
        var service = new FakeService { Points = [new("old", Make.Now.AddDays(-2)), new("new", Make.Now)] };
        var dialogs = new FakeDialogs { Answer = false };
        var page = new ReportViewModel(Make.Window(service, dialogs), new RestoreReport(), stopped: false);
        await page.LoadAsync();

        await page.UndoCommand.ExecuteAsync();
        Assert.Null(service.Undone);

        dialogs.Answer = true;
        await page.UndoCommand.ExecuteAsync();
        Assert.Equal("new", service.Undone!.Folder);
        Assert.False(page.UndoCommand.CanExecute(null));
    }
}
