using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Schedule;
using Rewind.Core.Storage;

namespace Rewind.Core.Service;

/// <param name="Destination">Null when Rewind isn't set up.</param>
public record ServiceStatus(string? Destination, bool Connected, long BytesFree, long BytesTotal, DateTime? LastBackupUtc, int EveryHours);

/// <param name="HasBackups">True when Rewind backups are already on it.</param>
public record DestinationChoice(string Path, string Label, long BytesFree, long BytesTotal, bool HasBackups);

public enum BackupsHere { None, Open, NeedsPassword }

/// <param name="IsEncrypted">Whether the backups there are encrypted. False when there are none.</param>
public record PlaceInfo(BackupsHere Backups, bool IsEncrypted);

public record SavedFile(int Added, int Problems);

public record SnapshotInfo(string Id, DateTime TakenUtc);

/// <param name="CanInstall">False means the user has to install it by hand.</param>
/// <param name="HasSettings">True when the backup holds settings for it.</param>
/// <param name="IsGuess">True when any of those settings were matched by name rather than by a known rule.</param>
public record AppInBackup(string Name, string? Version, bool CanInstall, bool HasSettings, bool IsGuess, bool IsRuntime, string? HowToInstall,
    bool IsCopied = false);

/// <summary>Files in a backup that belong to these apps together. Usually it is one app; some share a folder.</summary>
public record AppShare(IReadOnlyList<string> Apps, long Bytes);

/// <param name="IsChosen">Whether it will be copied: the user's choice, or else Rewind's own.</param>
/// <param name="Warning">Why Rewind wouldn't copy it by itself, or null.</param>
public record CopyableApp(string Name, string Folder, long Bytes, bool IsChosen, string? Warning);

/// <param name="Portable">For example "%USERPROFILE%\Documents".</param>
public record FolderInBackup(string Portable, string Label, long Bytes, int FileCount);

public record SnapshotDetails(string Id, DateTime TakenUtc, string PcName, string UserName, IReadOnlyList<AppInBackup> Apps,
    IReadOnlyList<FolderInBackup> Folders, IReadOnlyList<string> Preferences, IReadOnlyList<SkippedItem> Skipped)
{
    /// <summary>All files, also those that belong to apps.</summary>
    public int FileCount { get; init; }
}

public record BrowseItem(string Portable, string Name, bool IsFolder, long Bytes, DateTime ModifiedUtc);

/// <param name="Apps">Names of apps to install.</param>
/// <param name="SettingsFor">Names of apps whose settings to restore.</param>
/// <param name="Folders">Portable folders of personal files.</param>
/// <param name="Preferences">Names of Windows preference groups.</param>
public record RestoreSelection(string SnapshotId, IReadOnlyList<string> Apps, IReadOnlyList<string> SettingsFor,
    IReadOnlyList<string> Folders, IReadOnlyList<string> Preferences, OverwriteRule PersonalFiles, bool LicenceTermsAccepted);

public record RestorePreview(IReadOnlyList<string> Installs, int FilesToReplace, int FilesToAdd, int NewerFilesKept,
    IReadOnlyList<ReportLine> ByHand, IReadOnlyList<string> AppsToClose, long BytesNeeded, long BytesFree);

public record UndoPoint(string Folder, DateTime TakenUtc);

/// <summary>Everything the window can ask for. Methods are slow and must not run on the window's own thread.
/// Exceptions carry messages that can be shown to the user as they are.</summary>
public interface IRewindService
{
    ServiceStatus Status();

    IReadOnlyList<DestinationChoice> FindDestinations();
    /// <summary>Null when the folder can be used, otherwise the reason it can't.</summary>
    string? WhyNotUsable(string destination);
    /// <param name="everyHours">Hours between automatic backups, or 0 for none.</param>
    /// <param name="copies">Which apps to copy whole. Null keeps the earlier choice.</param>
    /// <param name="password">Opens encrypted backups that this PC doesn't know yet.</param>
    /// <param name="newKey">Encrypts new backups. Show its recovery key first.</param>
    /// <param name="duringBackup">A backup is running. It isn't disturbed, the changes count from the next one, and the place must stay the same.</param>
    void SetUp(string destination, IReadOnlyList<string> extraFolders, int everyHours, CopyChoices? copies = null, string? password = null, NewKey? newKey = null, bool duringBackup = false);
    /// <summary>Makes a key for new encrypted backups. Slow on purpose.</summary>
    NewKey MakeKey(string password);
    /// <summary>What is in a folder or .rewind file.</summary>
    PlaceInfo Inspect(string place);
    /// <summary>Installed apps that can't be reinstalled automatically but can be copied whole. Slow, because it measures them.</summary>
    IReadOnlyList<CopyableApp> FindCopyableApps();
    /// <summary>Uses existing backups without setting up new ones, for restoring onto a fresh PC.</summary>
    /// <param name="destination">A drive, a folder or a .rewind file.</param>
    /// <param name="password">The password or recovery key, when <see cref="Inspect"/> says it is needed.</param>
    void OpenBackups(string destination, string? password = null);

    /// <summary>Throws <see cref="WrongPasswordException"/> when the password or recovery key doesn't open the .rewind file.</summary>
    void CheckPassword(string file, string password);

    /// <summary>The .rewind file saved last, or null.</summary>
    string? LastSavedFile();
    /// <summary>Brings a .rewind file up to date with the backups, making it if needed.</summary>
    /// <param name="password">Opens an encrypted file that this PC doesn't know yet.</param>
    /// <param name="newKey">Encrypts a new file. Show its recovery key first.</param>
    SavedFile SaveToFile(string path, string? password, NewKey? newKey, IProgress<BackupProgress> progress, CancellationToken cancel);

    void BackUpNow(IProgress<BackupProgress> progress, CancellationToken cancel);
    /// <summary>How far a backup is that the background app is making, or null when it isn't making one.</summary>
    BackupProgress? BackupElsewhere() => null;
    void StopBackupElsewhere() { }

    /// <summary>True when Windows asks the person before each step that changes the PC, because the window has no administrator rights.</summary>
    bool AsksFirst => false;
    BackgroundState Background() => BackgroundState.NotRunning;
    /// <summary>Has the background app make a backup now. False when it isn't there, or is too old to understand.</summary>
    bool AskForBackup() => false;
    /// <summary>True when automatic backups are made by an older version than this one.</summary>
    bool IsAutomaticOlder() => false;
    /// <summary>Starts the background app again if it should be running.</summary>
    void WakeBackground() { }

    /// <summary>What is known about the backups, also while the drive is away. Null when there is nothing to tell.</summary>
    HistoryInfo? History() => null;
    /// <summary>Works out how much room the backups take, unless that is known already. Slow. Null when it can't be done now.</summary>
    HistoryInfo? MeasureBackups(CancellationToken cancel = default) => null;

    IReadOnlyList<SnapshotInfo> Timeline();
    SnapshotDetails Details(string snapshotId);
    /// <summary>What the apps in a backup take up, before compression: copied programs and saved settings files. Slow for a large backup.</summary>
    IReadOnlyList<AppShare>? AppSizes(string snapshotId) => null;
    IReadOnlyList<BrowseItem> Browse(string snapshotId, string portableFolder);
    /// <summary>Copies chosen files or folders from a backup into another folder.</summary>
    RestoreReport CopyOut(string snapshotId, IReadOnlyList<string> portablePaths, string toFolder, CancellationToken cancel);

    RestorePreview Preview(RestoreSelection selection);
    RestoreReport Restore(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel);
    /// <summary>A restore that was stopped by a restart, or null.</summary>
    RestoreSelection? Unfinished();
    void ForgetUnfinished();
    /// <summary>The drive or .rewind file that restore came from, when it has to be opened again first. Otherwise null.</summary>
    string? UnfinishedNeeds();

    IReadOnlyList<UndoPoint> UndoPoints();
    /// <summary>The undo point of the restore just run here, finished or stopped. Null when it changed nothing that can be undone.</summary>
    UndoPoint? LastRestore();
    void Undo(UndoPoint point);
}
