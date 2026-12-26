using System.Text.Json;
using Rewind.Core.Storage;

namespace Rewind.Core.Service;

/// <summary>One backup in short. What isn't known is null.</summary>
public record BackupNote(string Id, long? NewBytes = null, double? Seconds = null, int? Files = null, int? Apps = null, int? Skipped = null)
{
    public DateTime TakenUtc => Repository.TimeOf(Id);
}

/// <summary>What this PC remembers about its backups, so they can be shown at once and while the drive is away. It holds no file names.</summary>
/// <param name="BackupBytes">The size of the backup folder, or null until it was measured.</param>
/// <param name="MeasuredFor">The newest backup when it was measured.</param>
/// <param name="Backups">Newest first.</param>
public record HistoryInfo(Guid RepositoryId, string? DriveName, string Place, long BytesFree, long BytesTotal, DateTime SeenUtc,
    long? BackupBytes, string? MeasuredFor, IReadOnlyList<BackupNote> Backups)
{
    private const string FileName = "history.json";

    public static HistoryInfo? Load(string folder, Guid repositoryId)
    {
        try
        {
            return JsonSerializer.Deserialize<HistoryInfo>(File.ReadAllBytes(Path.Combine(folder, FileName))) is { Backups: not null } info && info.RepositoryId == repositoryId
                && info.Backups.All(note => note?.Id is not null && Repository.IsId(note.Id)) ? info : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>It is only a memory aid, so failing to write it doesn't matter.</summary>
    public void Save(string folder)
    {
        var path = Path.Combine(folder, FileName);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception stuck) when (stuck is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Follows the backups that are really there, keeping what is known about each.</summary>
    public HistoryInfo With(IEnumerable<string> ids, BackupNote? news = null)
    {
        var known = Backups.ToDictionary(note => note.Id);
        if (news is not null) known[news.Id] = news;
        return this with { Backups = [.. ids.Select(id => known.GetValueOrDefault(id) ?? new BackupNote(id))] };
    }
}
