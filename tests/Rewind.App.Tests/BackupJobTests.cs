using System.Globalization;
using Rewind.App.Text;
using Rewind.App.ViewModels;
using Rewind.Core.Backup;

namespace Rewind.App.Tests;

public sealed class BackupJobTests
{
    private static readonly DateTime Start = Make.Now;

    [Fact]
    public async Task Pages_can_change_during_a_backup()
    {
        var service = Make.SetUpService();
        using var release = new ManualResetEventSlim();
        service.Backup = (_, _) => release.Wait(5000);
        var main = Make.Window(service);
        await main.StartAsync();
        var page = (TimelineViewModel)main.Current!;
        var run = page.BackUpCommand.ExecuteAsync();
        Assert.True(SpinWait.SpinUntil(() => main.Job.IsRunning, 5000));

        Assert.True(page.SettingsCommand.CanExecute(null));
        Assert.True(page.RefreshCommand.CanExecute(null));
        Assert.False(page.RestoreCommand.CanExecute(null));
        Assert.False(page.SaveFileCommand.CanExecute(null));
        await page.SettingsCommand.ExecuteAsync();
        var settings = Assert.IsType<SetupViewModel>(main.Current);
        Assert.True(main.Job.IsRunning);
        Assert.NotNull(main.CloseQuestion);
        await settings.BackCommand.ExecuteAsync();
        Assert.False(((TimelineViewModel)main.Current!).BackUpCommand.CanExecute(null));
        await main.ShowSetupAsync(SetupMode.Settings);

        release.Set();
        await run;
        Assert.False(main.Job.IsRunning);
        Assert.Null(main.CloseQuestion);
        Assert.Equal("Backup finished.", main.Current!.Message);
    }

    [Fact]
    public async Task An_automatic_backup_is_shown_and_can_be_stopped()
    {
        var service = Make.SetUpService();
        var main = Make.Window(service);
        await main.StartAsync();
        service.Elsewhere = new BackupProgress(25, 100, "photo.jpg");
        await main.Job.LookAsync();
        var page = (TimelineViewModel)main.Current!;
        Assert.Equal((true, 25.0, "photo.jpg"), (main.Job.IsRunning, main.Job.Percent, main.Job.CurrentItem));
        Assert.False(page.BackUpCommand.CanExecute(null));
        // Closing the window doesn't touch it.
        Assert.Null(main.CloseQuestion);

        main.Job.CancelCommand.Execute(null);
        Assert.True(service.StoppedElsewhere);
        service.Elsewhere = null;
        await main.Job.LookAsync();
        await main.Reacting;
        Assert.False(main.Job.IsRunning);
        Assert.True(page.BackUpCommand.CanExecute(null));
        Assert.Equal("Backup cancelled. Your earlier backups are safe.", page.Message);
    }

    [Fact]
    public async Task Getting_ready_names_its_step_and_a_standstill_is_said()
    {
        var service = Make.SetUpService();
        var clock = new MovingClock(Start);
        var main = new MainViewModel(Make.Window(service).Host with { Clock = clock });
        await main.StartAsync();
        service.Elsewhere = new BackupProgress(0, 0, "") { Phase = BackupPhase.Preparing, Step = "Reading the list of saved pieces", FilesDone = 125_000 };
        await main.Job.LookAsync();
        Assert.True(main.Job.IsIndeterminate);
        Assert.Equal(("Reading the list of saved pieces: 125,000", "-"), (main.Job.LeftText, main.Job.FilesText));
        clock.Now = Start.AddMinutes(3);
        await main.Job.LookAsync();
        Assert.StartsWith("Nothing has moved for 3 min", main.Job.LeftText);
        service.Elsewhere = service.Elsewhere with { FilesDone = 130_000 };
        await main.Job.LookAsync();
        Assert.Equal("Reading the list of saved pieces: 130,000", main.Job.LeftText);
    }

    private sealed class MovingClock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public async Task Measuring_the_backups_makes_way_for_a_backup()
    {
        var service = Make.SetUpService();
        service.Remembered = new(Guid.Empty, "Disk", @"E:\", 1, 2, Start, null, null, []);
        using var stopped = new ManualResetEventSlim();
        service.Measure = cancel =>
        {
            if (cancel.WaitHandle.WaitOne(5000)) stopped.Set();
            return null;
        };
        var main = Make.Window(service);
        await main.StartAsync();
        service.Elsewhere = new BackupProgress(0, 0, "") { Phase = BackupPhase.Preparing };
        await main.Job.LookAsync();
        Assert.True(stopped.Wait(3000));
    }

    [Fact]
    public void Small_files_move_the_bar_and_give_a_time_left()
    {
        var pace = new BackupPace(CultureInfo.GetCultureInfo("en-GB"));
        pace.Add(new BackupProgress(0, 0, "") { Phase = BackupPhase.Scanning, FilesDone = 1200, StartedUtc = Start }, Start);
        Assert.Equal("Looking for files, 1,200 found", pace.Describe(Start));
        Assert.Equal("", pace.PercentText);
        for (var second = 0; second <= 20; second++)
            pace.Add(new BackupProgress(second * 1000, 100_000_000_000, "a") { FilesDone = second * 100, FilesTotal = 200_000, StartedUtc = Start }, Start.AddSeconds(second));
        Assert.InRange(pace.Percent, 0.4, 0.7);
        Assert.Equal("2,000 of 200,000 files  ·  100 files/s  ·  about 1 h 4 min left  ·  20 s so far", pace.Describe(Start.AddSeconds(20)));
        Assert.True(pace.Describe(Start.AddSeconds(20), isShort: true).Length < 110);
    }

    [Fact]
    public void Large_files_show_their_speed()
    {
        var pace = new BackupPace(CultureInfo.GetCultureInfo("en-GB"));
        for (var second = 0; second <= 10; second++)
            pace.Add(new BackupProgress(second * (60L << 20), 6000L << 20, "a") { FilesTotal = 1 }, Start.AddSeconds(second));
        Assert.Contains("60 MB/s  ·  about 1 min left", pace.Describe(Start.AddSeconds(10)));
    }
}
