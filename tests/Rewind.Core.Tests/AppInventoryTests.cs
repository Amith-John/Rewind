using Microsoft.Win32;
using Rewind.Core.Apps;
using Rewind.Core.Paths;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public class AppInventoryTests
{
    private sealed class FakeRunner(int exitCode, string output) : IProcessRunner
    {
        public List<string> Calls { get; } = [];

        public ProcessResult Run(string exe, IReadOnlyList<string> args, CancellationToken cancel)
        {
            Calls.Add($"{exe} {string.Join(' ', args)}");
            return new(exitCode, output);
        }
    }

    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "winget-list.txt"));
    private static readonly PathTokens Tokens = new(@"C:\Users\me", @"C:\ProgramData");

    private static WingetClient Winget(string output, int exitCode = 0) => new(new FakeRunner(exitCode, output));

    private static IReadOnlyList<InstalledApp> Apps(string wingetOutput, params UninstallEntry[] uninstall) =>
        new AppInventory(() => uninstall, Winget(wingetOutput), Tokens).Read();

    // Lays out a table the way winget does, with full-width characters taking two columns
    private static string Table(params string[][] rows)
    {
        static int Width(string s) => s.Sum(c => c >= 0x2E80 ? 2 : 1);
        var widths = Enumerable.Range(0, rows[0].Length).Select(i => rows.Max(r => Width(r[i])) + 1).ToArray();
        var lines = rows.Select(r => string.Concat(r.Select((cell, i) => cell + new string(' ', widths[i] - Width(cell))))).ToList();
        lines.Insert(1, new string('-', widths.Sum()));
        return string.Join("\r\n", lines) + "\r\n";
    }

    [Fact]
    public void Lists_with_the_terms_accepted_only_when_asked()
    {
        var runner = new FakeRunner(0, "");
        var winget = new WingetClient(runner);

        winget.List();
        winget.List(acceptTerms: true);

        Assert.Equal(["winget list --disable-interactivity", "winget list --disable-interactivity --accept-source-agreements"], runner.Calls);
    }

    [Fact]
    public void Version_is_null_when_winget_is_missing()
    {
        Assert.Equal("v1.30.320", Winget("v1.30.320\r\n").Version());
        Assert.Null(Winget("", -1).Version());
    }

    [Fact]
    public void Parses_real_output()
    {
        var rows = Winget(Fixture).List();

        Assert.Equal(20, rows.Count);
        Assert.Contains(new WingetRow("Discord", "Discord.Discord", "1.0.9275", "winget"), rows);
        Assert.Contains(new WingetRow("WhatsApp", "9NKSQGP7F2NH", "2.2649.103.0", "msstore"), rows);
        Assert.Contains(new WingetRow("Node.js", "OpenJS.NodeJS.LTS", "26.14.0", "winget"), rows);
        Assert.Contains(new WingetRow("Wallpaper Engine", @"ARP\Machine\X64\Steam App 431960", null, null), rows);
        Assert.Contains(rows, r => r.Id == @"MSIX\OpenAI.CodexPrimaryRuntime.v26-1221-1159-0_26.1221.1159.0_x64__3k8sg7r9htsxt" && r.Source == null);
    }

    [Fact]
    public void Ignores_spinner_junk_and_footers_and_works_without_an_Available_column()
    {
        var table = Table(["Name", "Id", "Version", "Source"], ["Git", "Git.Git", "2.56.1", "winget"]);

        var rows = Winget("\r   - \r   \\ \r" + table + "3 upgrades available and this is a long footer line.\r\n\r\nMore text here\r\n").List();

        Assert.Equal([new WingetRow("Git", "Git.Git", "2.56.1", "winget")], rows);
    }

    [Fact]
    public void Slices_full_width_names_and_translated_headers()
    {
        var output = Table(["名称", "ID", "版本", "可用", "源"],
            ["腾讯会议 国际版", "Tencent.Meeting", "3.1", "3.2", "winget"],
            ["ゲーム", @"ARP\User\X64\Game", "1.0", "", ""]);

        Assert.Equal([
            new WingetRow("腾讯会议 国际版", "Tencent.Meeting", "3.1", "winget"),
            new WingetRow("ゲーム", @"ARP\User\X64\Game", "1.0", null),
        ], Winget(output).List());
    }

    [Fact]
    public void Failing_or_missing_winget_gives_no_rows()
    {
        Assert.Empty(Winget(Fixture, 1).List());
        Assert.Empty(Winget("", -1).List());
        Assert.Empty(Winget("No installed package found.").List());
    }

    [Fact]
    public void Sets_source_and_joins_publisher_and_folder_by_name()
    {
        var apps = Apps(Fixture,
            new UninstallEntry("Discord", "discord", "1", "Discord Inc.", @"C:\Users\me\AppData\Local\Discord"));

        var discord = Assert.Single(apps, a => a.Name == "Discord");
        Assert.Equal(new InstalledApp("Discord", "1.0.9275", "Discord Inc.", @"%USERPROFILE%\AppData\Local\Discord",
            "Discord.Discord", "winget", false), discord);
        Assert.Equal("msstore", apps.Single(a => a.WingetId == "9NKSQGP7F2NH").Source);
        var steam = apps.Single(a => a.Name == "Wallpaper Engine");
        Assert.Equal(("steam", (string?)null), (steam.Source, steam.WingetId));
        Assert.Null(apps.Single(a => a.Name == "Paint Launcher").Source);
        Assert.Equal(apps.Select(a => a.Name).Order(StringComparer.OrdinalIgnoreCase), apps.Select(a => a.Name));
    }

    [Fact]
    public void Handles_epic_msix_windows_parts_runtimes_and_duplicates()
    {
        var apps = Apps(Table(["Name", "Id", "Version", "Source"],
            ["Fall Guys", @"ARP\User\X64\EpicGames-0a2d", "Unknown", ""],
            ["Blip", @"MSIX\BlipStudioInc.BlipApp_1.2.9.0_x64__eydxbjyejh39j", "1.2.9.0", ""],
            ["AV1", @"MSIX\Microsoft.AV1VideoExtension_2.0_x64__8wekyb3d8bbwe", "2.0", ""],
            ["Runtime Main", @"MSIX\MicrosoftCorporationII.WinAppRuntime.Main.2_2.7_x64__8w", "2.7", ""],
            ["Mobile devices", @"MSIX\MicrosoftWindows.CrossDevice_0.2_x64__cw5", "0.2", ""],
            ["Codex", @"MSIX\OpenAI.CodexPrimaryRuntime.v1_1.0_x64__3k8", "1.0", ""],
            ["Codex", @"MSIX\OpenAI.CodexPrimaryRuntime.v2_2.0_x64__3k8", "2.0", ""],
            ["VC", "Microsoft.VCRedist.2015+.x64", "14", "winget"],
            ["VC again", "Microsoft.VCRedist.2015+.x64", "14", "winget"],
            ["Desktop", "Microsoft.DotNet.DesktopRuntime.8", "8", "winget"],
            ["SDK", "Microsoft.DotNet.SDK.10", "10", "winget"],
            ["PhysX", "Nvidia.PhysX", "9", "winget"]));

        Assert.Equal(["Blip", "Codex", "Desktop", "Fall Guys", "PhysX", "SDK", "VC"], apps.Select(a => a.Name));
        Assert.Equal(["Codex", "Desktop", "PhysX", "VC"], apps.Where(a => a.IsRuntime).Select(a => a.Name));
        Assert.Equal("epic", apps.Single(a => a.Name == "Fall Guys").Source);
        Assert.Null(apps.Single(a => a.Name == "Fall Guys").Version);
        Assert.Equal("BlipStudioInc.BlipApp_eydxbjyejh39j", apps.Single(a => a.Name == "Blip").PackageFamily);
    }

    [Fact]
    public void Missing_winget_still_lists_apps_with_no_WingetId()
    {
        var apps = new AppInventory(() => [
            new("b", "Beta", "2", "B Co", @"C:\ProgramData\Beta"),
            new("a", "alpha", null, null, null),
            new("a2", "Alpha", null, null, null),
        ], Winget("", -1), Tokens).Read();

        Assert.Equal([
            new InstalledApp("alpha", null, null, null, null, null, false),
            new InstalledApp("Beta", "2", "B Co", @"%PROGRAMDATA%\Beta", null, null, false),
        ], apps);
    }

    [Fact]
    public void Uninstall_keys_leave_out_system_parts_and_survive_odd_values()
    {
        var path = $@"Software\RewindTests\{Guid.NewGuid():N}";
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(path);
            void Add(string key, params (string Name, object Value)[] values)
            {
                using var sub = root.CreateSubKey(key);
                foreach (var (name, value) in values) sub.SetValue(name, value);
            }
            Add("Good", ("DisplayName", "Good App"), ("DisplayVersion", "1.2"), ("Publisher", "Maker"), ("InstallLocation", "\"C:\\Apps\\Good\\\""));
            Add("Odd", ("DisplayName", "Odd App"), ("DisplayVersion", 7), ("Publisher", new byte[] { 1 }), ("InstallLocation", ""), ("SystemComponent", "yes"));
            Add("Component", ("DisplayName", "Part"), ("SystemComponent", 1));
            Add("Update", ("DisplayName", "Update"), ("ParentKeyName", "Good"));
            Add("Nameless", ("DisplayVersion", "1"));
            Add("BadName", ("DisplayName", new byte[] { 1 }));

            Assert.Equal([
                new UninstallEntry("Good", "Good App", "1.2", "Maker", @"C:\Apps\Good"),
                new UninstallEntry("Odd", "Odd App", null, null, null),
            ], UninstallReader.Read(root).OrderBy(e => e.Key));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }
}
