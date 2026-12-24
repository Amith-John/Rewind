using System.Text.Json;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class RepositoryTests : IDisposable
{
    private readonly TempFolder _drive = new();

    public void Dispose() => _drive.Dispose();

    internal static Snapshot Sample(string id = "2026-12-24T103000Z") => new(
        id, Repository.TimeOf(id), "PC", "alex", @"C:\Users\alex",
        [new FileEntry(@"%USERPROFILE%\a.txt", EntryKind.File, 5, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), FileAttributes.Normal, null, [new string('a', 64)])],
        [new InstalledApp("Discord", "1.0", "Discord Inc.", null, "Discord.Discord", "winget", false)],
        [], [new SkippedItem(@"%USERPROFILE%\b", "In use")]);

    [Fact]
    public void Saved_snapshot_loads_equal()
    {
        var repo = Repository.Create(_drive.Path);
        repo.Save(Sample());
        Assert.Equal(JsonSerializer.Serialize(Sample()), JsonSerializer.Serialize(repo.Load("2026-12-24T103000Z")));
    }

    [Fact]
    public void Snapshots_are_listed_newest_first()
    {
        var repo = Repository.Create(_drive.Path);
        repo.Save(Sample("2026-12-22T100000Z"));
        repo.Save(Sample("2026-12-24T100000Z"));
        repo.Save(Sample("2026-12-23T100000Z"));
        Assert.Equal(["2026-12-24T100000Z", "2026-12-23T100000Z", "2026-12-22T100000Z"], repo.ListIds());
    }

    [Theory, InlineData("repo.json"), InlineData("repo-copy.json")]
    public void A_bad_information_file_is_mended_by_the_next_backup(string name)
    {
        Repository.Create(_drive.Path);
        var path = Path.Combine(_drive.Path, "Rewind Backups", name);
        var good = File.ReadAllBytes(path);
        File.WriteAllBytes(path, []);
        Repository.Open(_drive.Path)!.BeginWriting();
        Assert.Equal(good, File.ReadAllBytes(path));
        File.Delete(path);
        Repository.Open(_drive.Path)!.BeginWriting();
        Assert.Equal(good, File.ReadAllBytes(path));
    }

    [Fact]
    public void Leftover_tmp_snapshot_is_not_listed()
    {
        var repo = Repository.Create(_drive.Path);
        _drive.File(@"Rewind Backups\snapshots\2026-12-24T103000Z.json.gz.tmp");
        Assert.Empty(repo.ListIds());
    }

    [Fact]
    public void Damaged_snapshot_gives_a_clear_error()
    {
        var repo = Repository.Create(_drive.Path);
        _drive.File(@"Rewind Backups\snapshots\2026-12-24T103000Z.json.gz", "garbage");
        Assert.Throws<DamagedSnapshotException>(() => repo.Load("2026-12-24T103000Z"));
    }

    [Fact]
    public void Second_lock_throws_until_first_is_disposed()
    {
        var repo = Repository.Create(_drive.Path);
        using (repo.Lock()) Assert.Throws<BackupInUseException>(() => repo.Lock());
        using (repo.Lock()) { }
    }

    [Fact]
    public void Open_returns_null_for_a_drive_without_backups()
    {
        Assert.Null(Repository.Open(_drive.Path));
        Assert.Null(Repository.Open(@"Q:\not there"));
    }

    [Fact]
    public void Reopened_repository_has_the_same_id() =>
        Assert.Equal(Repository.Create(_drive.Path).Id, Repository.Open(_drive.Path)!.Id);

    [Fact]
    public void Create_keeps_backups_that_are_already_there()
    {
        var first = Repository.Create(_drive.Path);
        first.Save(Sample());
        var second = Repository.Create(_drive.Path);
        Assert.Equal(first.Id, second.Id);
        Assert.Single(second.ListIds());
    }

    [Fact]
    public void Open_rejects_a_newer_format_version()
    {
        Repository.Create(_drive.Path);
        _drive.File(@"Rewind Backups\repo.json", $$"""{"Id":"{{Guid.NewGuid()}}","FormatVersion":99}""");
        var error = Assert.Throws<NewerFormatException>(() => Repository.Open(_drive.Path));
        Assert.Equal("This backup was made by a newer version of Rewind.", error.Message);
    }
}
