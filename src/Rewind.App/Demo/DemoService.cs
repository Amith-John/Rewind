using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.Demo;

/// <summary>Made-up data with pretend progress, so the window can be tried without touching anything real.</summary>
public sealed class DemoService : IRewindService
{
    private const long GB = 1L << 30, MB = 1L << 20;
    private readonly int _step;
    private readonly bool _disconnected;
    private string? _destination;
    private int _everyHours = 72;
    private RestoreSelection? _unfinished;
    private readonly List<DateTime> _backups;
    private readonly List<UndoPoint> _undo = [];

    /// <param name="stepMs">How long each pretend step takes.</param>
    public DemoService(int stepMs = 120, bool setUp = false, bool interrupted = false, bool disconnected = false)
    {
        _step = stepMs;
        _disconnected = disconnected;
        if (setUp) _destination = @"E:\";
        var today = DateTime.Today;
        var recent = today.AddHours(14).AddMinutes(5);
        if (recent > DateTime.Now) recent = DateTime.Now.AddMinutes(-5);
        _backups =
        [
            .. new[]
            {
                recent, today.AddDays(-1).AddHours(9.5), today.AddDays(-2).AddHours(14).AddMinutes(5),
                today.AddDays(-3).AddHours(20), today.AddDays(-10).AddHours(11), today.AddDays(-17).AddHours(18),
                today.AddDays(-45).AddHours(10), today.AddDays(-400).AddHours(16),
            }.Concat(Enumerable.Range(4, 70).Where(day => day % 7 is not (1 or 4) && day % 10 != 0).Select(day => today.AddDays(-day).AddHours(11.5)))
                .Select(time => time.ToUniversalTime()),
        ];
        // The drive has been away for a few days.
        if (disconnected) _backups.RemoveAll(time => time > DateTime.UtcNow.AddDays(-3));
        if (interrupted)
            _unfinished = new RestoreSelection(IdFor(_backups[1]), ["Discord", "Steam"], ["Discord", "Steam"],
                [@"%USERPROFILE%\Documents"], [], OverwriteRule.KeepNewer, true);
    }

    private static string IdFor(DateTime utc) => utc.ToString("yyyy-MM-ddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture);

    private void Pause(int times = 1) => Thread.Sleep(_step * times);

    public ServiceStatus Status() => new(_destination, _destination is not null && !_disconnected, 1433 * GB, 1863 * GB,
        _destination is null || _backups.Count == 0 ? null : _backups.Max(), _everyHours);

    public IReadOnlyList<DestinationChoice> FindDestinations()
    {
        Pause(2);
        return
        [
            new(@"E:\", "Seagate Backup Drive (E:)", 1433 * GB, 1863 * GB, true),
            new(@"F:\", "SanDisk memory stick (F:)", 41 * GB, 58 * GB, false),
            new(@"C:\", "Windows (C:)", 212 * GB, 953 * GB, false),
        ];
    }

    public string? WhyNotUsable(string destination) =>
        destination.StartsWith("C:", StringComparison.OrdinalIgnoreCase) ? "Choose a drive other than the one Windows is on." : null;

    private const string PretendRecoveryKey = "7K2M-QX9D-4HTV-B6NE-0RWP-J3GA-5YCS-8ZF1";
    private string? _file;

    public NewKey MakeKey(string password) => NewKey.Make(password) with { RecoveryKey = PretendRecoveryKey };
    public string? UnfinishedNeeds() => null;

    public void SetUp(string destination, IReadOnlyList<string> extraFolders, int everyHours, Rewind.Core.Schedule.CopyChoices? copies = null, string? password = null, NewKey? newKey = null, bool duringBackup = false)
    {
        Pause(3);
        (_destination, _everyHours) = (destination, everyHours);
    }

    // As on a real PC where Rewind near the clock isn't running.
    public bool AsksFirst => true;

    public PlaceInfo Inspect(string place) => new(place is @"E:\" || (_file is not null && place == _file) ? BackupsHere.Open : BackupsHere.None, false);
    public void CheckPassword(string file, string password) { }
    public string? LastSavedFile() => _file;

    public SavedFile SaveToFile(string path, string? password, NewKey? newKey, IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        Pretend(progress, cancel);
        var isNew = _file != path;
        _file = path;
        return new SavedFile(isNew ? _backups.Count : 0, 0);
    }

    public IReadOnlyList<CopyableApp> FindCopyableApps()
    {
        Pause(8);
        return [new("Ansys 2026 R1", @"C:\Program Files\ANSYS Inc", 85_441_335_289, true, null),
            new("Paint Studio", @"C:\Program Files\Paint Studio", 1_240_000_000, false, "It runs a background service, so a copy may not work.")];
    }

    private static readonly long[] New = [3482 * MB, 1229 * MB, 860 * MB, 3480 * MB, 2150 * MB, 5837 * MB, 940 * MB, 720 * MB];

    public HistoryInfo? History() => _destination is null ? null : new(Guid.Empty, "Sam's Backup", _destination, 1433 * GB, 1863 * GB, DateTime.UtcNow.AddDays(_disconnected ? -3 : 0), 286 * GB, null,
        [.. _backups.OrderDescending().Select((time, at) => new BackupNote(IdFor(time), New[at % New.Length], 42 + at * 7, 48_210 - at * 90, 34, 12))]);

    public void OpenBackups(string destination, string? password = null)
    {
        Pause(3);
        _destination = destination;
    }

    public void BackUpNow(IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        Pretend(progress, cancel);
        _backups.Add(DateTime.UtcNow);
    }

    private void Pretend(IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        var started = DateTime.UtcNow;
        foreach (var (step, count) in new[] { ("Listing your apps", 0), ("Reading the list of saved pieces", 125_000) })
        {
            progress.Report(new BackupProgress(0, 0, "") { Phase = BackupPhase.Preparing, Step = step, FilesDone = count, StartedUtc = started });
            cancel.WaitHandle.WaitOne(_step * 6);
            cancel.ThrowIfCancellationRequested();
        }
        progress.Report(new BackupProgress(0, 0, "") { Phase = BackupPhase.Scanning, FilesDone = 8_214, StartedUtc = started });
        cancel.WaitHandle.WaitOne(_step * 10);
        cancel.ThrowIfCancellationRequested();
        string[] files =
        [
            @"Documents\Tax return 2026.pdf", @"Pictures\Holiday\IMG_2041.jpg", @"Desktop\shopping list.txt",
            @"AppData\Roaming\discord\settings.json", @"Videos\Birthday.mp4", @"Music\Playlist.m3u",
        ];
        const long total = 3200 * MB;
        for (var i = 0; i <= 40; i++)
        {
            progress.Report(new BackupProgress(total * i / 40, total, files[i / 7]) { FilesDone = 9_069 * i / 40, FilesTotal = 9_069, StartedUtc = started });
            cancel.WaitHandle.WaitOne(_step * 2);
            cancel.ThrowIfCancellationRequested();
        }
    }

    public IReadOnlyList<SnapshotInfo> Timeline() => [.. _backups.OrderDescending().Select(time => new SnapshotInfo(IdFor(time), time))];

    public SnapshotDetails Details(string snapshotId)
    {
        Pause();
        var taken = _backups.First(time => IdFor(time) == snapshotId);
        return new SnapshotDetails(snapshotId, taken, "SAM-LAPTOP", "Sam",
        [
            App("7-Zip", "24.09", settings: false),
            App("Discord", "1.0.9180"),
            App("Google Chrome", "143.0"),
            App("Microsoft Office 2024", "16.0", install: false, howTo: "Sign in at office.com and choose Install Office."),
            App("OBS Studio", "32.0"),
            App("Spotify", "1.2.78"),
            App("Steam", "2.10"),
            App("Visual Studio Code", "1.108"),
            App("VLC media player", "3.0.21"),
            App("Wallpaper Engine", "2.7", install: false, guess: true, howTo: "Install it from your Steam library."),
            App("Microsoft .NET Desktop Runtime", "10.0.2", settings: false, runtime: true),
            App("Microsoft Visual C++ Redistributable", "14.44", settings: false, runtime: true),
            App("Microsoft Edge WebView2 Runtime", "143.0", settings: false, runtime: true),
        ],
        [
            new(@"%USERPROFILE%\Documents", "Documents", 6 * GB, 4210),
            new(@"%USERPROFILE%\Desktop", "Desktop", 340 * MB, 86),
            new(@"%USERPROFILE%\Downloads", "Downloads", 4 * GB, 512),
            new(@"%USERPROFILE%\Pictures", "Pictures", 7 * GB, 3980),
            new(@"%USERPROFILE%\Music", "Music", 890 * MB, 240),
            new(@"%USERPROFILE%\Videos", "Videos", 3 * GB, 41),
        ],
        ["Wallpaper and colours", "Taskbar pins", "File Explorer options", "Mouse and keyboard", "Your fonts"],
        [
            .. Enumerable.Range(1, 12).Select(i => new SkippedItem($@"C:\Users\Sam\Documents\Accounts\ledger {i}.xlsx",
                i % 3 == 0 ? "Windows didn't allow this file to be read" : "In use by another app")),
        ]) { FileCount = 48_210 };
    }

    public IReadOnlyList<AppShare> AppSizes(string snapshotId) =>
    [
        new(["Discord"], 412 * MB), new(["Google Chrome"], 1843 * MB), new(["Microsoft Office 2024"], 38 * MB), new(["OBS Studio"], 64 * MB), new(["Spotify"], 220 * MB),
        new(["Steam"], 1126 * MB), new(["Visual Studio Code"], 640 * MB), new(["VLC media player"], 2 * MB), new(["Wallpaper Engine"], 5427 * MB),
    ];

    private static AppInBackup App(string name, string version, bool install = true, bool settings = true, bool guess = false,
        bool runtime = false, string? howTo = null) => new(name, version, install, settings, guess, runtime, howTo);

    public IReadOnlyList<BrowseItem> Browse(string snapshotId, string portableFolder)
    {
        Pause(3);
        var when = DateTime.UtcNow.AddDays(-20);
        BrowseItem Folder(string name) => new($@"{portableFolder}\{name}", name, true, 0, when);
        BrowseItem File(string name, long bytes) => new($@"{portableFolder}\{name}", name, false, bytes, when);
        return
        [
            Folder("2026"), Folder("School"),
            File("CV.docx", 84 * 1024), File("Budget.xlsx", 31 * 1024), File("Holiday plans.pdf", 2 * MB),
        ];
    }

    public RestoreReport CopyOut(string snapshotId, IReadOnlyList<string> portablePaths, string toFolder, CancellationToken cancel)
    {
        cancel.WaitHandle.WaitOne(_step * 10);
        cancel.ThrowIfCancellationRequested();
        var report = new RestoreReport();
        foreach (var path in portablePaths) report.Restored.Add(new ReportLine(path, "Copied"));
        return report;
    }

    public RestorePreview Preview(RestoreSelection selection)
    {
        Pause(8);
        var replace = selection.PersonalFiles == OverwriteRule.AlwaysReplace;
        var manual = selection.SettingsFor.Except(selection.Apps).ToList();
        return new RestorePreview(selection.Apps, replace ? 1190 : 820, 8260, replace ? 0 : 370,
            [.. manual.Select(name => new ReportLine(name, "Install it first, then restore its settings."))],
            [.. selection.SettingsFor.Intersect(["Discord", "Steam", "Google Chrome", "Spotify"])],
            selection.Folders.Count * 3 * GB + selection.Apps.Count * 400 * MB, 212 * GB);
    }

    public RestoreReport Restore(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel)
    {
        var steps = selection.Apps.Select(app => $"Installing {app}...")
            .Concat(selection.SettingsFor.Select(app => $"Restoring settings for {app}..."))
            .Concat(selection.Folders.Select(folder => $"Restoring {folder[(folder.LastIndexOf('\\') + 1)..]}..."))
            .Concat(selection.Preferences.Select(name => $"Restoring {name.ToLower()}..."));
        foreach (var step in steps)
        {
            progress.Report(step);
            cancel.WaitHandle.WaitOne(_step * 5);
            cancel.ThrowIfCancellationRequested();
        }
        _unfinished = null;
        _undo.Add(new UndoPoint("Before restore", DateTime.UtcNow));

        var report = new RestoreReport();
        foreach (var app in selection.Apps) report.Restored.Add(new ReportLine(app, "Installed"));
        foreach (var folder in selection.Folders) report.Restored.Add(new ReportLine(folder[(folder.LastIndexOf('\\') + 1)..], "Files put back"));
        report.Kept.Add(new ReportLine("370 files", "The copies on this PC are newer."));
        report.Failed.Add(new ReportLine("OBS Studio", "The download didn't finish. Check the internet connection and try again."));
        report.InstallByHand.Add(new ReportLine("Microsoft Office 2024", "Sign in at office.com and choose Install Office."));
        report.InstallByHand.Add(new ReportLine("Wallpaper Engine", "Install it from your Steam library."));
        report.SignInAgain.Add(new ReportLine("Discord", "Open it and sign in."));
        report.SignInAgain.Add(new ReportLine("Google Chrome", "Open it and sign in to get your passwords back."));
        return report;
    }

    public RestoreSelection? Unfinished() => _unfinished;
    public void ForgetUnfinished() => _unfinished = null;
    public IReadOnlyList<UndoPoint> UndoPoints() => _undo;
    public UndoPoint? LastRestore() => _undo.MaxBy(point => point.TakenUtc);

    public void Undo(UndoPoint point)
    {
        Pause(10);
        _undo.Remove(point);
    }
}
