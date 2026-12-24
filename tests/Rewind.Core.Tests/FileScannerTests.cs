using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Rewind.Core.Paths;
using Rewind.Core.Scan;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class FileScannerTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _profile;
    private readonly PathTokens _tokens;
    private readonly List<SkippedItem> _skipped = [];

    public FileScannerTests()
    {
        _profile = _temp.Folder("me");
        _tokens = new PathTokens(_profile, _temp.Folder("ProgramData"));
    }

    public void Dispose() => _temp.Dispose();

    private Dictionary<string, ScannedItem> Scan(FileScanner? scanner = null) =>
        (scanner ?? new FileScanner(ExclusionRules.Default(), _tokens, []))
            .Scan(_profile, _skipped.Add).ToDictionary(item => Path.GetRelativePath(_profile, item.FullPath));

    [Theory]
    [InlineData(@"%USERPROFILE%\AppData\Roaming\discord\Cache\f")]
    [InlineData(@"%USERPROFILE%\AppData\Roaming\discord\Code Cache")]
    [InlineData(@"%USERPROFILE%\AppData\Roaming\x\GPUCache")]
    [InlineData(@"%USERPROFILE%\AppData\Roaming\Code\CachedData")]
    [InlineData(@"%USERPROFILE%\AppData\Local\x\Crashpad")]
    [InlineData(@"%USERPROFILE%\AppData\Local\CrashDumps")]
    [InlineData(@"%USERPROFILE%\AppData\Local\Temp")]
    [InlineData(@"%USERPROFILE%\AppData\Local\Microsoft\Windows\INetCache")]
    [InlineData(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps")]
    [InlineData(@"%USERPROFILE%\AppData\Local\Rewind")]
    [InlineData(@"%USERPROFILE%\NTUSER.DAT")]
    [InlineData(@"%USERPROFILE%\ntuser.dat.LOG1")]
    [InlineData(@"%PROGRAMDATA%\Microsoft\Windows\WER")]
    [InlineData(@"%PROGRAMDATA%\Microsoft\Crypto")]
    [InlineData(@"%PROGRAMDATA%\Package Cache")]
    [InlineData(@"%USERPROFILE%\.cache\huggingface\hub")]
    public void Excluded(string path) => Assert.True(ExclusionRules.Default().IsExcluded(path));

    [Theory]
    [InlineData(@"%USERPROFILE%\Documents\Cache\f")]
    [InlineData(@"%USERPROFILE%\AppData\Roaming\discord\settings.json")]
    [InlineData(@"%USERPROFILE%\AppData\Local\Microsoft\Windows\Fonts\a.ttf")]
    [InlineData(@"%USERPROFILE%\.ssh\config")]
    [InlineData(@"%USERPROFILE%\Documents\NTUSER.DAT")]
    [InlineData(@"%PROGRAMDATA%\Foo\settings.ini")]
    [InlineData(@"%PROGRAMDATA%\Microsoft\Windows\Start Menu\Programs\Ansys\a.lnk")]
    public void Kept(string path) => Assert.False(ExclusionRules.Default().IsExcluded(path));

    [Fact]
    public void Finds_files_and_empty_folders_with_their_details()
    {
        var time = new DateTime(2025, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        _temp.File(@"me\Documents\a.txt", "12345", time);
        _temp.Folder(@"me\Empty");
        var found = Scan();
        Assert.Equal((EntryKind.File, 5L, time), (found[@"Documents\a.txt"].Kind, found[@"Documents\a.txt"].Size, found[@"Documents\a.txt"].ModifiedUtc));
        Assert.Equal(EntryKind.Directory, found["Empty"].Kind);
        Assert.Empty(_skipped);
    }

    [Fact]
    public void Fonts_are_found_inside_an_otherwise_excluded_folder()
    {
        _temp.File(@"me\AppData\Local\Microsoft\Windows\Fonts\a.ttf");
        _temp.File(@"me\AppData\Local\Microsoft\Windows\Explorer\thumbs.db");
        var found = Scan();
        Assert.Contains(@"AppData\Local\Microsoft\Windows\Fonts\a.ttf", found);
        Assert.DoesNotContain(@"AppData\Local\Microsoft\Windows\Explorer\thumbs.db", found);
    }

    [Fact]
    public void Folder_junction_is_a_link_and_is_not_entered()
    {
        var target = _temp.Folder("target");
        _temp.File(@"target\inside.txt");
        var link = Path.Combine(_profile, "link");
        Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!.WaitForExit();
        var found = Scan();
        Assert.Equal((EntryKind.Link, target), (found["link"].Kind, found["link"].LinkTarget));
        Assert.DoesNotContain(@"link\inside.txt", found);
        Directory.Delete(link);
    }

    [Fact]
    public void Cloud_only_file_is_skipped_with_a_reason()
    {
        _temp.File(@"me\OneDrive\cloud.docx");
        _temp.File(@"me\OneDrive\local.docx");
        var found = Scan(new CloudScanner(_tokens));
        Assert.DoesNotContain(@"OneDrive\cloud.docx", found);
        Assert.Contains(@"OneDrive\local.docx", found);
        Assert.Equal("Stored only in the cloud", Assert.Single(_skipped).Reason);
    }

    private sealed class CloudScanner(PathTokens tokens) : FileScanner(ExclusionRules.Default(), tokens, [])
    {
        protected override FileAttributes AttributesOf(FileSystemInfo info) =>
            base.AttributesOf(info) | (info.Name == "cloud.docx" ? (FileAttributes)0x400000 : 0);
    }

    [Fact]
    public void Unreadable_folder_is_skipped_and_the_scan_continues()
    {
        var locked = new DirectoryInfo(_temp.Folder(@"me\a-locked"));
        _temp.File(@"me\z.txt");
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        security.AddAccessRule(deny);
        locked.SetAccessControl(security);
        try
        {
            Assert.Contains("z.txt", Scan());
            Assert.Equal(locked.FullName, Assert.Single(_skipped).Path);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            locked.SetAccessControl(security);
        }
    }

    [Fact]
    public void Destination_inside_a_scanned_folder_is_not_entered()
    {
        var backups = _temp.Folder(@"me\Documents\Rewind Backups");
        _temp.File(@"me\Documents\Rewind Backups\repo.json");
        var found = Scan(new FileScanner(ExclusionRules.Default(), _tokens, [backups]));
        Assert.Equal(["Documents"], found.Keys);
    }

    [Fact]
    public void Path_over_260_characters_and_Tamil_file_name_are_found()
    {
        var deep = Path.Combine("Documents", new string('a', 120), new string('b', 120), "வணக்கம்.txt");
        _temp.File(Path.Combine("me", deep));
        Assert.True(Path.Combine(_profile, deep).Length > 260);
        Assert.Contains(deep, Scan());
    }

    [Fact]
    public void Reads_through_the_map_but_reports_live_paths()
    {
        _temp.File(@"copy\only-in-copy.txt");
        var copy = Path.Combine(_temp.Path, "copy");
        var found = new FileScanner(ExclusionRules.Default(), _tokens, [])
            .Scan(_profile, _skipped.Add, live => copy + live[_profile.Length..]).ToList();
        Assert.Equal(Path.Combine(_profile, "only-in-copy.txt"), Assert.Single(found).FullPath);
    }

    [Fact]
    public void Missing_root_is_reported_not_thrown()
    {
        Assert.Empty(new FileScanner(ExclusionRules.Default(), _tokens, []).Scan(Path.Combine(_temp.Path, "nope"), _skipped.Add));
        Assert.Single(_skipped);
    }
}
