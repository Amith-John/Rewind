using Rewind.Core.Apps;
using Rewind.Core.Storage;

namespace Rewind.Core.Restore;

public enum InstallOutcome { Installed, InstalledNewerVersion, AlreadyPresent, ByHand, Failed }

public record InstallResult(InstallOutcome Outcome, string? Note = null);

/// <summary>Reinstalls apps through winget. Only use it after the user accepted the licence terms.</summary>
public sealed class AppInstaller(WingetClient winget, IProcessRunner runner)
{
    private HashSet<string>? _present;

    public bool IsAvailable => winget.Version() is not null;

    public InstallResult Install(InstalledApp app, CancellationToken cancel)
    {
        if (app.WingetId is null) return new InstallResult(InstallOutcome.ByHand, HowToInstall(app));
        _present ??= winget.List(acceptTerms: true).Select(row => row.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_present.Contains(app.WingetId)) return new InstallResult(InstallOutcome.AlreadyPresent);

        // The Microsoft Store only offers the newest version.
        var version = app.Source == "msstore" ? null : app.Version;
        var code = Run(app, version, cancel);
        if (version is not null && SavedVersionIsUnavailable(code))
        {
            var newest = Describe(Run(app, null, cancel));
            return newest.Outcome == InstallOutcome.Installed ? newest with { Outcome = InstallOutcome.InstalledNewerVersion } : newest;
        }
        return Describe(code);
    }

    public static string HowToInstall(InstalledApp app) => app.Source switch
    {
        "steam" => "Install it from Steam.",
        "epic" => "Install it from the Epic Games Launcher.",
        _ when app.PackageFamily is not null => "Get it from the Microsoft Store or its website.",
        _ when !string.IsNullOrWhiteSpace(app.Publisher) => $"Download it from {app.Publisher}'s website.",
        _ => "Download it from its website.",
    };

    private uint Run(InstalledApp app, string? version, CancellationToken cancel)
    {
        string[] args =
        [
            "install", "--id", app.WingetId!, "--exact", "--source", app.Source ?? "winget",
            .. version is null ? Array.Empty<string>() : ["--version", version],
            "--silent", "--disable-interactivity", "--accept-package-agreements", "--accept-source-agreements",
        ];
        return unchecked((uint)runner.Run(winget.Exe!, args, cancel).ExitCode);
    }

    // No such version, nothing suitable, download failed, or the file behind the old address has changed.
    private static bool SavedVersionIsUnavailable(uint code) =>
        code is 0x8A150017 or 0x8A150014 or 0x8A150010 or 0x8A150008 or 0x8A150011;

    private static InstallResult Describe(uint code) => code switch
    {
        0 => new(InstallOutcome.Installed),
        0x8A150109 or 0x8A15010B => new(InstallOutcome.Installed, "Restart Windows to finish."),
        0x8A150061 or 0x8A15010D or 0x8A15010E or 0x8A15002B => new(InstallOutcome.AlreadyPresent),
        0x8A15010A => new(InstallOutcome.Failed, "Restart Windows, then try again."),
        0x8A15010C => new(InstallOutcome.Failed, "The installer was cancelled."),
        0x8A150107 or 0x8A150008 => new(InstallOutcome.Failed, "It couldn't be downloaded. Check the internet connection."),
        0x8A150105 => new(InstallOutcome.Failed, "This PC ran out of space."),
        0x8A15003A or 0x8A15010F => new(InstallOutcome.Failed, "This PC's rules don't allow it to be installed."),
        0x8A150014 or 0x8A150017 or 0x8A150010 => new(InstallOutcome.Failed, "It's no longer available to download automatically."),
        0x8A150102 => new(InstallOutcome.Failed, "Another app was being installed at the same time."),
        _ => new(InstallOutcome.Failed, "Its installer reported a problem."),
    };
}
