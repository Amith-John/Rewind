using Rewind.Core.Service;

namespace Rewind.Core.Tests;

public sealed class AppFilesTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _from, _to;
    private static IEnumerable<string> All => AppFiles.Beside.Append(AppFiles.Exe);

    public AppFilesTests() => (_from, _to) = (_temp.Folder("from"), Path.Combine(_temp.Path, "to"));

    public void Dispose() => _temp.Dispose();

    private bool Release(string version)
    {
        foreach (var name in All) File.WriteAllText(Path.Combine(_from, name), version + name);
        return AppFiles.CopyTo(Path.Combine(_from, AppFiles.Exe), _to);
    }

    private void AssertHas(string version)
    {
        Assert.Equal(All.Order(), Directory.GetFiles(_to).Select(file => Path.GetFileName(file)).Order());
        foreach (var name in All) Assert.Equal(version + name, File.ReadAllText(Path.Combine(_to, name)));
    }

    [Fact]
    public void The_old_single_file_becomes_the_whole_set()
    {
        Directory.CreateDirectory(_to);
        File.WriteAllText(Path.Combine(_to, AppFiles.Exe), "single file");
        Assert.True(Release("one "));
        AssertHas("one ");
        Assert.True(Release("version two "));
        AssertHas("version two ");
    }

    [Fact]
    public void Nothing_else_beside_the_program_is_taken_along()
    {
        File.WriteAllText(Path.Combine(_from, "version.dll"), "planted");
        Release("one ");
        AssertHas("one ");
    }

    [Fact]
    public void A_file_that_cannot_be_replaced_leaves_the_whole_older_version()
    {
        Release("one ");
        foreach (var name in new[] { AppFiles.Beside[0], AppFiles.Beside[^1], AppFiles.Exe })
        {
            using (new FileStream(Path.Combine(_to, name), FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.False(Release("version two "));
            AssertHas("one ");
        }
        Assert.True(Release("version two "));
        AssertHas("version two ");
    }

    [Fact]
    public void A_running_program_is_replaced_and_its_old_file_goes_later()
    {
        Directory.CreateDirectory(_to);
        var exe = Path.Combine(_to, AppFiles.Exe);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        using (var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "-n 60 127.0.0.1") { CreateNoWindow = true })!)
        {
            try
            {
                Assert.True(Release("one "));
                Assert.Equal("one " + AppFiles.Exe, File.ReadAllText(exe));
                Assert.Single(Directory.GetFiles(_to, "*.old"));
            }
            finally { running.Kill(); running.WaitForExit(); }
        }
        Assert.True(Release("version two "));
        AssertHas("version two ");
    }

    [Fact]
    public void A_file_others_can_change_is_replaced_even_when_it_looks_the_same()
    {
        Release("one ");
        var bad = Path.Combine(_to, AppFiles.Beside[1]);
        var time = File.GetLastWriteTimeUtc(bad);
        File.WriteAllText(bad, "bad " + AppFiles.Beside[1]);
        File.SetLastWriteTimeUtc(bad, time);
        AppFiles.CopyTo(Path.Combine(_from, AppFiles.Exe), _to, file => file != bad);
        AssertHas("one ");
    }

    [Fact]
    public void A_program_without_all_its_files_never_replaces_a_whole_one()
    {
        Release("one ");
        using (var large = new FileStream(Path.Combine(_from, AppFiles.Exe), FileMode.Create)) large.SetLength(60_000_000);
        var exe = Path.Combine(_from, AppFiles.Exe);
        Assert.Empty(AppFiles.Missing(exe));
        File.Delete(Path.Combine(_from, AppFiles.Beside[2]));
        Assert.Equal([AppFiles.Beside[2]], AppFiles.Missing(exe));
        Assert.False(AppFiles.CopyTo(exe, _to));
        AssertHas("one ");
    }

    [Fact]
    public void Trust_depends_on_who_may_change_a_file()
    {
        Assert.True(ProtectedFolder.IsTrustedFile(Path.Combine(Environment.SystemDirectory, "notepad.exe")));
        Assert.False(ProtectedFolder.IsTrustedFile(_temp.File("mine.dll")));
        Assert.False(ProtectedFolder.IsTrustedFile(Path.Combine(_temp.Path, "missing.dll")));
    }
}
