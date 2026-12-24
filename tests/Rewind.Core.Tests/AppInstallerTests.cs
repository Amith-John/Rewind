using Rewind.Core.Apps;
using Rewind.Core.Restore;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

/// <summary>Pretends to be winget. Nothing is ever installed.</summary>
public sealed class FakeWinget : IProcessRunner
{
    public List<string> Installed { get; } = [];
    public List<string> Installs { get; } = [];
    public Func<string, string> NameOf { get; set; } = _ => "App";
    /// <summary>Apps winget lists but can't install.</summary>
    public IReadOnlyList<(string Name, string Id)> OtherRows { get; set; } = [];
    public bool Missing { get; set; }
    public Func<string, uint> OnInstall { get; set; } = _ => 0;

    public ProcessResult Run(string exe, IReadOnlyList<string> args, CancellationToken cancel)
    {
        if (Missing) return new ProcessResult(-1, "");
        if (args[0] == "--version") return new ProcessResult(0, "v1.30.320\r\n");
        if (args[0] == "list")
        {
            var rows = Installed.Select(id => $"{NameOf(id),-10}{id,-40}{"1.0",-10}winget").Concat(OtherRows.Select(row => $"{row.Name,-10}{row.Id,-40}{"1.0",-10}"));
            return new ProcessResult(0, $"{"Name",-10}{"Id",-40}{"Version",-10}Source\r\n{new string('-', 66)}\r\n" + string.Join("\r\n", rows) + "\r\n");
        }
        var line = string.Join(' ', args);
        Installs.Add(line);
        return new ProcessResult(unchecked((int)OnInstall(line)), "");
    }
}

public class AppInstallerTests
{
    private readonly FakeWinget _winget = new();
    private static readonly InstalledApp Discord = new("Discord", "1.0.9275", "Discord Inc.", null, "Discord.Discord", "winget", false);

    private InstallResult Install(InstalledApp app) => new AppInstaller(new WingetClient(_winget), _winget).Install(app, default);

    [Fact]
    public void Asks_for_exactly_the_saved_version()
    {
        Assert.Equal(InstallOutcome.Installed, Install(Discord).Outcome);
        Assert.Equal("install --id Discord.Discord --exact --source winget --version 1.0.9275 --silent --disable-interactivity --accept-package-agreements --accept-source-agreements", Assert.Single(_winget.Installs));
    }

    [Theory]
    [InlineData(0x8A150017)] // that version is gone
    [InlineData(0x8A150008)] // download failed
    [InlineData(0x8A150011)] // the file at that address has changed
    public void Falls_back_to_the_newest_version(uint code)
    {
        _winget.OnInstall = line => line.Contains("--version") ? code : 0;
        Assert.Equal(InstallOutcome.InstalledNewerVersion, Install(Discord).Outcome);
        Assert.Equal(2, _winget.Installs.Count);
    }

    [Fact]
    public void Other_failures_are_not_tried_twice()
    {
        _winget.OnInstall = _ => 0x8A15010C;
        Assert.Equal(new InstallResult(InstallOutcome.Failed, "The installer was cancelled."), Install(Discord));
        Assert.Single(_winget.Installs);
    }

    [Fact]
    public void Store_apps_are_installed_without_a_version()
    {
        Install(new InstalledApp("WhatsApp", "2.26", null, null, "9NKSQGP7F2NH", "msstore", false));
        Assert.Contains("--source msstore --silent", Assert.Single(_winget.Installs));
    }

    [Fact]
    public void App_that_is_already_there_is_left_alone()
    {
        _winget.Installed.Add("Discord.Discord");
        Assert.Equal(InstallOutcome.AlreadyPresent, Install(Discord).Outcome);
        Assert.Empty(_winget.Installs);
    }

    [Theory]
    [InlineData(0x8A150061)]
    [InlineData(0x8A15010D)]
    [InlineData(0x8A15010E)]
    public void Installer_saying_it_is_already_there_is_not_a_failure(uint code)
    {
        _winget.OnInstall = _ => code;
        Assert.Equal(InstallOutcome.AlreadyPresent, Install(Discord).Outcome);
    }

    [Fact]
    public void Needing_a_restart_counts_as_installed()
    {
        _winget.OnInstall = _ => 0x8A150109;
        Assert.Equal(new InstallResult(InstallOutcome.Installed, "Restart Windows to finish."), Install(Discord));
    }

    [Theory]
    [InlineData("steam", "Install it from Steam.")]
    [InlineData("epic", "Install it from the Epic Games Launcher.")]
    [InlineData(null, "Download it from Valve's website.")]
    public void App_without_an_id_is_for_the_user_to_install(string? source, string note)
    {
        Assert.Equal(new InstallResult(InstallOutcome.ByHand, note), Install(new InstalledApp("X", null, "Valve", null, null, source, false)));
        Assert.Empty(_winget.Installs);
    }
}
