using System.Text.Json;

namespace Rewind.Core.Schedule;

/// <summary>What the user chose during set-up. Stored in %PROGRAMDATA%\Rewind\config.json.</summary>
public record AppConfig(Guid RepositoryId, string LastDestination, IReadOnlyList<string> ExtraFolders, bool Daily)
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
