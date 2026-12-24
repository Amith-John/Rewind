using System.Text.Json;

namespace Rewind.Core.Schedule;

/// <summary>Suitable apps are copied whole without being asked for, so only the user's own decisions are kept. New apps are then covered too.</summary>
/// <param name="Always">Apps ticked by the user.</param>
/// <param name="Never">Apps unticked by the user.</param>
public record CopyChoices(IReadOnlyList<string> Always, IReadOnlyList<string> Never);

/// <param name="EveryHours">Hours between automatic backups, or 0 for none.</param>
/// <summary>What the user chose during set-up. Stored in %PROGRAMDATA%\Rewind\config.json.</summary>
public record AppConfig(Guid RepositoryId, string LastDestination, IReadOnlyList<string> ExtraFolders, int EveryHours,
    CopyChoices? Copies = null, string? LastFile = null)
{
    private const string FileName = "config.json";

    /// <summary>Null when Rewind hasn't been set up on this PC, or the file is unreadable.</summary>
    public static AppConfig? Load(string folder)
    {
        try
        {
            var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllBytes(Path.Combine(folder, FileName)));
            // Valid JSON that names no drive is as useless as damaged JSON.
            if (config is null || config.RepositoryId == Guid.Empty || config.LastDestination is null) return null;
            return config with { ExtraFolders = config.ExtraFolders ?? [] };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Forget(string folder) => File.Delete(Path.Combine(folder, FileName));

    public void Save(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName);
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, this);
            // Renaming an unflushed file could leave an empty one behind after a power cut.
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
