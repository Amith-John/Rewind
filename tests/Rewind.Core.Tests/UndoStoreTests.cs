using Rewind.Core.Restore;

namespace Rewind.Core.Tests;

public sealed class UndoStoreTests : IDisposable
{
    private static readonly DateTime Old = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly DateTime Older = new(2019, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly TempFolder _temp = new();
    private string Store => Path.Combine(_temp.Path, "undo");
    private string Journal => Path.Combine(Store, "journal.jsonl");

    public void Dispose() => _temp.Dispose();

    /// <summary>Changes a file the way a restore does.</summary>
    private void Write(UndoStore undo, string path, string content)
    {
        var ready = _temp.File("ready", content, Older);
        undo.RecordResult(path, ready);
        undo.SaveBeforeChange(path);
        File.Move(ready, path, overwrite: true);
    }

    [Fact]
    public void Replaced_file_comes_back_with_its_times_and_attributes()
    {
        var path = _temp.File("a.txt", "mine", Old);
        File.SetCreationTimeUtc(path, Older);
        File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.Archive);
        var undo = new UndoStore(Store);
        Write(undo, path, "from backup");
        undo.UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal((Old, Older), (File.GetLastWriteTimeUtc(path), File.GetCreationTimeUtc(path)));
        Assert.Equal(FileAttributes.Hidden | FileAttributes.Archive, File.GetAttributes(path));
        Assert.Equal(["a.txt", "undo"], _temp.Names());
    }

    [Fact]
    public void Read_only_files_can_be_saved_and_put_back()
    {
        var path = _temp.File("a.txt", "mine", Old);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var undo = new UndoStore(Store);
        undo.SaveBeforeChange(path);
        File.SetAttributes(path, FileAttributes.Normal);
        Write(undo, path, "from backup");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        new UndoStore(Store).UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(path, FileAttributes.Normal);
    }

    [Fact]
    public void Undo_works_from_a_new_process_and_the_first_save_wins()
    {
        var path = _temp.File("a.txt", "mine", Old);
        Write(new UndoStore(Store), path, "first restore");
        Write(new UndoStore(Store), path, "second restore");
        new UndoStore(Store).UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal(["a.txt", "undo"], _temp.Names());
    }

    [Fact]
    public void Crash_before_the_file_was_replaced_leaves_it_alone()
    {
        var path = _temp.File("a.txt", "mine", Old);
        var undo = new UndoStore(Store);
        undo.RecordResult(path, _temp.File("ready", "from backup", Older));
        undo.SaveBeforeChange(path);
        File.Delete(Path.Combine(_temp.Path, "ready"));
        new UndoStore(Store).UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal(["a.txt", "undo"], _temp.Names());
    }

    [Fact]
    public void Added_files_and_empty_added_folders_are_removed()
    {
        var undo = new UndoStore(Store);
        var outer = Path.Combine(_temp.Path, "outer");
        var inner = Path.Combine(outer, "inner");
        foreach (var folder in new[] { outer, inner })
        {
            undo.SaveBeforeChange(folder);
            Directory.CreateDirectory(folder);
        }
        File.SetAttributes(inner, FileAttributes.ReadOnly);
        Write(undo, Path.Combine(inner, "a.txt"), "from backup");
        new UndoStore(Store).UndoAll();
        Assert.Equal(["undo"], _temp.Names());
    }

    [Fact]
    public void Added_folder_with_the_users_own_file_stays()
    {
        var undo = new UndoStore(Store);
        var folder = Path.Combine(_temp.Path, "new");
        undo.SaveBeforeChange(folder);
        Directory.CreateDirectory(folder);
        var mine = _temp.File(@"new\mine.txt");
        undo.UndoAll();
        Assert.True(File.Exists(mine));
    }

    [Theory]
    [InlineData("a.txt", "a (changed after restore).txt")]
    [InlineData(".gitconfig", ".gitconfig (changed after restore)")]
    public void Later_edit_of_a_replaced_file_is_kept_beside_the_original(string name, string expected)
    {
        var path = _temp.File(name, "mine", Old);
        var undo = new UndoStore(Store);
        Write(undo, path, "from backup");
        File.WriteAllText(path, "edited since");
        new UndoStore(Store).UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal("edited since", File.ReadAllText(Path.Combine(_temp.Path, expected)));
    }

    [Fact]
    public void Later_edit_of_an_added_file_is_kept_and_never_overwrites_another_kept_one()
    {
        var path = Path.Combine(_temp.Path, "a.txt");
        _temp.File("a (changed after restore).txt", "earlier one");
        Write(new UndoStore(Store), path, "from backup");
        File.WriteAllText(path, "edited since");
        new UndoStore(Store).UndoAll();
        Assert.False(File.Exists(path));
        Assert.Equal("earlier one", File.ReadAllText(Path.Combine(_temp.Path, "a (changed after restore).txt")));
        Assert.Equal("edited since", File.ReadAllText(Path.Combine(_temp.Path, "a (changed after restore 2).txt")));
    }

    [Fact]
    public void Edit_made_between_two_runs_of_the_same_restore_is_kept()
    {
        var path = _temp.File("a.txt", "mine", Old);
        Write(new UndoStore(Store), path, "from backup");
        File.WriteAllText(path, "edited in between");
        Write(new UndoStore(Store), path, "from backup");
        new UndoStore(Store).UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal("edited in between", File.ReadAllText(Path.Combine(_temp.Path, "a (changed after restore).txt")));
    }

    [Fact]
    public void Half_written_last_line_is_ignored_and_the_store_still_works()
    {
        var a = _temp.File("a.txt", "a mine", Old);
        var b = _temp.File("b.txt", "b mine", Old);
        Write(new UndoStore(Store), a, "from backup");
        File.AppendAllText(Journal, "{\"Op\":\"File\",\"Pa");
        Write(new UndoStore(Store), b, "from backup");
        new UndoStore(Store).UndoAll();
        Assert.Equal(("a mine", "b mine"), (File.ReadAllText(a), File.ReadAllText(b)));
    }

    [Fact]
    public void One_failure_does_not_stop_the_rest_and_undo_can_be_run_again()
    {
        var a = _temp.File("a.txt", "a mine", Old);
        var b = _temp.File("b.txt", "b mine", Old);
        var undo = new UndoStore(Store);
        Write(undo, a, "from backup");
        Write(undo, b, "from backup");
        using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Assert.Throws<IOException>(undo.UndoAll);
            Assert.StartsWith("1 item couldn't be put back: ", error.Message);
            Assert.Contains(b, error.Message);
        }
        Assert.Equal(("a mine", "from backup"), (File.ReadAllText(a), File.ReadAllText(b)));
        File.WriteAllText(a, "a new edit after the undo");
        new UndoStore(Store).UndoAll();
        Assert.Equal(("a new edit after the undo", "b mine"), (File.ReadAllText(a), File.ReadAllText(b)));
        Assert.Equal(["a.txt", "b.txt", "undo"], _temp.Names());
    }

    [Fact]
    public void Missing_saved_copy_is_reported_and_the_current_file_stays()
    {
        var path = _temp.File("a.txt", "mine", Old);
        Write(new UndoStore(Store), path, "from backup");
        foreach (var file in Directory.GetFiles(Store).Where(file => file != Journal)) File.Delete(file);
        Assert.Throws<IOException>(() => new UndoStore(Store).UndoAll());
        Assert.Equal("from backup", File.ReadAllText(path));
    }

    [Fact]
    public void File_deleted_since_the_restore_comes_back_even_if_its_folder_is_gone()
    {
        var path = _temp.File(@"docs\a.txt", "mine", Old);
        Write(new UndoStore(Store), path, "from backup");
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        new UndoStore(Store).UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
    }

    [Fact]
    public void Existing_folder_gets_its_time_and_attributes_back()
    {
        var folder = _temp.Folder("docs");
        Directory.SetLastWriteTimeUtc(folder, Old);
        var undo = new UndoStore(Store);
        undo.SaveBeforeChange(folder);
        Write(undo, Path.Combine(folder, "a.txt"), "from backup");
        File.SetAttributes(folder, FileAttributes.Hidden);
        undo.UndoAll();
        Assert.Equal(Old, Directory.GetLastWriteTimeUtc(folder));
        Assert.False(File.GetAttributes(folder).HasFlag(FileAttributes.Hidden));
    }

    [Fact]
    public void Added_link_is_removed_without_touching_what_it_points_to()
    {
        var real = _temp.File(@"real\a.txt");
        var link = Path.Combine(_temp.Path, "link");
        var undo = new UndoStore(Store);
        undo.SaveBeforeChange(link);
        SafeFiles.CreateJunction(link, Path.GetDirectoryName(real)!);
        undo.UndoAll();
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(real));
    }

    [Fact]
    public void Save_that_cannot_be_made_throws()
    {
        var path = _temp.File("a.txt", "mine", Old);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => new UndoStore(Store).SaveBeforeChange(path));
        var blocked = _temp.File("not a folder");
        Assert.ThrowsAny<IOException>(() => new UndoStore(blocked).SaveBeforeChange(path));
    }

    [Fact]
    public void Long_paths_and_Tamil_names_are_saved_under_a_number()
    {
        var path = _temp.File(Path.Combine(new string('அ', 120), new string('b', 120), "தமிழ்.txt"), "mine", Old);
        Assert.True(path.Length > 260);
        Write(new UndoStore(Store), path, "from backup");
        Assert.All(Directory.GetFiles(Store), file => Assert.Matches(@"^(journal\.jsonl|\d+)$", Path.GetFileName(file)));
        new UndoStore(Store).UndoAll();
        Assert.Equal("mine", File.ReadAllText(path));
    }

    [Fact]
    public void Undo_with_nothing_saved_does_nothing()
    {
        new UndoStore(Store).UndoAll();
        Assert.False(Directory.Exists(Store));
    }
}

internal static class TempFolderExtensions
{
    public static string[] Names(this TempFolder temp) =>
        [.. Directory.GetFileSystemEntries(temp.Path).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
}
