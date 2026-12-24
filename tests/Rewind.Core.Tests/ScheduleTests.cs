using System.Xml.Linq;
using Rewind.Core.Apps;
using Rewind.Core.Schedule;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class ScheduleTests : IDisposable
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static readonly DateTime Now = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private const string Exe = @"C:\Program Files\Tom & Jerry\Rewind.exe";

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>Stands in for schtasks, so no real task is ever touched.</summary>
    private sealed class FakeRunner(params int[] exitCodes) : IProcessRunner
    {
        private readonly Queue<int> _codes = new(exitCodes);
        public List<(string Exe, string[] Args)> Calls { get; } = [];
        public byte[]? Xml { get; private set; }

        public ProcessResult Run(string exe, IReadOnlyList<string> args, CancellationToken cancel)
        {
            Calls.Add((exe, [.. args]));
            var at = args.ToList().IndexOf("/XML");
            if (at >= 0) Xml = File.ReadAllBytes(args[at + 1]);
            return new ProcessResult(_codes.TryDequeue(out var code) ? code : 0, "");
        }
    }

    [Fact]
    public void Config_round_trips_non_english_paths()
    {
        var folder = Path.Combine(_temp.Path, "not yet there");
        var id = Guid.NewGuid();
        new AppConfig(id, @"E:\", [@"D:\Fotos\Año nuevo", @"D:\写真"], 24).Save(folder);
        var loaded = AppConfig.Load(folder)!;
        Assert.Equal(id, loaded.RepositoryId);
        Assert.Equal(@"E:\", loaded.LastDestination);
        Assert.Equal([@"D:\Fotos\Año nuevo", @"D:\写真"], loaded.ExtraFolders);
        Assert.Equal(24, loaded.EveryHours);
        Assert.Equal(["config.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public void Config_save_replaces_the_old_one()
    {
        new AppConfig(Guid.NewGuid(), @"E:\", [], 24).Save(_temp.Path);
        new AppConfig(Guid.NewGuid(), @"F:\", [], 0).Save(_temp.Path);
        Assert.Equal(@"F:\", AppConfig.Load(_temp.Path)!.LastDestination);
    }

    [Fact]
    public void Config_without_extra_folders_loads_an_empty_list()
    {
        _temp.File("config.json", $$"""{"RepositoryId":"{{Guid.NewGuid()}}","LastDestination":"E:\\","EveryHours":24}""");
        Assert.Empty(AppConfig.Load(_temp.Path)!.ExtraFolders);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("")]
    public void Unreadable_config_loads_as_null(string content)
    {
        _temp.File("config.json", content);
        Assert.Null(AppConfig.Load(_temp.Path));
    }

    [Fact]
    public void Missing_config_loads_as_null() => Assert.Null(AppConfig.Load(Path.Combine(_temp.Path, "nowhere")));

    [Fact]
    public void Config_in_use_loads_as_null()
    {
        new AppConfig(Guid.NewGuid(), @"E:\", [], 24).Save(_temp.Path);
        using var held = new FileStream(Path.Combine(_temp.Path, "config.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Null(AppConfig.Load(_temp.Path));
    }

    [Fact]
    public void Drive_is_found_after_its_letter_changes()
    {
        var before = _temp.Folder("E");
        var after = _temp.Folder("F");
        var id = Repository.Create(before).Id;
        Directory.Move(Repository.FolderIn(before), Repository.FolderIn(after));
        var found = DestinationFinder.Find(id, [before, after])!;
        Assert.Equal(id, found.Id);
        Assert.Equal(Repository.FolderIn(after), found.Folder);
    }

    [Fact]
    public void A_different_rewind_drive_is_not_accepted()
    {
        var other = _temp.Folder("other");
        Repository.Create(other);
        Assert.Null(DestinationFinder.Find(Guid.NewGuid(), [other]));
    }

    [Fact]
    public void Damaged_and_newer_candidates_do_not_stop_the_search()
    {
        _temp.File(@"damaged\Rewind Backups\repo.json", "garbage");
        _temp.File(@"empty\Rewind Backups\repo.json", "null");
        _temp.File(@"newer\Rewind Backups\repo.json", $$"""{"Id":"{{Guid.NewGuid()}}","FormatVersion":99}""");
        var good = _temp.Folder("good");
        var id = Repository.Create(good).Id;
        string[] candidates = [.. new[] { "damaged", "empty", "newer" }.Select(n => Path.Combine(_temp.Path, n)), "bad\0path", good];
        Assert.Equal(id, DestinationFinder.Find(id, candidates)!.Id);
    }

    [Fact]
    public void Drive_roots_leave_out_the_windows_drive()
    {
        var windows = Path.GetPathRoot(Environment.SystemDirectory)!;
        Assert.All(DestinationFinder.DriveRoots(), root =>
        {
            Assert.EndsWith(@"\", root);
            Assert.NotEqual(windows, root, StringComparer.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData(24, true)]
    [InlineData(23, false)]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    public void Due_after_a_day_or_when_the_clock_was_wrong(int hoursAgo, bool due) =>
        Assert.Equal(due, BackupSchedule.IsDue(Now.AddHours(-hoursAgo), Now, TimeSpan.FromHours(24)));

    [Theory]
    [InlineData(1, 58, true)] // the hourly check never lands on the exact second
    [InlineData(1, 30, false)]
    [InlineData(6, 5 * 60, false)]
    [InlineData(6, 6 * 60, true)]
    [InlineData(72, 71 * 60, false)]
    [InlineData(72, 72 * 60, true)]
    public void Follows_the_chosen_interval(int everyHours, int minutesAgo, bool due) =>
        Assert.Equal(due, BackupSchedule.IsDue(Now.AddMinutes(-minutesAgo), Now, TimeSpan.FromHours(everyHours)));

    [Fact]
    public void Due_when_there_is_no_backup() => Assert.True(BackupSchedule.IsDue(null, Now, TimeSpan.FromHours(24)));

    private static string[] Names(XElement element) => [.. element.Elements().Select(e => e.Name.LocalName)];

    private static string Value(XElement element, string name) => element.Element(Ns + name)!.Value;

    [Fact]
    public void Task_xml_has_the_right_elements_in_schema_order()
    {
        var xml = BackupSchedule.TaskXml(Exe, Sid);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"UTF-16\"?>", xml);
        var task = XDocument.Parse(xml).Root!;
        Assert.Equal(Ns + "Task", task.Name);
        Assert.Equal("1.2", task.Attribute("version")!.Value);
        Assert.Equal(["Triggers", "Principals", "Settings", "Actions"], Names(task));

        var triggers = task.Element(Ns + "Triggers")!;
        Assert.Equal(["LogonTrigger", "TimeTrigger"], Names(triggers));
        var logon = triggers.Element(Ns + "LogonTrigger")!;
        // triggerBaseType is an ordered sequence, followed by what the trigger type adds
        Assert.Equal(["Enabled", "UserId", "Delay"], Names(logon));
        Assert.Equal(Sid, Value(logon, "UserId"));
        Assert.Equal("PT1M", Value(logon, "Delay"));
        var time = triggers.Element(Ns + "TimeTrigger")!;
        Assert.Equal(["Enabled", "StartBoundary", "Repetition"], Names(time));
        Assert.True(DateTime.Parse(Value(time, "StartBoundary"), System.Globalization.CultureInfo.InvariantCulture) < Now);
        var repetition = time.Element(Ns + "Repetition")!;
        Assert.Equal(["Interval", "StopAtDurationEnd"], Names(repetition)); // no Duration means for ever
        Assert.Equal("PT1H", Value(repetition, "Interval"));

        var principal = task.Element(Ns + "Principals")!.Element(Ns + "Principal")!;
        Assert.Equal(["UserId", "LogonType", "RunLevel"], Names(principal));
        Assert.Equal(Sid, Value(principal, "UserId"));
        Assert.Equal("InteractiveToken", Value(principal, "LogonType"));
        Assert.Equal("HighestAvailable", Value(principal, "RunLevel"));

        var settings = task.Element(Ns + "Settings")!;
        Assert.Equal(
            [
                "MultipleInstancesPolicy=IgnoreNew", "DisallowStartIfOnBatteries=false", "StopIfGoingOnBatteries=false",
                "StartWhenAvailable=true", "Enabled=true", "Hidden=false", "ExecutionTimeLimit=PT0S", "Priority=7",
            ],
            settings.Elements().Select(e => $"{e.Name.LocalName}={e.Value}"));

        var actions = task.Element(Ns + "Actions")!;
        Assert.Equal(principal.Attribute("id")!.Value, actions.Attribute("Context")!.Value);
        var exec = actions.Element(Ns + "Exec")!;
        Assert.Equal(["Command", "Arguments"], Names(exec));
        Assert.Equal(Exe, Value(exec, "Command"));
        Assert.Equal("--background", Value(exec, "Arguments"));
    }

    [Fact]
    public void Special_characters_in_the_path_are_escaped() =>
        Assert.Contains("Tom &amp; Jerry", BackupSchedule.TaskXml(Exe, Sid));

    [Fact]
    public void Register_gives_schtasks_a_utf16_file_and_deletes_it()
    {
        var runner = new FakeRunner();
        new BackupSchedule(runner).Register(Exe, Sid);
        var (exe, args) = Assert.Single(runner.Calls);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), exe);
        Assert.Equal(["/Create", "/TN", "Rewind Backup", "/XML", args[4], "/F"], args);
        Assert.Equal(new byte[] { 0xFF, 0xFE }, runner.Xml![..2]);
        Assert.Equal(BackupSchedule.TaskXml(Exe, Sid), System.Text.Encoding.Unicode.GetString(runner.Xml[2..]));
        Assert.False(File.Exists(args[4]));
    }

    [Fact]
    public void Register_failure_throws_and_still_deletes_the_file()
    {
        var runner = new FakeRunner(1);
        var error = Assert.Throws<InvalidOperationException>(() => new BackupSchedule(runner).Register(Exe, Sid));
        Assert.Equal("Windows didn't accept the backup schedule.", error.Message);
        Assert.False(File.Exists(runner.Calls[0].Args[4]));
    }

    [Fact]
    public void Nothing_can_swap_the_file_while_schtasks_reads_it()
    {
        var runner = new TamperingRunner();
        new BackupSchedule(runner).Register(Exe, Sid);
        Assert.True(runner.WasBlocked);
    }

    private sealed class TamperingRunner : IProcessRunner
    {
        public bool WasBlocked { get; private set; }
        public ProcessResult Run(string exe, IReadOnlyList<string> args, CancellationToken cancel)
        {
            Assert.NotEmpty(File.ReadAllBytes(args[4]));
            WasBlocked = Record.Exception(() => File.WriteAllText(args[4], "evil")) is IOException
                && Record.Exception(() => File.Move(args[4], args[4] + "x")) is IOException;
            return new ProcessResult(0, "");
        }
    }

    [Fact]
    public void Remove_deletes_the_task()
    {
        var runner = new FakeRunner();
        new BackupSchedule(runner).Remove();
        var (exe, args) = Assert.Single(runner.Calls);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), exe);
        Assert.Equal(["/Delete", "/TN", "Rewind Backup", "/F"], args);
    }

    [Fact]
    public void Remove_ignores_a_task_that_does_not_exist()
    {
        var runner = new FakeRunner(1, 1);
        new BackupSchedule(runner).Remove();
        Assert.Equal(["/Query", "/TN", "Rewind Backup"], runner.Calls[1].Args);
    }

    [Fact]
    public void Remove_says_so_when_the_task_is_still_there()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new BackupSchedule(new FakeRunner(1, 0)).Remove());
        Assert.Equal("Windows didn't remove the backup schedule.", error.Message);
    }
}
