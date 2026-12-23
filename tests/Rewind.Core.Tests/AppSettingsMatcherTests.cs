using Rewind.Core.Apps;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public class AppSettingsMatcherTests
{
    private const string Roaming = @"%USERPROFILE%\AppData\Roaming";
    private const string Local = @"%USERPROFILE%\AppData\Local";

    private static InstalledApp App(string name, string? id = null, string? publisher = null, string? folder = null, string? family = null) =>
        new(name, null, publisher, folder, id, null, false, family);

    private static SettingsCatalog Catalog(string[] paths, params string[] keys) => new(paths, keys);

    private static IEnumerable<string> Locations(InstalledApp app, SettingsCatalog catalog) =>
        AppSettingsMatcher.Default.Match(app, catalog).Select(m => m.Location);

    [Fact]
    public void Rule_returns_only_what_the_backup_has()
    {
        var catalog = Catalog([Roaming + @"\discord\settings.json", Local + @"\Discord\app.exe"],
            @"HKCU\Software\Discord\Modules", @"HKCU\Software\Other");

        var matches = AppSettingsMatcher.Default.Match(App("Discord", "Discord.Discord"), catalog);

        Assert.Equal([new(Roaming + @"\discord", false, false), new(@"HKCU\Software\Discord", true, false)], matches);
    }

    [Fact]
    public void Everything_with_a_version_in_its_name_matches_by_rule()
    {
        var matches = AppSettingsMatcher.Default.Match(App("Everything 1.4.1.1032 (x64)", "voidtools.Everything"),
            Catalog([Roaming + @"\Everything\Everything.ini"]));

        Assert.Equal([new(Roaming + @"\Everything", false, false)], matches);
    }

    [Fact]
    public void Wildcards_single_files_and_name_prefixes_work()
    {
        var catalog = Catalog([
            Local + @"\Packages\Claude_abc\settings", Local + @"\Packages\Claudette\x",
            @"%USERPROFILE%\.gitconfig", Roaming + @"\Microsoft\Templates\a.dotx",
        ]);

        Assert.Equal([Local + @"\Packages\Claude_abc"], Locations(App("Claude", "Anthropic.Claude"), catalog));
        Assert.Equal([@"%USERPROFILE%\.gitconfig"], Locations(App("Git", "Git.Git"), catalog));
        Assert.Equal([Roaming + @"\Microsoft\Templates"], Locations(App("Microsoft Office Home 2024 - en-us"), catalog));
        Assert.Empty(Locations(App("Local AI Manager for Microsoft 365"), catalog));
    }

    [Fact]
    public void A_rule_is_never_topped_up_with_guesses() =>
        Assert.Empty(Locations(App("Discord", "Discord.Discord"), Catalog([Local + @"\Discord\x"])));

    [Fact]
    public void Store_app_uses_its_package_folder()
    {
        var matches = AppSettingsMatcher.Default.Match(App("Blip", family: "BlipStudioInc.BlipApp_eydx"),
            Catalog([Local + @"\Packages\BlipStudioInc.BlipApp_eydx\LocalState\a", Roaming + @"\Blip\a"]));

        Assert.Equal([new(Local + @"\Packages\BlipStudioInc.BlipApp_eydx", false, false)], matches);
    }

    [Fact]
    public void Unknown_app_is_guessed_under_its_publisher()
    {
        var catalog = Catalog([Local + @"\Bar\Foo\config.ini", Local + @"\Bar\Other\x"], @"HKCU\Software\Bar\Foo\Window");

        var matches = AppSettingsMatcher.Default.Match(App("Foo", publisher: "Bar Inc."), catalog);

        Assert.Equal([new(Local + @"\Bar\Foo", false, true), new(@"HKCU\Software\Bar\Foo", true, true)], matches);
    }

    [Fact]
    public void Guesses_by_name_in_every_settings_root()
    {
        var catalog = Catalog([
            Roaming + @"\Foo Tool\a", @"%USERPROFILE%\AppData\LocalLow\foo-tool\a", @"%PROGRAMDATA%\FooTool\a",
        ], @"HKCU\Software\FooTool");

        Assert.Equal([Roaming + @"\Foo Tool", @"%USERPROFILE%\AppData\LocalLow\foo-tool", @"%PROGRAMDATA%\FooTool", @"HKCU\Software\FooTool"],
            Locations(App("Foo Tool version 2.1 (x64)"), catalog));
    }

    [Fact]
    public void Non_english_names_are_guessed() =>
        Assert.Equal([Roaming + @"\腾讯会议"], Locations(App("腾讯会议 3.1"), Catalog([Roaming + @"\腾讯会议\a"])));

    [Fact]
    public void Microsoft_never_matches_as_a_publisher_folder()
    {
        var catalog = Catalog([Roaming + @"\Microsoft\Windows\a", Local + @"\Microsoft\x"], @"HKCU\Software\Microsoft\Windows");

        Assert.Empty(Locations(App("Foo", publisher: "Microsoft Corporation"), catalog));
    }

    [Fact]
    public void Never_guesses_short_names_program_folders_or_reserved_places()
    {
        var catalog = Catalog([
            Roaming + @"\Go\a", Local + @"\Programs\Foo\a", Local + @"\Temp\Foo\a", Local + @"\Packages\Foo\a",
            Local + @"\Foo\app\foo.exe", Roaming + @"\Foo\settings",
        ]);

        Assert.Empty(Locations(App("Go"), catalog));
        Assert.Equal([Roaming + @"\Foo"], Locations(App("Foo", folder: Local + @"\Foo\app"), catalog));
    }

    [Fact]
    public void Catalog_is_read_only_once()
    {
        var reads = 0;
        IEnumerable<string> Paths()
        {
            reads++;
            yield return Roaming + @"\Foo\a";
        }
        var catalog = new SettingsCatalog(Paths(), []);

        Locations(App("Foo"), catalog);
        Locations(App("Everything", "voidtools.Everything"), catalog);
        Locations(App("Foo"), catalog);

        Assert.Equal(1, reads);
    }

    [Fact]
    public void Knows_processes_sign_in_and_folders_outside_the_profile()
    {
        var matcher = AppSettingsMatcher.Default;

        Assert.Equal(["wallpaper32", "wallpaper64"], matcher.ProcessesOf(App("Wallpaper Engine")));
        Assert.Empty(matcher.ProcessesOf(App("Foo")));
        Assert.True(matcher.NeedsSignIn(App("Discord", "Discord.Discord")));
        Assert.False(matcher.NeedsSignIn(App("Everything", "voidtools.Everything")));
        Assert.Equal([@"C:\Program Files (x86)\MSI Afterburner\Profiles"],
            matcher.FoldersOutsideProfile([App("MSI Afterburner", "Guru3D.Afterburner"), App("Discord", "Discord.Discord")]));
    }

    [Fact]
    public void Rules_can_come_from_json()
    {
        var matcher = AppSettingsMatcher.FromJson("""[{ "names": ["Foo"], "folders": ["%APPDATA%\\Bar*"] }]""");

        Assert.Equal([Roaming + @"\Barely"], matcher.Match(App("Foo 2"), Catalog([Roaming + @"\Barely\a"])).Select(m => m.Location));
    }
}
