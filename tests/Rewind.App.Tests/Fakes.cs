using Rewind.App;
using Rewind.App.ViewModels;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.Tests;

internal sealed class FakeService : IRewindService
{
    public ServiceStatus State = new(null, false, 0, 0, null, 24);
    public List<DestinationChoice> Destinations = [new(@"E:\", "Seagate (E:)", 1L << 40, 2L << 40, false)];
    public Dictionary<string, string> Unusable = [];
    public List<SnapshotInfo> Snapshots = [];
    public SnapshotDetails? Snapshot;
    public RestorePreview NextPreview = new([], 0, 0, 0, [], [], 0, 1L << 40);
    public RestoreReport Report = new();
    public RestoreSelection? Interrupted;
    public List<UndoPoint> Points = [];
    public Action<IProgress<BackupProgress>, CancellationToken> Backup = (_, _) => { };
    public int Backups;
    public UndoPoint? Undone;
    public (string Destination, IReadOnlyList<string> Extra, int EveryHours)? SetUpWith;
    public RestoreSelection? Restored;

    public Rewind.Core.Schedule.CopyChoices? Copied;
    public List<CopyableApp> Copyable = [];
    public IReadOnlyList<CopyableApp> FindCopyableApps() => Copyable;

    public ServiceStatus Status() => State;
    public IReadOnlyList<DestinationChoice> FindDestinations() => Destinations;
    public string? WhyNotUsable(string destination) => Unusable.GetValueOrDefault(destination);
    public Dictionary<string, PlaceInfo> Places = [];
    public string? RightPassword, NewPassword, LastFile = null;
    public (string Path, string? Password)? SavedTo;
    public PlaceInfo Inspect(string place) => Places.GetValueOrDefault(place, new PlaceInfo(BackupsHere.None, false));
    public void CheckPassword(string file, string password) => Check(file, password);
    public string? LastSavedFile() => LastFile;
    private void Check(string place, string? password)
    {
        if (Inspect(place).Backups == BackupsHere.NeedsPassword && password != RightPassword) throw new WrongPasswordException();
    }
    public SavedFile SaveToFile(string path, string? password, NewKey? newKey, IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        Check(path, password);
        SavedTo = (path, password);
        UsedKey = newKey;
        return new SavedFile(2, 0);
    }

    public NewKey? UsedKey;
    public Action WhenSettingUp = () => { };
    public string? Needs;
    public string? UnfinishedNeeds() => Needs;
    public NewKey MakeKey(string password)
    {
        NewPassword = password;
        return new NewKey(null!, null!, "KEY");
    }

    public void SetUp(string destination, IReadOnlyList<string> extraFolders, int everyHours, Rewind.Core.Schedule.CopyChoices? copies = null, string? password = null, NewKey? newKey = null, bool duringBackup = false)
    {
        Check(destination, password);
        UsedKey = newKey;
        WhenSettingUp();
        Copied = copies;
        SetUpWith = (destination, extraFolders, everyHours);
        State = State with { Destination = destination, Connected = true, EveryHours = everyHours };
    }
    public void OpenBackups(string destination, string? password = null)
    {
        Check(destination, password);
        State = State with { Destination = destination, Connected = true };
    }
    public void BackUpNow(IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        Interlocked.Increment(ref Backups);
        Backup(progress, cancel);
    }
    public IReadOnlyList<AppShare>? Sizes;
    public IReadOnlyList<AppShare>? AppSizes(string snapshotId) => Sizes;
    public bool Asks, Older;
    public BackgroundState NearClock = BackgroundState.NotRunning;
    public int AskedForBackup;
    public Exception? RestoreFails;
    public bool AsksFirst => Asks;
    public bool IsAutomaticOlder() => Older;
    public BackgroundState Background() => NearClock;
    public bool AskForBackup()
    {
        if (NearClock != BackgroundState.Ready || Older) return false;
        AskedForBackup++;
        return true;
    }
    public Func<CancellationToken, HistoryInfo?> Measure = _ => null;
    public HistoryInfo? MeasureBackups(CancellationToken cancel = default) => Measure(cancel);
    public HistoryInfo? Remembered;
    public HistoryInfo? History() => Remembered;
    public BackupProgress? Elsewhere;
    public bool StoppedElsewhere;
    public BackupProgress? BackupElsewhere() => Elsewhere;
    public void StopBackupElsewhere() => StoppedElsewhere = true;
    public IReadOnlyList<SnapshotInfo> Timeline() => Snapshots;
    public SnapshotDetails Details(string snapshotId) => Snapshot!;
    public IReadOnlyList<BrowseItem> Browse(string snapshotId, string portableFolder) =>
        [new(portableFolder + @"\notes.txt", "notes.txt", false, 100, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc))];
    public RestoreReport CopyOut(string snapshotId, IReadOnlyList<string> portablePaths, string toFolder, CancellationToken cancel) => Report;
    public RestorePreview Preview(RestoreSelection selection) => NextPreview;
    public RestoreReport Restore(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel)
    {
        if (RestoreFails is not null) throw RestoreFails;
        Restored = selection;
        return Report;
    }
    public RestoreSelection? Unfinished() => Interrupted;
    public void ForgetUnfinished() => Interrupted = null;
    public IReadOnlyList<UndoPoint> UndoPoints() => Points;
    public UndoPoint? LastRestore() => Points.MaxBy(point => point.TakenUtc);
    public void Undo(UndoPoint point) => Undone = point;
}

internal sealed class FakeDialogs : IDialogs
{
    public string? Folder;
    public bool Answer = true;
    public int Asked;

    public string? File, RecoveryKey;
    public Queue<string> Passwords = [];
    public NewPassword? Chosen = new((string?)null);

    public string? PickFileToSave(string? last) => File;
    public string? PickFileToOpen() => File;
    public NewPassword? AskNewPassword(string title, string message, bool optional) { Asked++; return Chosen; }
    public string? AskPassword(string title, string message) { Asked++; return Passwords.TryDequeue(out var typed) ? typed : null; }
    public void ShowRecoveryKey(string key) => RecoveryKey = key;
    public string? PickFolder(string title) => Folder;
    public bool Confirm(string title, string message, string yes) { Asked++; return Answer; }
}

internal sealed class FakeMemory : IFolderMemory
{
    public IReadOnlyList<string> Saved = [];
    public IReadOnlyList<string> Load() => Saved;
    public void Save(IReadOnlyList<string> folders) => Saved = folders;
}

internal sealed class FixedClock(DateTime utc) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

internal static class Make
{
    public static readonly DateTime Now = new(2026, 12, 24, 18, 0, 0, DateTimeKind.Utc);

    public static MainViewModel Window(FakeService service, FakeDialogs? dialogs = null) =>
        new(new Host(service, dialogs ?? new FakeDialogs(), new FixedClock(Now), new FakeMemory(),
            System.Globalization.CultureInfo.GetCultureInfo("en-GB")));

    public static AppInBackup App(string name, bool install = true, bool settings = true, bool guess = false, bool runtime = false) =>
        new(name, "1.0", install, settings, guess, runtime, install ? null : "Download it from the maker's website.");

    public static SnapshotDetails Details(int skipped = 0, params AppInBackup[] apps) => new("s1", Now, "PC", "sam", apps,
        [new(@"%USERPROFILE%\Documents", "Documents", 1000, 3)], ["Wallpaper"],
        [.. Enumerable.Range(1, skipped).Select(i => new SkippedItem($@"C:\file{i}", "In use by another app"))]);

    public static FakeService SetUpService(int skipped = 0, params AppInBackup[] apps) => new()
    {
        State = new(@"E:\", true, 1L << 40, 2L << 40, Now.AddHours(-4), 24),
        Snapshots = [new("s1", Now.AddHours(-4))],
        Snapshot = Details(skipped, apps),
    };
}

internal static class FakeExtensions
{
    public static T With<T>(this T item, Action<T> change)
    {
        change(item);
        return item;
    }
}
