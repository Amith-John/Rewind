using Microsoft.Win32;
using Rewind.App.Shell;
using Rewind.App.ViewModels;
using Rewind.Core.Service;

namespace Rewind.App.Tests;

public sealed class FileAndPasswordTests
{
    private const string File = @"D:\mine.rewind";

    private static async Task<TimelineViewModel> Home(FakeService service, FakeDialogs dialogs)
    {
        var main = Make.Window(service, dialogs);
        await main.ShowHomeAsync();
        return (TimelineViewModel)main.Current!;
    }

    [Fact]
    public async Task Saving_a_new_file_shows_its_recovery_key()
    {
        var (service, dialogs) = (Make.SetUpService(), new FakeDialogs { File = File, Chosen = new("secret words") });
        var page = await Home(service, dialogs);
        await page.SaveFileCommand.ExecuteAsync();
        Assert.Equal((File, (string?)null), service.SavedTo);
        Assert.Equal(("secret words", "KEY"), (service.NewPassword, service.UsedKey!.RecoveryKey));
        Assert.Equal("KEY", dialogs.RecoveryKey);
        Assert.Equal($"Added 2 backups to {File}.", page.Message);
    }

    [Fact]
    public async Task Saving_to_the_same_file_again_asks_nothing()
    {
        var (service, dialogs) = (Make.SetUpService(), new FakeDialogs { File = File });
        service.Places[File] = new(BackupsHere.Open, false);
        await (await Home(service, dialogs)).SaveFileCommand.ExecuteAsync();
        Assert.Equal((File, (string?)null), service.SavedTo);
        Assert.Equal(0, dialogs.Asked);
    }

    [Fact]
    public async Task A_wrong_password_is_asked_for_again_and_giving_up_saves_nothing()
    {
        var (service, dialogs) = (Make.SetUpService(), new FakeDialogs { File = File, Passwords = new(["wrong", "right"]) });
        service.Places[File] = new(BackupsHere.NeedsPassword, true);
        service.RightPassword = "right";
        var page = await Home(service, dialogs);
        await page.SaveFileCommand.ExecuteAsync();
        Assert.Equal((File, "right"), service.SavedTo);
        Assert.Null(dialogs.RecoveryKey);

        service.SavedTo = null;
        dialogs.Passwords = new(["wrong"]);
        await page.SaveFileCommand.ExecuteAsync();
        Assert.Null(service.SavedTo);
    }

    [Fact]
    public async Task Closing_the_password_box_makes_no_file()
    {
        var (service, dialogs) = (Make.SetUpService(), new FakeDialogs { File = File, Chosen = null });
        await (await Home(service, dialogs)).SaveFileCommand.ExecuteAsync();
        Assert.Null(service.SavedTo);
    }

    [Fact]
    public async Task Set_up_with_encryption_uses_the_password_and_shows_the_key()
    {
        var (service, dialogs) = (new FakeService(), new FakeDialogs { Chosen = new("secret words") });
        var main = Make.Window(service, dialogs);
        await main.ShowSetupAsync(SetupMode.SetUp);
        var setup = (SetupViewModel)main.Current!;
        setup.Selected = setup.Choices[0];
        await setup.Checking;
        Assert.True(setup.CanEncrypt && setup.IsEncryptionAWarning);
        setup.Encrypt = true;
        Assert.Contains("nobody can open", setup.EncryptionWarning);
        await setup.ContinueCommand.ExecuteAsync();
        Assert.Equal("secret words", service.NewPassword);
        Assert.Equal("KEY", dialogs.RecoveryKey);
        Assert.Equal("KEY", service.UsedKey!.RecoveryKey);
        Assert.IsType<TimelineViewModel>(main.Current);
    }

    [Fact]
    public async Task The_recovery_key_is_shown_before_anything_is_written_and_a_failed_set_up_looks_at_the_place_again()
    {
        var (service, dialogs) = (new FakeService(), new FakeDialogs { Chosen = new("secret words") });
        string? shownBefore = null;
        service.WhenSettingUp = () =>
        {
            shownBefore = dialogs.RecoveryKey;
            service.Places[@"E:\"] = new(BackupsHere.Open, true);
            throw new InvalidOperationException("Windows didn't accept the backup schedule.");
        };
        var main = Make.Window(service, dialogs);
        await main.ShowSetupAsync(SetupMode.SetUp);
        var setup = (SetupViewModel)main.Current!;
        setup.Selected = setup.Choices[0];
        await setup.Checking;
        setup.Encrypt = true;
        await setup.ContinueCommand.ExecuteAsync();
        Assert.Equal("KEY", shownBefore);
        Assert.Equal("Windows didn't accept the backup schedule.", setup.Message);
        // Trying again uses the backups just made, with the key already shown.
        Assert.False(setup.CanEncrypt);
        service.WhenSettingUp = () => { };
        await setup.ContinueCommand.ExecuteAsync();
        Assert.Null(service.UsedKey);
        Assert.Equal(1, dialogs.Asked);
    }

    [Fact]
    public async Task Continuing_a_stopped_restore_opens_its_file_first()
    {
        var service = new FakeService
        {
            RightPassword = "right", Needs = File,
            Interrupted = new RestoreSelection("s1", [], [], [], [], Rewind.Core.Restore.OverwriteRule.KeepNewer, false),
        };
        service.Places[File] = new(BackupsHere.NeedsPassword, true);
        var main = Make.Window(service, new FakeDialogs { Passwords = new(["right"]) });
        await main.StartAsync();
        await ((WelcomeViewModel)main.Current!).Unfinished.ContinueCommand.ExecuteAsync();
        Assert.Equal(File, service.State.Destination);
        Assert.IsType<RestoreViewModel>(main.Current);
    }

    [Fact]
    public async Task Existing_backups_cannot_be_encrypted_and_a_tick_made_earlier_is_ignored()
    {
        var (service, dialogs) = (new FakeService(), new FakeDialogs());
        service.Destinations.Add(new(@"F:\", "Other (F:)", 1, 2, true));
        service.Places[@"F:\"] = new(BackupsHere.Open, false);
        var main = Make.Window(service, dialogs);
        await main.ShowSetupAsync(SetupMode.SetUp);
        var setup = (SetupViewModel)main.Current!;
        setup.Selected = setup.Choices[0];
        await setup.Checking;
        setup.Encrypt = true;
        setup.Selected = setup.Choices[1];
        await setup.Checking;
        Assert.False(setup.CanEncrypt);
        Assert.StartsWith("Backups are not encrypted.", setup.EncryptionWarning);
        await setup.ContinueCommand.ExecuteAsync();
        Assert.Null(service.NewPassword);
        Assert.Equal(0, dialogs.Asked);
    }

    [Fact]
    public async Task A_file_can_be_opened_to_restore_from()
    {
        var (service, dialogs) = (new FakeService { RightPassword = "right" }, new FakeDialogs { File = File, Passwords = new(["no", "right"]) });
        service.Places[File] = new(BackupsHere.NeedsPassword, true);
        var main = Make.Window(service, dialogs);
        await main.ShowSetupAsync(SetupMode.Restore);
        var setup = (SetupViewModel)main.Current!;
        setup.OpenFileCommand.Execute(null);
        await setup.Checking;
        await setup.ContinueCommand.ExecuteAsync();
        Assert.True(main.RestoreOnly);
        Assert.Equal(2, dialogs.Asked);
    }

    [Fact]
    public async Task A_double_clicked_file_opens_at_once()
    {
        var service = Make.SetUpService();
        service.Places[File] = new(BackupsHere.Open, false);
        var main = Make.Window(service);
        await main.OpenFileAsync(File);
        Assert.True(main.RestoreOnly);
        Assert.False(((TimelineViewModel)main.Current!).SaveFileCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(@"D:\my backups\mine.REWIND", true)]
    [InlineData("--demo", false)]
    public void Command_line_finds_the_file(string first, bool isFile) => Assert.Equal(isFile ? first : null, LaunchOptions.Parse([first]).File);

    [Fact]
    public void Rewind_files_get_the_icon_and_open_with_rewind()
    {
        const string place = @"Software\RewindTests\FileType";
        using (var classes = Registry.CurrentUser.CreateSubKey(place))
        {
            Assert.True(FileType.Register(classes, @"C:\Apps\Rewind.exe"));
            Assert.False(FileType.Register(classes, @"C:\Apps\Rewind.exe"));
            Assert.Equal("Rewind.Backup", classes.OpenSubKey(".rewind")!.GetValue(null));
            Assert.Equal("\"C:\\Apps\\Rewind.exe\",0", classes.OpenSubKey(@"Rewind.Backup\DefaultIcon")!.GetValue(null));
            Assert.Equal("\"C:\\Apps\\Rewind.exe\" \"%1\"", classes.OpenSubKey(@"Rewind.Backup\shell\open\command")!.GetValue(null));
        }
        Registry.CurrentUser.DeleteSubKeyTree(place);
    }
}
