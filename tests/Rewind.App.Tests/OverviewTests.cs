using Rewind.App.Theme;
using Rewind.App.ViewModels;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.Tests;

/// <summary>The panels of the home page may only say what is known.</summary>
public sealed class OverviewTests
{
    private const long GB = 1L << 30;
    private static string Id(double hoursAgo) => Repository.IdFor(Make.Now.AddHours(-hoursAgo), "PC");
    private static HistoryInfo History(params BackupNote[] notes) => new(Guid.NewGuid(), "Sam's Backup", @"E:\", 600 * GB, 1000 * GB, Make.Now.AddDays(-3), 300 * GB, null, notes);
    private static Overview Show(double hoursAgo, int every, HistoryInfo? history = null, bool connected = true) =>
        Overview.Make(Make.Window(new FakeService()).Host, new ServiceStatus(@"E:\", connected, 600 * GB, 1000 * GB, hoursAgo < 0 ? null : Make.Now.AddHours(-hoursAgo), every),
            history, [], null, false);

    [Theory]
    [InlineData(4, 24, "You're protected")]
    [InlineData(25, 24, "You're protected")] // Put off for an hour.
    [InlineData(27, 24, "Backup due")]
    [InlineData(4, 1, "Backup due")]
    [InlineData(4, 0, "Backups are manual")]
    [InlineData(-1, 24, "No backup yet")]
    public void Protected_means_the_last_backup_fits_the_schedule(double hoursAgo, int every, string heading) => Assert.Equal(heading, Show(hoursAgo, every).Heading);

    [Fact]
    public void A_next_one_is_only_promised_with_a_schedule()
    {
        Assert.Equal("Last backup today 14:00. Next one tomorrow 14:00.", Show(4, 24).Subheading);
        Assert.DoesNotContain("Next one", Show(4, 0).Subheading);
    }

    [Fact]
    public void What_was_never_recorded_is_a_dash()
    {
        var page = Show(4, 24, History(new BackupNote(Id(4))));
        Assert.Equal(("-", "-", "-"), (page.NewData, page.TimeTaken, page.Speed));
        Assert.Equal(DayLevel.Unknown, page.Days.Single(day => day.IsToday).Level);
        Assert.Equal((0.3, 0.1), (page.BackupShare, page.OtherShare));
        Assert.Equal(("This PC 300 GB", "Other 100 GB", "Free 600 GB"), (page.BackupsText, page.OtherText, page.FreeLegend));
    }

    [Fact]
    public void Recorded_backups_show_their_size_time_and_speed()
    {
        var page = Show(4, 24, History(new BackupNote(Id(4), 10 * GB, 100), new BackupNote(Id(28), GB / 2, 10), new BackupNote(Id(24 * 100), GB, 10)));
        Assert.Equal(("10 GB", "1 min", "102 MB/s"), (page.NewData, page.TimeTaken, page.Speed));
        Assert.Equal(84, page.Days.Count);
        Assert.Equal(DayOfWeek.Monday, page.Days[0].Date.DayOfWeek);
        Assert.Equal([DayLevel.Little, DayLevel.Most], page.Days.Where(day => day.Level is not DayLevel.None and not DayLevel.Future).Select(day => day.Level));
        Assert.StartsWith("Backups on 2 of the last", page.DaysSpoken);
    }

    [Fact]
    public async Task Without_the_drive_the_remembered_dates_are_shown_and_it_is_noticed_again()
    {
        var service = Make.SetUpService();
        service.State = service.State with { Connected = false, LastBackupUtc = null };
        service.Remembered = History(new BackupNote(Id(72), GB, 10, 500, 20, 0), new BackupNote(Id(96)));
        var main = Make.Window(service);
        await main.StartAsync();
        var page = (TimelineViewModel)main.Current!;
        Assert.True(page.IsDisconnected);
        Assert.Equal(["1 GB", "-"], page.Dates.Select(date => date.Size));
        Assert.Equal("Drive · last seen 21 Dec", page.Overview.DriveCaption);
        Assert.Equal(("500", "20"), (page.Overview.Files, page.Overview.Apps));
        Assert.Contains("Last backup 21 Dec", page.Overview.ConnectText);
        Assert.False(page.RestoreCommand.CanExecute(null));
        Assert.Null(page.Message);

        service.State = service.State with { Connected = true, LastBackupUtc = Make.Now.AddHours(-4) };
        await page.LookForDriveAsync();
        Assert.False(page.IsDisconnected);
        Assert.Equal("You're protected", page.Overview.Heading);
    }

    [Fact]
    public async Task Sizes_follow_what_is_ticked_and_count_shared_files_once()
    {
        var service = Make.SetUpService(0, Make.App("Alpha"), Make.App("Beta"), Make.App("Gamma", settings: false));
        service.Sizes = [new(["Alpha"], 1L << 20), new(["Alpha", "Beta"], 4L << 20), new(["Beta"], 2L << 20)];
        var main = Make.Window(service);
        await main.StartAsync();
        var page = (TimelineViewModel)main.Current!;
        await page.Sizing;
        Assert.Equal(["5 MB", "6 MB", "-"], page.Apps.Select(row => row.Size));
        Assert.Contains("downloaded", page.Apps[2].Hint);
        page.Folders[0].IsTicked = false;
        Assert.Equal("3 of 3 apps selected  ·  7 MB", page.RestoreText);
        page.Apps[0].IsTicked = false;
        Assert.Equal("2 of 3 apps selected  ·  6 MB", page.RestoreText);
        page.Folders[0].IsTicked = true; // 1000 bytes.
        Assert.Equal("2 of 3 apps and 1 folder selected  ·  6 MB", page.RestoreText);
        foreach (var row in page.Apps) row.IsTicked = false;
        Assert.Equal("0 of 3 apps and 1 folder selected  ·  1,000 bytes", page.RestoreText);
    }

    [Fact]
    public void One_choice_sets_the_whole_schedule()
    {
        var schedule = new ScheduleViewModel { EveryHours = 24 };
        schedule.Pick = -1;
        Assert.Equal(0, schedule.EveryHours);
        schedule.Pick = 6;
        Assert.Equal((6, true), (schedule.EveryHours, schedule.IsOn));
        schedule.Pick = 0;
        Assert.True(schedule.ShowsCustom);
    }
}
