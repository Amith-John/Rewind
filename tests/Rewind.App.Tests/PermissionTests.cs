using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using Rewind.App.Shell;
using Rewind.App.ViewModels;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.Tests;

/// <summary>The window has no administrator rights. These check who does what instead, without ever making Windows ask.</summary>
public sealed class PermissionTests
{
    private static readonly RestoreSelection Everything = new("s1", ["Discord"], [], [@"%USERPROFILE%\Documents"], [], OverwriteRule.KeepNewer, true);
    private sealed class Ignore<T> : IProgress<T> { public List<T> Heard { get; } = []; public void Report(T value) { lock (Heard) Heard.Add(value); } }

    /// <summary>A window whose helper runs in this very program and uses a pretend service.</summary>
    private static WindowService Window(FakeService service, string? refuse = null, Func<Process>? pretend = null) =>
        new(new RewindService(new RewindOptions { ProtectState = false, StateFolder = Path.Combine(Path.GetTempPath(), "RewindTests", Guid.NewGuid().ToString("N")), DriveRoots = () => [] }), pipe =>
        {
            _ = Task.Run(async () =>
            {
                using var talk = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                await talk.ConnectAsync(5000);
                await AdminWork.ServeAsync(talk, () => service, refuse);
            });
            return pretend?.Invoke() ?? Process.GetCurrentProcess();
        });

    [Fact]
    public void A_restore_goes_through_the_helper_with_its_steps_report_and_undo()
    {
        var service = Make.SetUpService();
        service.Report.Restored.Add(new ReportLine("Discord", "Installed"));
        service.Points = [new UndoPoint(@"C:\undo\1", Make.Now)];
        var window = Window(service);
        var report = window.Restore(Everything, new Ignore<string>(), default);
        Assert.Equal("Discord", Assert.Single(report.Restored).Item);
        Assert.Equal((Everything.SnapshotId, "Discord", @"%USERPROFILE%\Documents"), (service.Restored!.SnapshotId, service.Restored.Apps[0], service.Restored.Folders[0]));
        Assert.Equal(service.Points[0], window.LastRestore());
        window.Undo(window.LastRestore()!);
        Assert.Equal(service.Points[0], service.Undone);
    }

    [Fact]
    public void Only_rewinds_own_undo_folders_can_be_undone()
    {
        var service = Make.SetUpService();
        Assert.Throws<InvalidOperationException>(() => Window(service).Undo(new UndoPoint(@"C:\Users\Public\planted", Make.Now)));
        Assert.Null(service.Undone);
    }

    [Fact]
    public void Saying_no_changes_nothing_and_says_so()
    {
        var window = new WindowService(new RewindService(new RewindOptions { ProtectState = false }), _ => throw new Win32Exception(1223));
        Assert.Equal(WindowService.Refused, Assert.Throws<InvalidOperationException>(() => window.SetUp(@"E:\", [], 24)).Message);
        Assert.Equal(WindowService.Refused, Assert.Throws<InvalidOperationException>(() => window.Restore(Everything, new Ignore<string>(), default)).Message);
        Assert.Null(window.LastRestore());
    }

    [Fact]
    public void Another_program_that_answers_first_is_told_nothing()
    {
        var service = Make.SetUpService();
        var error = Assert.Throws<InvalidOperationException>(() => Window(service, pretend: () => Process.GetProcessById(4)).SetUp(@"E:\", [], 24, password: "secret"));
        Assert.Contains("Another program", error.Message);
        Assert.Null(service.SetUpWith);
    }

    [Fact]
    public void Set_up_passes_everything_on_and_a_wrong_password_can_be_tried_again()
    {
        var service = Make.SetUpService();
        service.Places[@"E:\"] = new(BackupsHere.NeedsPassword, true);
        service.RightPassword = "right";
        var window = Window(service);
        Assert.Throws<WrongPasswordException>(() => window.SetUp(@"E:\", [@"D:\Games"], 6, password: "wrong"));
        window.SetUp(@"E:\", [@"D:\Games"], 6, new Rewind.Core.Schedule.CopyChoices(["Ansys"], []), "right");
        Assert.Equal((@"E:\", @"D:\Games", 6), (service.SetUpWith!.Value.Destination, service.SetUpWith.Value.Extra[0], service.SetUpWith.Value.EveryHours));
        Assert.Equal(["Ansys"], service.Copied!.Always);
        Assert.Equal("Sign in first.", Assert.Throws<InvalidOperationException>(() => Window(service, "Sign in first.").SetUp(@"E:\", [], 6)).Message);
    }

    [Fact]
    public void A_backup_by_the_helper_shows_progress_and_can_be_cancelled()
    {
        var service = Make.SetUpService();
        using var cancel = new CancellationTokenSource();
        service.Backup = (progress, stop) =>
        {
            progress.Report(new BackupProgress(25, 100, "photo.jpg") { FilesDone = 1, FilesTotal = 4 });
            cancel.Cancel();
            Assert.True(stop.WaitHandle.WaitOne(5000));
            stop.ThrowIfCancellationRequested();
        };
        var heard = new Ignore<BackupProgress>();
        Assert.ThrowsAny<OperationCanceledException>(() => Window(service).BackUpNow(heard, cancel.Token));
        Assert.Equal((25, 4), (heard.Heard[0].BytesDone, heard.Heard[0].FilesTotal));
    }

    [Fact]
    public void A_password_never_shows_up_when_a_request_is_written_out() =>
        Assert.DoesNotContain("secret", $"{new AdminRequest(AdminTask.SetUp, "x", "secret") { Password = "secret" }}");

    private static async Task<(MainViewModel Main, TimelineViewModel Page)> Home(FakeService service)
    {
        var main = Make.Window(service);
        await main.StartAsync();
        return (main, (TimelineViewModel)main.Current!);
    }

    [Fact]
    public async Task Back_up_now_leaves_it_to_rewind_near_the_clock()
    {
        var service = Make.SetUpService();
        (service.Asks, service.NearClock) = (true, BackgroundState.Ready);
        var (main, page) = await Home(service);
        Assert.False(page.BackUpAsks);
        await page.BackUpCommand.ExecuteAsync();
        Assert.Equal((1, 0), (service.AskedForBackup, service.Backups));
        Assert.True(main.Job.IsRunning);
        Assert.Null(main.CloseQuestion);
        await main.Job.LookAsync();
        Assert.True(main.Job.IsRunning); // Still waking up.

        service.Elsewhere = new BackupProgress(25, 100, "photo.jpg");
        await main.Job.LookAsync();
        Assert.Equal(25, main.Job.Percent);
        service.Elsewhere = null;
        service.State = service.State with { LastBackupUtc = Make.Now };
        await main.Job.LookAsync();
        await main.Reacting;
        Assert.Equal("Backup finished.", page.Message);
    }

    [Theory]
    [InlineData(BackgroundState.NotRunning, false)]
    [InlineData(BackgroundState.Older, true)]
    public async Task Without_it_the_window_backs_up_through_the_helper(BackgroundState state, bool older)
    {
        var service = Make.SetUpService();
        (service.Asks, service.NearClock, service.Older) = (true, state, older);
        var (_, page) = await Home(service);
        Assert.True(page.BackUpAsks);
        Assert.Equal(older, page.IsAutomaticOlder);
        await page.BackUpCommand.ExecuteAsync();
        Assert.Equal((0, 1), (service.AskedForBackup, service.Backups));
    }

    [Fact]
    public async Task A_refused_restore_stays_on_the_page_with_its_choices()
    {
        var service = Make.SetUpService(0, Make.App("Discord"));
        (service.Asks, service.RestoreFails) = (true, new InvalidOperationException(WindowService.Refused));
        var (main, page) = await Home(service);
        await page.RestoreCommand.ExecuteAsync();
        var restore = (RestoreViewModel)main.Current!;
        (restore.LicenceAccepted, restore.ReplaceEverything) = (true, true);
        await restore.Loading;
        Assert.True(restore.Asks);
        await restore.RestoreCommand.ExecuteAsync();
        Assert.Same(restore, main.Current);
        Assert.Equal((WindowService.Refused, true, true), (restore.Message, restore.LicenceAccepted, restore.ReplaceEverything));
        Assert.True(restore.RestoreCommand.CanExecute(null));
    }
}
