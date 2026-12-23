using System.Security.Principal;
using Rewind.Core.Apps;
using Rewind.Core.Backup;
using Rewind.Core.Paths;
using Rewind.Core.Restore;
using Rewind.Core.Scan;
using Rewind.Core.Schedule;
using Rewind.Core.Settings;
using Rewind.Core.Storage;

namespace Rewind.Core.Service;

/// <summary>Where things are and what to use. The defaults are for a real PC; tests replace them.</summary>
public sealed record RewindOptions
{
    public PathTokens Tokens { get; init; } = PathTokens.ForThisPc();
    public string StateFolder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rewind");
    /// <summary>Beside the other state, because undo runs as administrator and must not follow records others could plant.</summary>
    public string UndoRoot { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rewind", "Before restore");
    public string InstallFolder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Rewind");
    public string ExePath { get; init; } = Environment.ProcessPath!;
    public string WindowsDrive { get; init; } = Path.GetPathRoot(Environment.SystemDirectory)!;
    public IProcessRunner Runner { get; init; } = new ProcessRunner();
    public string? WingetPath { get; init; } = WingetLocator.Find();
    public string PcName { get; init; } = Environment.MachineName;
    /// <summary>Only take instructions from a folder that needs administrator rights to change.</summary>
    public bool ProtectState { get; init; } = true;
    /// <summary>Documents, Pictures and so on, wherever the user has moved them.</summary>
    public Func<IReadOnlyList<string>> KnownFolders { get; init; } = FindKnownFolders;
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public Func<IReadOnlyList<UninstallEntry>> ReadUninstall { get; init; } = UninstallReader.Read;
    public Func<byte[]?> CaptureRegistry { get; init; } = () => RegistryDump.Capture(WindowsPreferences.KeysToCapture());
    public Func<IReadOnlyList<string>, IShadowCopy> OpenShadow { get; init; } = roots => new ShadowCopies(roots);
    public Func<IReadOnlyList<string>> DriveRoots { get; init; } = DestinationFinder.DriveRoots;
    public IAppCloser Closer { get; init; } = new AppCloser(TimeSpan.FromSeconds(10));

    private static IReadOnlyList<string> FindKnownFolders()
    {
        const string shellFolders = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
        var downloads = Microsoft.Win32.Registry.GetValue(shellFolders, "{374DE290-123F-4565-9164-39C4925E467B}", null) as string;
        return [.. new[]
        {
            Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic,
        }.Select(Environment.GetFolderPath).Append(downloads ?? "").Where(Path.IsPathFullyQualified)];
    }
}

public sealed class RewindService(RewindOptions options) : IRewindService
{
    private const string ExeName = "Rewind.exe";
    private const string Undone = " undone";

    private sealed record Loaded(Snapshot Snapshot, SettingsCatalog Catalog);

    private readonly WingetClient _winget = new(options.Runner, options.WingetPath);
    private readonly AppSettingsMatcher _matcher = AppSettingsMatcher.Default;
    private Repository? _opened;
    private Loaded? _loaded;

    public ServiceStatus Status()
    {
        var config = Config();
        var repo = FindRepository(config);
        if (repo is null) return new ServiceStatus(config?.LastDestination, false, 0, 0, null, config?.Daily ?? false);
        var (free, total) = repo.Space();
        return new ServiceStatus(Path.GetDirectoryName(repo.Folder), true, free, total,
            LastBackup(repo), config?.Daily ?? false);
    }

    public IReadOnlyList<DestinationChoice> FindDestinations()
    {
        var choices = new List<DestinationChoice>();
        foreach (var root in options.DriveRoots())
        {
            try
            {
                var (free, total) = DriveSpace.Of(root);
                choices.Add(new DestinationChoice(root, LabelOf(root), free, total, Directory.Exists(Repository.FolderIn(root))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return choices;
    }

    public string? WhyNotUsable(string destination)
    {
        if (string.Equals(Path.GetPathRoot(destination), options.WindowsDrive, StringComparison.OrdinalIgnoreCase))
            return "Choose a drive other than the one Windows is on.";
        if (!Directory.Exists(destination)) return "Rewind can't find this folder. Check that the drive is connected.";
        try
        {
            using var probe = new FileStream(Path.Combine(destination, $"rewind-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "Rewind can't save files here. The drive may be full or read-only."; }
        return null;
    }

    public void SetUp(string destination, IReadOnlyList<string> extraFolders, bool daily)
    {
        if (WhyNotUsable(destination) is { } reason) throw new InvalidOperationException(reason);
        if (extraFolders.Any(folder => string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase)
                && string.Equals(folder, options.WindowsDrive, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Choose a folder to add, not the whole Windows drive.");
        if (options.ProtectState) ProtectedFolder.Ensure(options.StateFolder);
        var repo = Repository.Create(destination);
        var schedule = new BackupSchedule(options.Runner);
        if (daily) schedule.Register(InstallApp(), WindowsIdentity.GetCurrent().User!.Value);
        else schedule.Remove();
        new AppConfig(repo.Id, destination, extraFolders, daily).Save(options.StateFolder);
        Use(repo);
    }

    public void OpenBackups(string destination) =>
        Use(Repository.Open(destination) ?? throw new InvalidOperationException("There are no Rewind backups here."));

    public void BackUpNow(IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        var repo = Connected();
        var (apps, notes) = FindApps(repo);
        var roots = Roots(ExtraFolders, apps);
        var scanner = new FileScanner(ExclusionRules.Default(), options.Tokens, [repo.Folder]);
        new BackupEngine(repo, scanner, options.Tokens, options.OpenShadow, options.Clock) { PcName = options.PcName }
            .Run(new BackupRequest(roots, apps, options.CaptureRegistry(), notes), progress, cancel);
        CopyApp(repo.Folder);
    }

    /// <summary>The extra folders chosen during set-up.</summary>
    public IReadOnlyList<string> ExtraFolders => Config()?.ExtraFolders ?? [];

    private AppConfig? Config() =>
        options.ProtectState && !ProtectedFolder.IsTrusted(options.StateFolder) ? null : AppConfig.Load(options.StateFolder);

    /// <summary>When this PC was last backed up. A date in the future means the clock was wrong, so it doesn't count.</summary>
    private DateTime? LastBackup(Repository repo)
    {
        var now = options.Clock.GetUtcNow().UtcDateTime;
        var pc = Repository.PcOf(Repository.IdFor(now, options.PcName));
        var times = repo.ListIds().Where(id => Repository.PcOf(id) == pc).Select(Repository.TimeOf).Where(time => time <= now.AddMinutes(5)).ToList();
        return times.Count > 0 ? times[0] : null;
    }

    /// <summary>When Windows' app installer doesn't answer, what it said last time is still the best way to reinstall the apps.</summary>
    private (IReadOnlyList<InstalledApp> Apps, IReadOnlyList<SkippedItem> Notes) FindApps(Repository repo)
    {
        var apps = new AppInventory(options.ReadUninstall, _winget, options.Tokens).Read();
        if (apps.Count == 0 || apps.Any(app => app.WingetId is not null)) return (apps, []);
        var known = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (repo.ListIds() is [var newest, ..])
                foreach (var app in repo.Load(newest).Apps.Where(app => app.WingetId is not null)) known[app.Name] = app;
        }
        catch (DamagedSnapshotException) { }
        return ([.. apps.Select(app => known.TryGetValue(app.Name, out var old)
                ? app with { WingetId = old.WingetId, Source = old.Source, IsRuntime = old.IsRuntime } : app)],
            [new SkippedItem("List of apps", "Windows' app installer didn't answer, so some apps may need installing by hand")]);
    }

    /// <summary>Called every hour by Windows. Returns true when a backup was made.</summary>
    public bool RunScheduled(CancellationToken cancel)
    {
        var status = Status();
        if (!status.Connected || !BackupSchedule.IsDue(status.LastBackupUtc, options.Clock.GetUtcNow().UtcDateTime)) return false;
        BackUpNow(new Progress<BackupProgress>(), cancel);
        return true;
    }

    public IReadOnlyList<SnapshotInfo> Timeline() =>
        [.. Connected().ListIds().Select(id => new SnapshotInfo(id, Repository.TimeOf(id)))];

    public SnapshotDetails Details(string snapshotId)
    {
        var (snapshot, catalog) = Load(snapshotId);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var apps = snapshot.Apps.Select(app =>
        {
            var settings = _matcher.Match(app, catalog);
            claimed.UnionWith(settings.Where(match => !match.IsRegistry).Select(match => match.Location));
            return new AppInBackup(app.Name, app.Version, app.WingetId is not null, settings.Count > 0,
                settings.Any(match => match.IsGuess), app.IsRuntime, app.WingetId is null ? AppInstaller.HowToInstall(app) : null);
        }).ToList();
        var folders = snapshot.Files.Where(file => file.Kind == EntryKind.File && !claimed.Any(place => PathTokens.IsSameOrInside(file.Path, place)))
            .GroupBy(file => SnapshotFolders.ChoiceFor(file.Path), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key is not null)
            .Select(group => new FolderInBackup(group.Key!, SnapshotFolders.LabelFor(group.Key!), group.Sum(file => file.Size), group.Count()))
            .OrderBy(folder => folder.Label, StringComparer.CurrentCultureIgnoreCase);
        return new SnapshotDetails(snapshot.Id, snapshot.TakenUtc, snapshot.PcName, snapshot.UserName, apps, [.. folders],
            [.. WindowsPreferences.All.Select(group => group.Name)], snapshot.Skipped);
    }

    public IReadOnlyList<BrowseItem> Browse(string snapshotId, string portableFolder)
    {
        var prefix = portableFolder.Length == 0 ? "" : portableFolder + "\\";
        var items = new Dictionary<string, BrowseItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Load(snapshotId).Snapshot.Files)
        {
            if (file.Kind == EntryKind.Link || !file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var end = file.Path.IndexOf('\\', prefix.Length);
            var isFolder = end >= 0 || file.Kind == EntryKind.Directory;
            var path = end < 0 ? file.Path : file.Path[..end];
            var known = items.GetValueOrDefault(path);
            var name = path == "%USERPROFILE%" ? "Your files" : path == "%PROGRAMDATA%" ? "Shared app data" : path[prefix.Length..];
            items[path] = new BrowseItem(path, name, isFolder, (known?.Bytes ?? 0) + file.Size,
                known is null || file.ModifiedUtc > known.ModifiedUtc ? file.ModifiedUtc : known.ModifiedUtc);
        }
        return [.. items.Values.OrderByDescending(item => item.IsFolder).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public RestoreReport CopyOut(string snapshotId, IReadOnlyList<string> portablePaths, string toFolder, CancellationToken cancel)
    {
        ProtectBeforeRestore();
        var report = new RestoreReport();
        var files = Load(snapshotId).Snapshot.Files.Where(file => portablePaths.Any(path => PathTokens.IsSameOrInside(file.Path, path)));
        var undo = new UndoStore(Path.Combine(options.UndoRoot, Repository.IdFor(options.Clock.GetUtcNow().UtcDateTime)));
        new FileRestorer(Connected(), options.Tokens, undo).Restore(files, OverwriteRule.KeepNewer, toFolder, report, cancel);
        return report;
    }

    private void ProtectBeforeRestore()
    {
        if (options.ProtectState) ProtectedFolder.Ensure(options.StateFolder);
    }

    public RestorePreview Preview(RestoreSelection selection) => Restorer().Preview(selection);

    public RestoreReport Restore(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel)
    {
        ProtectBeforeRestore();
        return Restorer().Run(selection, progress, cancel);
    }

    public RestoreSelection? Unfinished() =>
        options.ProtectState && !ProtectedFolder.IsTrusted(options.StateFolder) ? null : RestoreRunner.FindUnfinished(options.StateFolder);

    public void ForgetUnfinished() => RestoreRunner.ForgetUnfinished(options.StateFolder);

    public IReadOnlyList<UndoPoint> UndoPoints()
    {
        if (!Directory.Exists(options.UndoRoot) || (options.ProtectState && !ProtectedFolder.IsTrusted(options.StateFolder))) return [];
        var points = new List<UndoPoint>();
        foreach (var folder in Directory.EnumerateDirectories(options.UndoRoot))
        {
            try { points.Add(new UndoPoint(folder, Repository.TimeOf(Path.GetFileName(folder)))); }
            catch (FormatException) { }
        }
        return [.. points.OrderByDescending(point => point.TakenUtc)];
    }

    public void Undo(UndoPoint point)
    {
        new UndoStore(point.Folder).UndoAll();
        // Kept on disk in case it's needed, but no longer offered.
        Directory.Move(point.Folder, point.Folder + Undone);
    }

    private RestoreRunner Restorer() => new(Connected(), options.Tokens, _matcher, new AppInstaller(_winget, options.Runner),
        options.Closer, options.StateFolder, options.UndoRoot, options.Clock);

    private List<string> Roots(IEnumerable<string> extra, IReadOnlyList<InstalledApp> apps)
    {
        var roots = new List<string> { options.Tokens.UserProfile, options.Tokens.ProgramData };
        foreach (var folder in options.KnownFolders().Concat(extra).Concat(_matcher.FoldersOutsideProfile(apps).Where(Directory.Exists)).OrderBy(folder => folder.Length))
        {
            var path = Path.TrimEndingDirectorySeparator(folder);
            if (path.Length == 0 || roots.Any(root => PathTokens.IsSameOrInside(path, root))) continue;
            roots.RemoveAll(root => PathTokens.IsSameOrInside(root, path));
            roots.Add(path);
        }
        return roots;
    }

    private Repository Connected() => FindRepository(Config())
        ?? throw new InvalidOperationException("Connect your backup drive and try again.");

    private Repository? FindRepository(AppConfig? config)
    {
        if (_opened is not null && File.Exists(Path.Combine(_opened.Folder, "repo.json"))) return _opened;
        var found = config is null ? null : DestinationFinder.Find(config.RepositoryId, [config.LastDestination, .. DestinationFinder.PlacesOn(options.DriveRoots(), config.LastDestination)]);
        if (found is not null) Use(found);
        return found;
    }

    private void Use(Repository repo) => (_opened, _loaded) = (repo, null);

    private Loaded Load(string id)
    {
        if (_loaded is { } loaded && loaded.Snapshot.Id == id) return loaded;
        var repo = Connected();
        var snapshot = repo.Load(id);
        IReadOnlyList<string> keys = [];
        try
        {
            if (snapshot.RegistryPieces.Count > 0) keys = RegistryDump.ShallowKeys([.. snapshot.RegistryPieces.SelectMany(piece => repo.Objects.Get(piece))]);
        }
        catch (Exception e) when (e is DamagedPieceException or InvalidDataException) { }
        return _loaded = new Loaded(snapshot, new SettingsCatalog(snapshot.Files.Select(file => file.Path), keys));
    }

    /// <summary>Puts the app on this PC, so the daily backup doesn't depend on the backup drive.</summary>
    private string InstallApp()
    {
        CopyApp(options.InstallFolder);
        return Path.Combine(options.InstallFolder, ExeName);
    }

    private void CopyApp(string folder)
    {
        var target = new FileInfo(Path.Combine(folder, ExeName));
        var source = new FileInfo(options.ExePath);
        if (string.Equals(source.FullName, target.FullName, StringComparison.OrdinalIgnoreCase)) return;
        if (target.Exists && target.Length == source.Length && target.LastWriteTimeUtc == source.LastWriteTimeUtc) return;
        Directory.CreateDirectory(folder);
        try { source.CopyTo(target.FullName, overwrite: true); }
        catch (IOException) when (target.Exists) { } // In use right now; the older copy still works.
    }

    private static string LabelOf(string root)
    {
        try
        {
            var label = root.Length == 3 ? new DriveInfo(root).VolumeLabel : "";
            return label.Length > 0 ? $"{label} ({root[..2]})" : root;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return root; }
    }
}
