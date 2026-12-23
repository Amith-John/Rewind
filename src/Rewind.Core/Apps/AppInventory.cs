using Rewind.Core.Paths;
using Rewind.Core.Storage;

namespace Rewind.Core.Apps;

/// <summary>One program registered under Windows' Uninstall registry keys.</summary>
public record UninstallEntry(string Key, string Name, string? Version, string? Publisher, string? InstallFolder);

/// <summary>Lists installed apps. InstallFolder in the result is a portable path.</summary>
public sealed class AppInventory(Func<IReadOnlyList<UninstallEntry>> readUninstall, WingetClient winget, PathTokens tokens)
{
    // Parts of Windows itself, which every new PC already has
    private static readonly string[] WindowsParts = [@"MSIX\Microsoft.", @"MSIX\MicrosoftCorporationII.", @"MSIX\MicrosoftWindows."];

    private static readonly string[] Runtimes =
    [
        "Microsoft.VCRedist.", "Microsoft.DotNet.", "Microsoft.VCLibs.", "Microsoft.UI.Xaml.",
        "Microsoft.WindowsAppRuntime.", "Microsoft.GameInput", "Microsoft.AppInstaller", "Nvidia.PhysX",
    ];

    public IReadOnlyList<InstalledApp> Read()
    {
        var entries = readUninstall();
        var rows = winget.List();
        var apps = rows.Count > 0 ? FromWinget(rows, entries) : entries.Select(FromRegistry);
        return
        [
            .. apps.DistinctBy(a => a.WingetId is { } id ? "id:" + id : "name:" + a.Name, StringComparer.OrdinalIgnoreCase)
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private IEnumerable<InstalledApp> FromWinget(IReadOnlyList<WingetRow> rows, IReadOnlyList<UninstallEntry> entries)
    {
        var byName = entries.ToLookup(e => e.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (WindowsParts.Any(prefix => row.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
            var same = byName[row.Name];
            // winget shortens very long ids with "…", and a shortened id can't be installed
            var wingetId = row.Source is not null && !row.Id.EndsWith('…') ? row.Id : null;
            yield return new(row.Name, row.Version,
                same.Select(e => e.Publisher).FirstOrDefault(p => p is not null),
                Portable(same.Select(e => e.InstallFolder).FirstOrDefault(f => f is not null)),
                wingetId,
                wingetId is not null ? row.Source : StoreOf(row.Id),
                IsRuntime(row.Id),
                PackageFamily(row.Id));
        }
    }

    private InstalledApp FromRegistry(UninstallEntry e) =>
        new(e.Name, e.Version, e.Publisher, Portable(e.InstallFolder), null, StoreOf(e.Key), false);

    private string? Portable(string? folder) => folder is null ? null : tokens.ToPortable(folder);

    private static string? StoreOf(string id)
    {
        var last = id[(id.LastIndexOf('\\') + 1)..];
        return last.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) ? "steam"
            : last.StartsWith("EpicGames-", StringComparison.OrdinalIgnoreCase) ? "epic"
            : null;
    }

    /// <summary>"MSIX\Name_1.0_x64__hash" belongs to the package family "Name_hash".</summary>
    private static string? PackageFamily(string id)
    {
        if (!id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = id[5..].Split('_');
        return parts.Length > 1 ? $"{parts[0]}_{parts[^1]}" : null;
    }

    private static bool IsRuntime(string id) =>
        PackageFamily(id) is { } family
            ? family[..family.LastIndexOf('_')].Contains("Runtime", StringComparison.OrdinalIgnoreCase)
            : Runtimes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                && !id.StartsWith("Microsoft.DotNet.SDK.", StringComparison.OrdinalIgnoreCase);
}
