namespace Rewind.Core.Storage;

public enum EntryKind { File, Directory, Link }

public record FileEntry(string Path, EntryKind Kind, long Size, DateTime ModifiedUtc, FileAttributes Attributes,
    string? LinkTarget, IReadOnlyList<string> Pieces);

public record SkippedItem(string Path, string Reason);

public record InstalledApp(string Name, string? Version, string? Publisher, string? InstallFolder, string? WingetId,
    string? Source, bool IsRuntime, string? PackageFamily = null, AppCopy? Copy = null);

/// <summary>What a whole-app copy holds besides the files in its folder.</summary>
/// <param name="Folder">Portable path. The app goes back to the same place, because its settings name it.</param>
public record AppCopy(string Folder, IReadOnlyDictionary<string, string> Variables, IReadOnlyList<MachineKey> Keys);

/// <param name="Path">Below HKLM\SOFTWARE.</param>
public record MachineKey(string Path, IReadOnlyList<MachineValue> Values);

public record MachineValue(string Name, Microsoft.Win32.RegistryValueKind Kind, string Data);

/// <summary>Everything known about one backup. Paths are portable, see <see cref="Paths.PathTokens"/>.</summary>
public record Snapshot(string Id, DateTime TakenUtc, string PcName, string UserName, string UserProfile,
    IReadOnlyList<FileEntry> Files, IReadOnlyList<InstalledApp> Apps, IReadOnlyList<string> RegistryPieces,
    IReadOnlyList<SkippedItem> Skipped,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] BackupStats? Stats = null);

/// <summary>How the backup went. Backups made before this was recorded have none.</summary>
/// <param name="NewBytes">The size of the files that were new or changed.</param>
/// <param name="Seconds">From the start of getting ready.</param>
public record BackupStats(long NewBytes, double Seconds);
