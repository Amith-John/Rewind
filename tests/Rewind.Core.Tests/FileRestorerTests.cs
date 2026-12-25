using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Rewind.Core.Backup;
using Rewind.Core.Paths;
using Rewind.Core.Restore;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class FileRestorerTests : IDisposable
{
    private static readonly DateTime Old = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly DateTime Older = new(2019, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly BackupFixture _pc = new();
    private readonly RestoreReport _report = new();
    private string UndoFolder => Path.Combine(_pc.Temp.Path, "undo");
    private string Other => Path.Combine(_pc.Temp.Path, "other");

    public void Dispose() => _pc.Dispose();

    private void Restore(IEnumerable<FileEntry> files, OverwriteRule rule = OverwriteRule.AlwaysReplace, string? other = null,
        Action<string>? pieceWritten = null, CancellationToken cancel = default, PathTokens? tokens = null) =>
        new FileRestorer(_pc.Repo, tokens ?? _pc.Tokens, new UndoStore(UndoFolder)) { PieceWritten = pieceWritten }
            .Restore(files, rule, other, _report, cancel);

    private void Undo() => new UndoStore(UndoFolder).UndoAll();

    private FileEntry Entry(string portable, string content, DateTime? modified = null) =>
        new(portable, EntryKind.File, content.Length, modified ?? Old, FileAttributes.Archive, null,
            [_pc.Repo.Objects.Put(System.Text.Encoding.UTF8.GetBytes(content))]);

    private static FileEntry Folder(string portable, FileAttributes attributes = FileAttributes.Directory) =>
        new(portable, EntryKind.Directory, 0, Old, attributes, null, []);

    private static FileEntry Link(string portable, string target) =>
        new(portable, EntryKind.Link, 0, Old, FileAttributes.Directory | FileAttributes.ReparsePoint, target, []);

    private void AssertNoTemporaryFiles() =>
        Assert.Empty(Directory.GetFiles(_pc.Temp.Path, "*.rewind-tmp", SearchOption.AllDirectories));

    private static Dictionary<string, (string Hash, DateTime Time)> Contents(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
            file => Path.GetRelativePath(folder, file),
            file => (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))), File.GetLastWriteTimeUtc(file)));

    [Fact]
    public void Backup_then_restore_to_other_folder_gives_identical_hashes_and_times()
    {
        _pc.File(@"Documents\a.txt", "one", Old);
        _pc.File(@"Documents\deep\b.bin", new string('x', 100_000), Older);
        _pc.File("empty.txt", "", Old);
        var folder = Path.Combine(_pc.Profile, @"Documents\deep");
        Directory.SetLastWriteTimeUtc(folder, Old);
        var before = Contents(_pc.Profile);
        Restore(_pc.Backup().Files, other: Other);
        Assert.Equal(before, Contents(Other));
        Assert.Equal(before, Contents(_pc.Profile));
        Assert.Equal(Old, Directory.GetLastWriteTimeUtc(Path.Combine(Other, @"Documents\deep")));
        Assert.Equal(3, _report.Restored.Count);
        Assert.All(_report.Restored, line => Assert.Equal("Restored", line.Note));
        Assert.Empty(_report.Failed);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public void Newer_personal_file_is_kept()
    {
        var path = _pc.File("a.txt", "newer", Old.AddSeconds(3));
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")], OverwriteRule.KeepNewer);
        Assert.Equal("newer", File.ReadAllText(path));
        Assert.Equal(new ReportLine(path, "Newer on this PC"), Assert.Single(_report.Kept));
        Assert.Empty(_report.Restored);
    }

    [Fact]
    public void Newer_app_setting_is_replaced()
    {
        var path = _pc.File("a.txt", "newer", Old.AddYears(1));
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")]);
        Assert.Equal("backup", File.ReadAllText(path));
        Assert.Equal(Old, File.GetLastWriteTimeUtc(path));
        Assert.Equal(new ReportLine(path, "Replaced, old version saved"), Assert.Single(_report.Restored));
    }

    [Fact]
    public void File_newer_by_less_than_two_seconds_counts_as_the_same_age()
    {
        var path = _pc.File("a.txt", "different", Old.AddSeconds(1.9));
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")], OverwriteRule.KeepNewer);
        Assert.Equal("backup", File.ReadAllText(path));
    }

    [Fact]
    public void Unchanged_file_is_left_alone_without_reading_the_backup()
    {
        var path = _pc.File("a.txt", "backup", Old.AddSeconds(1));
        var entry = Entry(@"%USERPROFILE%\a.txt", "backup");
        _pc.Repo.Objects.Delete(entry.Pieces[0]);
        Restore([entry]);
        Assert.Equal(Old.AddSeconds(1), File.GetLastWriteTimeUtc(path));
        Assert.Equal((0, 0, 0), (_report.Restored.Count, _report.Kept.Count, _report.Failed.Count));
    }

    [Fact]
    public void Undo_brings_back_overwritten_files_and_removes_added_ones()
    {
        var replaced = _pc.File("a.txt", "mine", Older);
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup"), Entry(@"%USERPROFILE%\new\deep\b.txt", "backup")]);
        Assert.Equal("backup", File.ReadAllText(Path.Combine(_pc.Profile, @"new\deep\b.txt")));
        Undo();
        Assert.Equal(("mine", Older), (File.ReadAllText(replaced), File.GetLastWriteTimeUtc(replaced)));
        Assert.Equal([replaced], Directory.GetFileSystemEntries(_pc.Profile));
    }

    [Fact]
    public void Undo_keeps_an_edit_made_after_the_restore()
    {
        var path = _pc.File("a.txt", "mine", Older);
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")]);
        File.WriteAllText(path, "edited");
        Undo();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal("edited", File.ReadAllText(Path.Combine(_pc.Profile, "a (changed after restore).txt")));
    }

    [Fact]
    public void Damaged_piece_fails_that_file_only_and_leaves_the_existing_file_untouched()
    {
        var path = _pc.File("a.txt", "mine", Older);
        var damaged = Entry(@"%USERPROFILE%\a.txt", "backup");
        _pc.Repo.Objects.Delete(damaged.Pieces[0]);
        var wrongSize = Entry(@"%USERPROFILE%\c.txt", "short!") with { Size = 7 };
        Restore([damaged, wrongSize, Entry(@"%USERPROFILE%\b.txt", "fine")]);
        Assert.Equal(("mine", Older), (File.ReadAllText(path), File.GetLastWriteTimeUtc(path)));
        Assert.Equal(["Damaged in the backup", "Damaged in the backup"], _report.Failed.Select(line => line.Note));
        Assert.Equal(path, _report.Failed[0].Item);
        Assert.False(File.Exists(Path.Combine(_pc.Profile, "c.txt")));
        Assert.Equal("fine", File.ReadAllText(Path.Combine(_pc.Profile, "b.txt")));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public void Different_user_name_restores_into_the_new_profile()
    {
        _pc.File(@"Documents\a.txt", "one", Old);
        var files = _pc.Backup().Files;
        var sam = _pc.Temp.Folder("sam");
        Restore(files, tokens: new PathTokens(sam, _pc.Tokens.ProgramData));
        Assert.Equal("one", File.ReadAllText(Path.Combine(sam, @"Documents\a.txt")));
    }

    [Fact]
    public void Path_over_260_characters_and_Tamil_file_name_round_trip()
    {
        var path = _pc.File(Path.Combine(new string('அ', 120), new string('b', 120), "தமிழ்.txt"), "வணக்கம்", Old);
        Assert.True(path.Length > 260);
        var files = _pc.Backup().Files;
        File.WriteAllText(path, "changed");
        Restore(files);
        Assert.Equal(("வணக்கம்", Old), (File.ReadAllText(path), File.GetLastWriteTimeUtc(path)));
        Undo();
        Assert.Equal("changed", File.ReadAllText(path));
    }

    [Fact]
    public void Longest_allowed_file_name_can_be_restored()
    {
        var name = new string('n', 251) + ".txt";
        Restore([Entry(@"%USERPROFILE%\" + name, "backup")]);
        Assert.Empty(_report.Failed);
        Assert.Equal("backup", File.ReadAllText(Path.Combine(_pc.Profile, name)));
    }

    [Fact]
    public void Cancelled_mid_file_leaves_no_temporary_file_and_the_old_file()
    {
        var path = _pc.File("a.txt", "mine", Older);
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            Restore([Entry(@"%USERPROFILE%\a.txt", "backup")], pieceWritten: _ => cancel.Cancel(), cancel: cancel.Token));
        Assert.Equal("mine", File.ReadAllText(path));
        AssertNoTemporaryFiles();
    }

    [Theory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Read)]
    public void File_in_use_is_reported_and_the_rest_continues(FileShare share)
    {
        var path = _pc.File("a.txt", "mine", Older);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, share))
            Restore([Entry(@"%USERPROFILE%\a.txt", "backup"), Entry(@"%USERPROFILE%\b.txt", "fine")]);
        Assert.Equal(new ReportLine(path, "In use by another app"), Assert.Single(_report.Failed));
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Single(_report.Restored);
        AssertNoTemporaryFiles();
        Undo();
        Assert.Equal([path], Directory.GetFileSystemEntries(_pc.Profile));
    }

    [Fact]
    public void Undo_ignores_files_the_restore_never_managed_to_change()
    {
        var path = _pc.File("a.txt", "mine", Older);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) Restore([Entry(@"%USERPROFILE%\a.txt", "backup")]);
        File.WriteAllText(path, "later work");
        Undo();
        Assert.Equal("later work", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(_pc.Profile));
    }

    [Fact]
    public void Program_file_that_is_running_counts_as_in_use()
    {
        var path = Path.Combine(_pc.Profile, "loaded.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), path);
        var loaded = System.Runtime.InteropServices.NativeLibrary.Load(path);
        try { Restore([Entry(@"%USERPROFILE%\loaded.dll", "backup")]); }
        finally { System.Runtime.InteropServices.NativeLibrary.Free(loaded); }
        Assert.Equal("In use by another app", Assert.Single(_report.Failed).Note);
    }

    [Fact]
    public async Task File_in_use_only_briefly_is_replaced()
    {
        var path = _pc.File("a.txt", "mine", Older);
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var letGo = Task.Run(async () => { await Task.Delay(300); held.Dispose(); });
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")]);
        await letGo;
        Assert.Equal("backup", File.ReadAllText(path));
    }

    [Fact]
    public void Read_only_target_is_replaced_and_undone()
    {
        var path = _pc.File("a.txt", "mine", Older);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup") with { Attributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Compressed }]);
        Assert.Equal("backup", File.ReadAllText(path));
        Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Hidden, File.GetAttributes(path));
        Undo();
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(path));
        File.SetAttributes(path, FileAttributes.Normal);
    }

    [Fact]
    public void Private_file_stays_private_when_replaced()
    {
        var path = _pc.File("key", "mine", Older);
        var me = WindowsIdentity.GetCurrent().User!;
        var onlyMe = new FileSecurity();
        onlyMe.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        onlyMe.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(onlyMe);
        Restore([Entry(@"%USERPROFILE%\key", "backup")]);
        AssertPrivate("backup");
        Undo();
        AssertPrivate("mine");

        void AssertPrivate(string content)
        {
            var now = new FileInfo(path).GetAccessControl();
            Assert.Equal(content, File.ReadAllText(path));
            Assert.True(now.AreAccessRulesProtected);
            Assert.Equal(me, Assert.Single(now.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<AccessRule>()).IdentityReference);
        }
    }

    [Fact]
    public void Folder_and_file_with_the_same_name_are_not_deleted()
    {
        var inside = _pc.File(@"thing\mine.txt", "mine");
        var file = _pc.File("other", "mine", Older);
        Restore([Folder(@"%USERPROFILE%\other"), Entry(@"%USERPROFILE%\thing", "backup"), Entry(@"%USERPROFILE%\other\x.txt", "backup")]);
        Assert.Equal("mine", File.ReadAllText(inside));
        Assert.Equal("mine", File.ReadAllText(file));
        Assert.Equal(["A file with this name is in the way", "A folder with this name is in the way", "A file is in the way of its folder"],
            _report.Failed.Select(line => line.Note));
    }

    [Fact]
    public void Nothing_is_written_through_a_link()
    {
        var outside = _pc.Temp.Folder("outside");
        SafeFiles.CreateJunction(Path.Combine(_pc.Profile, "Documents"), outside);
        Restore([Folder(@"%USERPROFILE%\Documents"), Folder(@"%USERPROFILE%\Documents\sub"), Entry(@"%USERPROFILE%\Documents\deep\a.txt", "x"),
            Link(@"%USERPROFILE%\Documents\link", _pc.Drive)]);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.Equal(4, _report.Failed.Count);
        Assert.All(_report.Failed.Skip(1), line => Assert.Equal("Its folder is a link to another place", line.Note));
    }

    [Fact]
    public void Links_are_recreated_after_files_and_undone()
    {
        var real = _pc.File(@"real\a.txt", "mine");
        var taken = _pc.File("taken", "mine");
        Restore([Link(@"%USERPROFILE%\link", Path.GetDirectoryName(real)!), Link(@"%USERPROFILE%\taken", _pc.Drive),
            Link(@"%USERPROFILE%\relative", @"..\Windows"), Link(@"%USERPROFILE%\share", @"\\server\share")]);
        var link = Path.Combine(_pc.Profile, "link");
        Assert.Equal(Path.GetDirectoryName(real), new DirectoryInfo(link).LinkTarget);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(link, "a.txt")));
        Assert.Equal(taken, Assert.Single(_report.Kept).Item);
        Assert.Equal(2, _report.Failed.Count);
        Undo();
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(real));
    }

    [Fact]
    public void Folder_times_and_attributes_are_set_after_the_files_inside()
    {
        Restore([Entry(@"%USERPROFILE%\a\b\c.txt", "x"), Folder(@"%USERPROFILE%\a\b", FileAttributes.Directory | FileAttributes.Hidden), Folder(@"%USERPROFILE%\a")]);
        Assert.Equal(Old, Directory.GetLastWriteTimeUtc(Path.Combine(_pc.Profile, "a")));
        Assert.Equal(Old, Directory.GetLastWriteTimeUtc(Path.Combine(_pc.Profile, @"a\b")));
        Assert.True(File.GetAttributes(Path.Combine(_pc.Profile, @"a\b")).HasFlag(FileAttributes.Hidden));
        Undo();
        Assert.Empty(Directory.GetFileSystemEntries(_pc.Profile));
    }

    [Fact]
    public void Failed_undo_copy_means_the_file_is_not_replaced()
    {
        var path = _pc.File("a.txt", "mine", Older);
        _pc.Temp.File("undo", "a file where the undo folder should go");
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")]);
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Single(_report.Failed);
        Assert.Empty(_report.Restored);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public void Bad_paths_fail_alone()
    {
        string[] bad = [@"%USERPROFILE%\..\x", @"relative\x", @"%USERPROFILE%\a<b", @"%USERPROFILE%\file.txt:stream", @"%USERPROFILE%\dot.",
            @"%USERPROFILE%\a\\b", @"%USERPROFILE%\space ", @"%USERPROFILE%\nul" + "\0", @"%USERPROFILE%\" + new string('x', 300), ""];
        Restore([.. bad.Select(path => Entry(path, "x")), Entry("x", "x") with { Path = null! }, Entry(@"%USERPROFILE%\nopieces", "x") with { Pieces = null! },
            Entry(@"%USERPROFILE%\badpiece", "x") with { Pieces = [@"..\..\x"] }, Entry(@"%USERPROFILE%\good.txt", "fine")]);
        Assert.Equal(bad.Length + 3, _report.Failed.Count);
        Assert.Equal([Path.Combine(_pc.Profile, "good.txt")], Directory.GetFileSystemEntries(_pc.Profile));
    }

    [Fact]
    public void Drive_that_is_not_on_this_PC_is_explained()
    {
        var letter = Enumerable.Range('A', 26).Select(c => (char)c).First(c => !Directory.Exists($@"{c}:\"));
        Restore([Entry($@"{letter}:\Games\x.txt", "x")]);
        Assert.Equal($"This PC has no drive {letter}:", Assert.Single(_report.Failed).Note);
    }

    [Fact]
    public void Lost_backup_drive_stops_the_restore()
    {
        _pc.Repo.Objects = new ObjectStore(Path.Combine(_pc.Repo.Folder, "objects")); // One file for each piece.
        var path = _pc.File("a.txt", "mine", Older);
        var first = Entry(@"%USERPROFILE%\a.txt", "backup");
        var entries = new[] { first with { Pieces = [first.Pieces[0], new string('0', 64)] }, Entry(@"%USERPROFILE%\b.txt", "backup") };
        var error = Assert.Throws<DestinationLostException>(() =>
            Restore(entries, pieceWritten: _ => Directory.Move(_pc.Repo.Folder, _pc.Drive + "-unplugged")));
        Assert.Equal("The backup drive was disconnected. Connect it and try again.", error.Message);
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Empty(_report.Failed);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public void Full_disk_stops_the_restore()
    {
        var error = Assert.Throws<IOException>(() => Restore([Entry(@"%USERPROFILE%\a.txt", "x"), Entry(@"%USERPROFILE%\b.txt", "x")],
            pieceWritten: _ => throw new IOException("full", unchecked((int)0x80070070))));
        Assert.Equal("This PC ran out of space.", error.Message);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public void File_changed_while_its_replacement_was_being_built_is_judged_again()
    {
        var path = _pc.File("a.txt", "mine", Older);
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")], OverwriteRule.KeepNewer, pieceWritten: _ => File.WriteAllText(path, "just saved"));
        Assert.Equal("just saved", File.ReadAllText(path));
        Assert.Single(_report.Kept);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public void Left_over_temporary_file_from_a_crash_is_replaced()
    {
        var left = _pc.File("a.txt.rewind-tmp", "half");
        File.SetAttributes(left, FileAttributes.ReadOnly);
        Restore([Entry(@"%USERPROFILE%\a.txt", "backup")]);
        Assert.Equal("backup", File.ReadAllText(Path.Combine(_pc.Profile, "a.txt")));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public void Other_folder_keeps_a_readable_structure()
    {
        var local = _pc.File(@"Documents\a.txt", "mine", Older);
        Restore([Entry(@"%USERPROFILE%\Documents\a.txt", "1"), Entry(@"%PROGRAMDATA%\X\b.txt", "2"), Entry(@"D:\Games\X\c.txt", "3"),
            Entry(@"%USERPROFILE%\D\Games\X\c.txt", "4"), Entry(@"D:\..\d.txt", "5"), Link(@"%USERPROFILE%\link", _pc.Drive)], other: Other);
        Assert.Equal("1", File.ReadAllText(Path.Combine(Other, @"Documents\a.txt")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(Other, @"ProgramData\X\b.txt")));
        Assert.Equal("3", File.ReadAllText(Path.Combine(Other, @"D\Games\X\c.txt")));
        Assert.Equal("mine", File.ReadAllText(local));
        Assert.Equal("Links aren't copied to another folder", Assert.Single(_report.Kept).Note);
        Assert.Equal(["Another file from this backup already has this name here", "Its location in the backup isn't valid"],
            _report.Failed.Select(line => line.Note));
        Undo();
        Assert.False(Directory.Exists(Other));
    }

    [Fact]
    public void Restore_can_be_continued_with_the_same_undo_folder()
    {
        var a = _pc.File("a.txt", "mine", Older);
        var entries = new[] { Entry(@"%USERPROFILE%\a.txt", "backup"), Entry(@"%USERPROFILE%\b.txt", "backup") };
        Restore(entries[..1]);
        Restore(entries);
        Assert.Equal(2, _report.Restored.Count);
        Undo();
        Assert.Equal([a], Directory.GetFileSystemEntries(_pc.Profile));
        Assert.Equal("mine", File.ReadAllText(a));
    }
}
