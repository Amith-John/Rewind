namespace Rewind.Core.Storage;

/// <summary>Somewhere backups can be read from: the folder on a backup drive, or a .rewind file.</summary>
public interface IBackupSource
{
    Guid Id { get; }
    /// <summary>False once the drive has been unplugged.</summary>
    bool IsReachable { get; }
    /// <summary>Newest first.</summary>
    IReadOnlyList<string> ListIds();
    Snapshot Load(string id);
    /// <summary>The contents of one piece, checked against its name.</summary>
    byte[] Get(string hash);
    /// <summary>Held while reading or writing, so nothing is removed meanwhile.</summary>
    IDisposable Lock();
}
