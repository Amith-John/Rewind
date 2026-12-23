using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Storage;

namespace Rewind.Core.Service;

/// <param name="Destination">Null when Rewind isn't set up.</param>
public record ServiceStatus(string? Destination, bool Connected, long BytesFree, long BytesTotal, DateTime? LastBackupUtc, bool Daily);

/// <param name="HasBackups">True when Rewind backups are already on it.</param>
public record DestinationChoice(string Path, string Label, long BytesFree, long BytesTotal, bool HasBackups);

public record SnapshotInfo(string Id, DateTime TakenUtc);

/// <param name="CanInstall">False means the user has to install it by hand.</param>
/// <param name="HasSettings">True when the backup holds settings for it.</param>
/// <param name="IsGuess">True when any of those settings were matched by name rather than by a known rule.</param>
public record AppInBackup(string Name, string? Version, bool CanInstall, bool HasSettings, bool IsGuess, bool IsRuntime, string? HowToInstall);

/// <param name="Portable">For example "%USERPROFILE%\Documents".</param>
public record FolderInBackup(string Portable, string Label, long Bytes, int FileCount);

public record SnapshotDetails(string Id, DateTime TakenUtc, string PcName, string UserName, IReadOnlyList<AppInBackup> Apps,
    IReadOnlyList<FolderInBackup> Folders, IReadOnlyList<string> Preferences, IReadOnlyList<SkippedItem> Skipped);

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
    void SetUp(string destination, IReadOnlyList<string> extraFolders, bool daily);
    /// <summary>Uses existing backups without setting up new ones, for restoring onto a fresh PC.</summary>
    void OpenBackups(string destination);

    void BackUpNow(IProgress<BackupProgress> progress, CancellationToken cancel);

    IReadOnlyList<SnapshotInfo> Timeline();
    SnapshotDetails Details(string snapshotId);
    IReadOnlyList<BrowseItem> Browse(string snapshotId, string portableFolder);
    /// <summary>Copies chosen files or folders from a backup into another folder.</summary>
    RestoreReport CopyOut(string snapshotId, IReadOnlyList<string> portablePaths, string toFolder, CancellationToken cancel);

    RestorePreview Preview(RestoreSelection selection);
    RestoreReport Restore(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel);
    /// <summary>A restore that was stopped by a restart, or null.</summary>
    RestoreSelection? Unfinished();
    void ForgetUnfinished();

    IReadOnlyList<UndoPoint> UndoPoints();
    void Undo(UndoPoint point);
}
