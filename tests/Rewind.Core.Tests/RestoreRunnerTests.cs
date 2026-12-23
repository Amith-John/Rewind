using Rewind.Core.Apps;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Scan;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class RestoreRunnerTests : IDisposable
{
    private const string Rules = """[{"wingetIds":["Discord.Discord"],"names":[],"folders":["%APPDATA%\\discord"],"registryKeys":[],"processes":["Discord"],"signIn":true}]""";

    private readonly BackupFixture _pc = new();
    private readonly FakeWinget _winget = new();
    private readonly FakeCloser _closer = new();
    private readonly string _state;
    private readonly string _undo;
    private readonly string _settings;
    private readonly string _document;
    private readonly Snapshot _snapshot;

    private sealed class FakeCloser : IAppCloser
    {
        public List<string> Asked { get; } = [];
        public List<string> StillOpen { get; } = [];
        public IReadOnlyList<string> Close(IReadOnlyList<string> names, (DateTime FromUtc, DateTime ToUtc)? installed)
        {
            Asked.AddRange(names);
            return StillOpen;
        }
    }

    private sealed class Steps(Action<string> onStep) : IProgress<string>
    {
        public void Report(string value) => onStep(value);
    }

    public RestoreRunnerTests()
    {
        _state = _pc.Temp.Folder("state");
        _undo = _pc.Temp.Folder("undo");
        _settings = _pc.File(@"AppData\Roaming\discord\settings.json", "old settings");
        _document = _pc.File(@"Documents\letter.txt", "old letter");
        _pc.File("loose.txt", "loose");
        _pc.File(@"AppData\Roaming\Other\x.ini", "other");
        InstalledApp[] apps =
        [
            new("Discord", "1.0", "Discord Inc.", null, "Discord.Discord", "winget", false),
            new("Handmade", "1.0", "Someone", null, null, null, false),
            new("Git", "2.0", "Git", null, "Git.Git", "winget", false),
        ];
        var scanner = new FileScanner(ExclusionRules.Default(), _pc.Tokens, [_pc.Repo.Folder]);
        _snapshot = new BackupEngine(_pc.Repo, scanner, _pc.Tokens, _ => new LiveFiles(), _pc.Clock)
            .Run(new BackupRequest([_pc.Profile], apps, null), null, default);
    }

    public void Dispose() => _pc.Dispose();

    private RestoreRunner Runner() => new(_pc.Repo, _pc.Tokens, AppSettingsMatcher.FromJson(Rules),
        new AppInstaller(new WingetClient(_winget), _winget), _closer, _state, _undo, _pc.Clock);

    private RestoreSelection Select(string[]? apps = null, string[]? settings = null, string[]? folders = null,
        OverwriteRule rule = OverwriteRule.KeepNewer, bool accepted = true) =>
        new(_snapshot.Id, apps ?? [], settings ?? [], folders ?? [], [], rule, accepted);

    private RestoreReport Run(RestoreSelection selection, Action<string>? onStep = null) =>
        Runner().Run(selection, new Steps(onStep ?? (_ => { })), default);

    private void WipePc()
    {
        Directory.Delete(_pc.Profile, true);
        Directory.CreateDirectory(_pc.Profile);
    }

    [Fact]
    public void Brings_apps_settings_and_files_back_to_an_empty_pc()
    {
        WipePc();
        var report = Run(Select(["Discord", "Git"], ["Discord"], [@"%USERPROFILE%\Documents"]));
        Assert.Equal("old settings", File.ReadAllText(_settings));
        Assert.Equal("old letter", File.ReadAllText(_document));
        Assert.Equal(2, _winget.Installs.Count);
        Assert.Empty(report.Failed);
        Assert.Contains(report.SignInAgain, line => line.Item == "Discord");
        Assert.False(File.Exists(Path.Combine(_pc.Profile, "loose.txt")));
    }

    [Fact]
    public void Installs_first_then_settings_then_files()
    {
        var steps = new List<string>();
        Run(Select(["Discord"], ["Discord"], [@"%USERPROFILE%\Documents"]), steps.Add);
        Assert.Equal(["Installing Discord", "Restoring Discord's settings", "Restoring Documents"], steps);
    }

    [Fact]
    public void Apps_are_not_installed_without_accepting_the_terms()
    {
        Assert.Throws<InvalidOperationException>(() => Run(Select(["Discord"], accepted: false)));
        Assert.Empty(_winget.Installs);
    }

    [Fact]
    public void Missing_winget_stops_before_any_change()
    {
        _winget.Missing = true;
        WipePc();
        var error = Assert.Throws<InvalidOperationException>(() => Run(Select(["Discord"], folders: [@"%USERPROFILE%\Documents"])));
        Assert.Equal("Update App Installer from the Microsoft Store, then try again.", error.Message);
        Assert.False(File.Exists(_document));
    }

    [Fact]
    public void Missing_winget_does_not_matter_when_no_apps_are_chosen()
    {
        _winget.Missing = true;
        WipePc();
        Run(Select(folders: [@"%USERPROFILE%\Documents"]));
        Assert.True(File.Exists(_document));
    }

    [Fact]
    public void App_to_install_by_hand_is_listed_and_the_rest_carries_on()
    {
        var report = Run(Select(["Handmade", "Git"]));
        Assert.Equal(new ReportLine("Handmade", "Download it from Someone's website."), Assert.Single(report.InstallByHand));
        Assert.Contains(report.Restored, line => line.Item == "Git");
    }

    [Fact]
    public void One_failed_install_does_not_stop_the_rest()
    {
        _winget.OnInstall = line => line.Contains("Discord") ? 0x80004005 : 0;
        WipePc();
        var report = Run(Select(["Discord", "Git"], ["Discord"]));
        Assert.Contains(report.Failed, line => line.Item == "Discord");
        Assert.Contains(report.Restored, line => line.Item == "Git");
        Assert.Equal("old settings", File.ReadAllText(_settings));
    }

    [Fact]
    public void Settings_replace_the_newer_ones_a_fresh_install_just_wrote()
    {
        File.WriteAllText(_settings, "fresh defaults");
        File.SetLastWriteTimeUtc(_settings, DateTime.UtcNow.AddHours(1));
        Run(Select(settings: ["Discord"]));
        Assert.Equal("old settings", File.ReadAllText(_settings));
    }

    [Fact]
    public void App_that_stays_open_keeps_its_settings()
    {
        File.WriteAllText(_settings, "in use");
        _closer.StillOpen.Add("Discord");
        var report = Run(Select(settings: ["Discord"]));
        Assert.Equal("in use", File.ReadAllText(_settings));
        Assert.Equal("Discord", Assert.Single(report.Failed).Item);
    }

    [Fact]
    public void Newer_personal_file_is_kept()
    {
        File.WriteAllText(_document, "new letter, just edited");
        File.SetLastWriteTimeUtc(_document, DateTime.UtcNow.AddHours(1));
        var report = Run(Select(folders: [@"%USERPROFILE%\Documents"]));
        Assert.Equal("new letter, just edited", File.ReadAllText(_document));
        Assert.Single(report.Kept);
    }

    [Fact]
    public void Loose_files_and_other_app_settings_can_be_chosen_on_their_own()
    {
        WipePc();
        Run(Select(folders: [SnapshotFolders.LooseFiles, SnapshotFolders.OtherAppSettings]));
        Assert.True(File.Exists(Path.Combine(_pc.Profile, "loose.txt")));
        Assert.True(File.Exists(Path.Combine(_pc.Profile, @"AppData\Roaming\Other\x.ini")));
        Assert.False(File.Exists(_settings));
        Assert.False(File.Exists(_document));
    }

    [Fact]
    public void Stopped_restore_continues_without_repeating_finished_steps()
    {
        WipePc();
        var selection = Select(["Discord", "Git"], ["Discord"], [@"%USERPROFILE%\Documents"]);
        Assert.Throws<OperationCanceledException>(() => Run(selection, step =>
        {
            if (step == "Installing Git") throw new OperationCanceledException();
        }));
        var unfinished = RestoreRunner.FindUnfinished(_state);
        Assert.Equal(selection.SnapshotId, unfinished!.SnapshotId);

        _winget.Installs.Clear();
        var report = Run(unfinished);
        Assert.Contains("Git.Git", Assert.Single(_winget.Installs));
        Assert.Contains(report.Restored, line => line.Item == "Discord");
        Assert.Null(RestoreRunner.FindUnfinished(_state));
        Assert.Single(Directory.GetDirectories(_undo));
    }

    [Fact]
    public void Too_little_space_refuses_before_any_change()
    {
        WipePc();
        var runner = Runner();
        runner.FreeSpace = _ => 1;
        var error = Assert.Throws<InvalidOperationException>(() =>
            runner.Run(Select(["Discord"], folders: [@"%USERPROFILE%\Documents"]), new Steps(_ => { }), default));
        Assert.Matches(@"^This PC needs .+ more free space\.$", error.Message);
        Assert.Empty(_winget.Installs);
        Assert.False(File.Exists(_document));
    }

    [Fact]
    public void Preview_counts_without_changing_anything()
    {
        File.WriteAllText(_settings, "fresh defaults!");
        File.Delete(_document);
        var preview = Runner().Preview(Select(["Discord", "Handmade"], ["Discord"], [@"%USERPROFILE%\Documents"]));
        Assert.Equal((1, 1, 0), (preview.FilesToReplace, preview.FilesToAdd, preview.NewerFilesKept));
        Assert.Equal(["Discord"], preview.Installs);
        Assert.Equal("Handmade", Assert.Single(preview.ByHand).Item);
        Assert.Equal("fresh defaults!", File.ReadAllText(_settings));
        Assert.False(File.Exists(_document));
        Assert.Empty(_closer.Asked);
    }

    [Fact]
    public void Whole_restore_can_be_undone()
    {
        File.WriteAllText(_settings, "mine now");
        Run(Select(settings: ["Discord"]));
        new UndoStore(Assert.Single(Directory.GetDirectories(_undo))).UndoAll();
        Assert.Equal("mine now", File.ReadAllText(_settings));
    }
}
