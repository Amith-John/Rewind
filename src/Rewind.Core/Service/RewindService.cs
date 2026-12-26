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
    /// <summary>Whether this program has administrator rights.</summary>
    public bool IsElevated { get; init; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    /// <summary>Where copying files out keeps what it replaces when it runs without those rights.</summary>
    public string OwnUndoRoot { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rewind", "Before copy");
    public BackgroundSignal Background { get; init; } = new("Rewind.Background");
    public BackupNews News { get; init; } = new("Rewind");
    /// <summary>Longest part of a .rewind file saved to a path, or 0 for one piece.</summary>
    public Func<string, long> PartBytes { get; init; } = path => DriveSpace.HasSmallFiles(path) ? ArchiveFile.Fat32PartBytes : 0;
    public Func<IReadOnlyList<UninstallEntry>> ReadUninstall { get; init; } = UninstallReader.Read;
    public Func<byte[]?> CaptureRegistry { get; init; } = () => RegistryDump.Capture(WindowsPreferences.KeysToCapture());
    public Func<IReadOnlyList<string>, IShadowCopy> OpenShadow { get; init; } = roots => new ShadowCopies(roots);
    public Func<IReadOnlyList<string>> DriveRoots { get; init; } = DestinationFinder.DriveRoots;
    public Func<IReadOnlyList<Shortcut>> ReadStartMenu { get; init; } = UnlistedApps.ReadStartMenu;
    public IReadOnlyList<string> ProgramFolders { get; init; } = UnlistedApps.ProgramFolders();
    public MachineSettings Machine { get; init; } = MachineSettings.ThisPc;
    /// <summary>Program files of Windows services.</summary>
    public Func<IReadOnlyList<string>> ServicePrograms { get; init; } = FindServicePrograms;
    /// <summary>Encrypts and decrypts this person's remembered keys. Tests replace it.</summary>
    public KeyStore? Keys { get; init; }
    public IAppCloser Closer { get; init; } = new AppCloser(TimeSpan.FromSeconds(10));

    private static IReadOnlyList<string> FindServicePrograms()
    {
        using var services = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (services is null) return [];
        var found = new List<string>();
        foreach (var name in services.GetSubKeyNames())
        {
            try
            {
                using var service = services.OpenSubKey(name);
                if (service?.GetValue("ImagePath") is string program) found.Add(program);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return found;
    }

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
    private const string Undone = " undone";

    private sealed record Loaded(Snapshot Snapshot, SettingsCatalog Catalog);

    private readonly WingetClient _winget = new(options.Runner, options.WingetPath);
    private readonly AppSettingsMatcher _matcher = AppSettingsMatcher.Default;
    private readonly KeyStore _keys = options.Keys ?? new KeyStore(Path.Combine(options.StateFolder, "Keys"));
    private Repository? _opened;
    private ArchiveFile? _file;
    private Loaded? _loaded;
    private string? _lastUndo;

    public ServiceStatus Status()
    {
        var config = Config();
        if (_file is not null) return new ServiceStatus(_file.Path, _file.IsReachable, 0, 0,
            _file.ListIds() is [var newest, ..] ? Repository.TimeOf(newest) : null, config?.EveryHours ?? 0);
        var repo = FindRepository(config);
        if (repo is null) return new ServiceStatus(config?.LastDestination, false, 0, 0, null, config?.EveryHours ?? 0);
        var (free, total) = repo.Space();
        return new ServiceStatus(Path.GetDirectoryName(repo.Folder), true, free, total,
            LastBackup(repo), config?.EveryHours ?? 0);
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
        // With administrator rights it may still work, and that is tried when the choice is saved.
        catch (UnauthorizedAccessException) when (!options.IsElevated) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "Rewind can't save files here. The drive may be full or read-only."; }
        return null;
    }

    public NewKey MakeKey(string password) => NewKey.Make(password);

    /// <summary>Beside the settings. See the app's QuitMark.</summary>
    public const string QuitFile = "quit.txt";

    public void SetUp(string destination, IReadOnlyList<string> extraFolders, int everyHours, CopyChoices? copies = null, string? password = null, NewKey? newKey = null, bool duringBackup = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(everyHours);
        if (WhyNotUsable(destination) is { } reason) throw new InvalidOperationException(reason);
        if (extraFolders.Any(folder => string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase)
                && string.Equals(folder, options.WindowsDrive, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Choose a folder to add, not the whole Windows drive.");
        ProtectSettings();
        var repo = Repository.Open(destination);
        if (repo is null)
        {
            repo = Repository.Create(destination, newKey?.Info);
            if (newKey is not null)
            {
                repo.UseKey(newKey.Key);
                _keys.Save(repo.Id, newKey.Key);
            }
        }
        else if (repo.IsEncrypted)
        {
            // The recovery key just shown wouldn't open them.
            if (newKey is not null) throw new InvalidOperationException("There are encrypted backups here already. Choose this place again to use them.");
            if (!TryUnlock(repo)) _keys.Save(repo.Id, repo.Unlock(password ?? throw new LockedBackupException()));
        }
        else
        {
            RefuseIfDowngraded(repo.Id, isEncrypted: false);
            if (newKey is not null)
                throw new InvalidOperationException("The backups here aren't encrypted, and can't be changed. Choose another folder for encrypted ones.");
        }
        var before = Config();
        if (duringBackup && before?.RepositoryId != repo.Id) throw new InvalidOperationException("The place for backups can't be changed while a backup is running.");
        try { SaveSetUp(repo, destination, extraFolders, everyHours, copies, duringBackup); }
        catch
        {
            // Automatic backups that worked until now must go on as they were.
            _opened = null;
            if (before is null) AppConfig.Forget(options.StateFolder);
            else
            {
                before.Save(options.StateFolder);
                if (before.EveryHours > 0) new BackupSchedule(options.Runner).StartNow();
            }
            throw;
        }
    }

    private void SaveSetUp(Repository repo, string destination, IReadOnlyList<string> extraFolders, int everyHours, CopyChoices? copies, bool duringBackup)
    {
        var schedule = new BackupSchedule(options.Runner);
        var before = Config();
        new AppConfig(repo.Id, destination, extraFolders, everyHours, copies ?? before?.Copies, before?.LastFile).Save(options.StateFolder);
        Use(repo);
        // The background app reads the new settings itself. Stopping it here would stop its backup.
        if (duringBackup && before?.EveryHours > 0 && everyHours > 0) return;
        if (duringBackup && everyHours == 0)
        {
            schedule.Remove();
            return;
        }
        // After the settings are saved, because the background app reads them as soon as it starts. It is told to stop first,
        // so a new version can take the place of the old one.
        options.Background.Stop();
        if (everyHours > 0)
        {
            // Asking for automatic backups outweighs an earlier "Quit".
            File.Delete(Path.Combine(options.StateFolder, QuitFile));
            schedule.Register(InstallApp(), WindowsIdentity.GetCurrent().User!.Value);
            schedule.StartNow();
        }
        else schedule.Remove();
    }

    private void ProtectSettings()
    {
        if (!options.ProtectState) return;
        ProtectedFolder.Ensure(options.StateFolder);
        ProtectedFolder.MakePrivate(Path.Combine(options.StateFolder, "Keys"));
    }

    public PlaceInfo Inspect(string place)
    {
        if (ArchiveFile.IsName(place) && !Directory.Exists(place))
        {
            if (!File.Exists(place)) return new PlaceInfo(BackupsHere.None, false);
            if (_file is { } open && IsSame(open.Path, place)) return new PlaceInfo(BackupsHere.Open, open.IsEncrypted);
            using var file = ArchiveFile.Open(place);
            return new PlaceInfo(!file.IsLocked || TryUnlock(file) ? BackupsHere.Open : BackupsHere.NeedsPassword, file.IsEncrypted);
        }
        if (Repository.Open(place) is not { } repo) return new PlaceInfo(BackupsHere.None, false);
        return new PlaceInfo(!repo.IsLocked || TryUnlock(repo) ? BackupsHere.Open : BackupsHere.NeedsPassword, repo.IsEncrypted);
    }

    public void OpenBackups(string destination, string? password = null)
    {
        if (ArchiveFile.IsName(destination) && !Directory.Exists(destination))
        {
            _file?.Dispose();
            _file = null;
            var file = ArchiveFile.Open(destination);
            try
            {
                if (file.IsLocked && !TryUnlock(file)) file.Unlock(password ?? throw new LockedBackupException());
                if (file.ListIds().Count == 0) throw new InvalidOperationException("There are no finished backups in this file.");
            }
            catch
            {
                file.Dispose();
                throw;
            }
            (_file, _loaded) = (file, null);
            return;
        }
        var repo = Repository.Open(destination) ?? throw new InvalidOperationException("There are no Rewind backups here.");
        if (repo.IsLocked && !TryUnlock(repo)) repo.Unlock(password ?? throw new LockedBackupException());
        Use(repo);
    }

    public void CheckPassword(string file, string password)
    {
        using var archive = ArchiveFile.Open(file);
        archive.Unlock(password);
    }

    public string? LastSavedFile() => Config()?.LastFile;

    public SavedFile SaveToFile(string path, string? password, NewKey? newKey, IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        if (!path.EndsWith(ArchiveFile.Extension, StringComparison.OrdinalIgnoreCase)) path += ArchiveFile.Extension;
        path = Path.GetFullPath(path);
        var repo = Connected();
        if (repo.ListIds().Count == 0) throw new InvalidOperationException("Make a backup first, then save it as a file.");
        if (PathTokens.IsSameOrInside(path, repo.Folder)) throw new InvalidOperationException("Choose a place outside the Rewind Backups folder.");
        ProtectSettings();

        var isNew = !File.Exists(path);
        if (!isNew && newKey is not null) throw new InvalidOperationException("This file exists already. Choose it again to add to it.");
        var file = isNew ? ArchiveFile.Create(path, newKey?.Info, newKey?.Key, options.PartBytes(path)) : ArchiveFile.Open(path, writable: true);

        try
        {
            using (file)
            {
                if (!isNew && !file.IsEncrypted)
                {
                    RefuseIfDowngraded(file.Id, isEncrypted: false);
                    if (_keys.IsMarked(path) && !_keys.IsKnownOpen(file.Id)) throw new InvalidOperationException(Downgraded);
                }
                if (newKey is not null) _keys.Save(file.Id, newKey.Key);
                if (file.IsLocked && !TryUnlock(file)) _keys.Save(file.Id, file.Unlock(password ?? throw new LockedBackupException()));
                if (isNew || file.IsEncrypted) _keys.MarkFile(path, file.IsEncrypted);
                if (!file.IsEncrypted) _keys.RememberOpen(file.Id);
                var result = new ArchiveSaver(repo, file).Run(options.Clock.GetUtcNow().UtcDateTime, progress, cancel);
                if (Config() is { } config) (config with { LastFile = path }).Save(options.StateFolder);
                return new SavedFile(result.Added, result.Problems);
            }
        }
        catch (Exception e)
        {
            // Half a file nobody finished making would only confuse. An older one still holds its last save.
            if (isNew)
            {
                ArchiveFile.Delete(path);
                _keys.MarkFile(path, isEncrypted: false);
            }
            if (e is IOException && (e.HResult & 0xFFFF) is 112 or 39) throw new IOException("There isn't enough space for this file. "
                + (isNew ? "Choose another drive." : "It still holds what was saved before."), e);
            throw;
        }
    }

    private bool TryUnlock(Repository repo) => _keys.Load(repo.Id) is { } key && repo.KeyInfo!.IsFor(key) && Do(() => repo.UseKey(key));
    private bool TryUnlock(ArchiveFile file) => _keys.Load(file.Id) is { } key && file.KeyInfo!.IsFor(key) && Do(() => file.UseKey(key));

    private static bool Do(Action action)
    {
        action();
        return true;
    }

    /// <summary>Somebody with the drive could swap an encrypted backup for an unencrypted one, to be handed the next files in the open.</summary>
    private void RefuseIfDowngraded(Guid id, bool isEncrypted)
    {
        if (!isEncrypted && _keys.Knows(id)) throw new InvalidOperationException(Downgraded);
    }

    private const string Downgraded = "These backups used to be encrypted and no longer are, so somebody may have changed them. Rewind won't add to them. Choose another place.";

    private static bool IsSame(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    public void BackUpNow(IProgress<BackupProgress> progress, CancellationToken cancel)
    {
        var started = options.Clock.GetUtcNow().UtcDateTime;
        DrivePriority.UseNormal();
        var repo = Connected();
        RefuseIfDowngraded(repo.Id, repo.IsEncrypted);
        // Says so now, and not after minutes of getting ready.
        repo.Lock().Dispose();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var teller = options.News.Tell(stop.Cancel);
        _isTelling = teller is not null;
        try { BackUp(repo, new Told(progress, teller, started), started, stop.Token); }
        finally { _isTelling = false; }
    }

    private volatile bool _isTelling;

    public BackupProgress? BackupElsewhere() => _isTelling ? null : options.News.Read();
    public void StopBackupElsewhere() => options.News.AskToStop();

    /// <summary>Passes progress on to the window here and to one that may be open elsewhere.</summary>
    private sealed class Told(IProgress<BackupProgress> here, BackupNews.Teller? elsewhere, DateTime startedUtc) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value)
        {
            value = value with { StartedUtc = startedUtc };
            elsewhere?.Report(value);
            here.Report(value);
        }
    }

    private void BackUp(Repository repo, IProgress<BackupProgress> progress, DateTime started, CancellationToken cancel)
    {
        void Prepare(string step) => progress.Report(new BackupProgress(0, 0, "") { Phase = BackupPhase.Preparing, Step = step });
        Prepare("Listing your apps");
        var (apps, notes, registry) = Patience.Run(() =>
        {
            var (found, problems) = FindApps(repo);
            var said = problems.ToList();
            Prepare("Measuring the apps to copy whole");
            var copies = WithCopies(found, repo, said);
            Prepare("Reading Windows and app settings");
            return (copies, said, options.CaptureRegistry());
        }, cancel);
        var roots = Roots(ExtraFolders, apps);
        var scanner = new FileScanner(ExclusionRules.Default(), options.Tokens, [repo.Folder]);
        var snapshot = new BackupEngine(repo, scanner, options.Tokens, options.OpenShadow, options.Clock) { PcName = options.PcName, StartedUtc = started }
            .Run(new BackupRequest(roots, apps, registry, notes), progress, cancel);
        AppFiles.CopyTo(options.ExePath, repo.Folder);
        Remember(repo, NoteOn(snapshot));
        // The window can't keep the answer, so it is worked out here.
        if (!cancel.IsCancellationRequested) MeasureBackups(cancel);
    }

    public BackgroundState Background() => options.Background.State();
    public bool AskForBackup() => !IsAutomaticOlder() && options.Background.AskForBackup();

    public bool IsAutomaticOlder()
    {
        if (Config() is not { EveryHours: > 0 }) return false;
        var installed = new FileInfo(Path.Combine(options.InstallFolder, AppFiles.Exe));
        return options.Background.State() == BackgroundState.Older
            || (installed.Exists && !AppFiles.IsSame(options.ExePath, installed.FullName) && installed.LastWriteTimeUtc < File.GetLastWriteTimeUtc(options.ExePath));
    }

    public void WakeBackground()
    {
        if (Config() is not { EveryHours: > 0 } || IsAutomaticOlder() || options.Background.State() != BackgroundState.NotRunning) return;
        File.Delete(Path.Combine(options.StateFolder, QuitFile));
        new BackupSchedule(options.Runner).StartNow();
    }

    /// <summary>True when the backups are encrypted and only an administrator can get at the key this PC remembers.</summary>
    public bool IsKeyOutOfReach() => options.ProtectState && !options.IsElevated && FindRepository(Config()) is { IsLocked: true };

    /// <summary>After somebody else changed the settings. A key that was just used stays usable until the window closes.</summary>
    public void LookAgain(string destination, string? password, NewKey? newKey)
    {
        (_opened, _loaded) = (null, null);
        if (Repository.Open(destination) is not { IsLocked: true } repo) return;
        if (newKey is not null && repo.KeyInfo!.IsFor(newKey.Key)) repo.UseKey(newKey.Key);
        else if (password is not null) repo.Unlock(password);
        else return;
        Use(repo);
    }

    private static BackupNote NoteOn(Snapshot snapshot) => new(snapshot.Id, snapshot.Stats?.NewBytes, snapshot.Stats?.Seconds,
        snapshot.Files.Count(file => file.Kind == EntryKind.File), snapshot.Apps.Count, snapshot.Skipped.Count);

    private HistoryInfo? Remember(Repository repo, BackupNote? news = null)
    {
        try
        {
            var place = Path.GetDirectoryName(repo.Folder)!;
            var (free, total) = repo.Space();
            var root = Path.GetPathRoot(place)!;
            string? name = null;
            try { name = root.Length == 3 ? new DriveInfo(root).VolumeLabel : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var before = HistoryInfo.Load(options.StateFolder, repo.Id);
            var now = (before ?? new HistoryInfo(repo.Id, null, place, 0, 0, default, null, null, []))
                .With(repo.ListIds(), news) with { DriveName = string.IsNullOrWhiteSpace(name) ? null : name, Place = place, BytesFree = free, BytesTotal = total, SeenUtc = options.Clock.GetUtcNow().UtcDateTime };
            // Not every look needs writing down.
            if (before is null || news is not null || now.SeenUtc - before.SeenUtc > TimeSpan.FromHours(1) || !before.Backups.SequenceEqual(now.Backups) || before.Place != place) Keep(now);
            return now;
        }
        catch (IOException) { return null; }
    }

    // Before the first set-up the folder isn't protected yet, and then nothing is kept.
    private void Keep(HistoryInfo info)
    {
        if (Config() is not null) info.Save(options.StateFolder);
    }

    public HistoryInfo? History()
    {
        if (_file is not null) return null;
        var config = Config();
        if (FindRepository(config) is { } repo) return Remember(repo);
        return config is null ? null : HistoryInfo.Load(options.StateFolder, config.RepositoryId);
    }

    public HistoryInfo? MeasureBackups(CancellationToken cancel = default)
    {
        if (History() is not { } info || _opened is not { } repo || repo.Id != info.RepositoryId) return null;
        var newest = info.Backups.FirstOrDefault()?.Id;
        if (info.BackupBytes is not null && info.MeasuredFor == newest) return info;
        try
        {
            var bytes = new DirectoryInfo(repo.Folder).EnumerateFiles("*", SearchOption.AllDirectories)
                .TakeWhile(_ => !cancel.IsCancellationRequested).Sum(file => file.Length);
            if (cancel.IsCancellationRequested) return null;
            info = info with { BackupBytes = bytes, MeasuredFor = newest };
            Keep(info);
            return info;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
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

    public IReadOnlyList<CopyableApp> FindCopyableApps()
    {
        var choices = Config()?.Copies;
        var services = options.ServicePrograms();
        var apps = ListApps();
        var wingetAnswered = apps.Any(app => app.WingetId is not null);
        return [.. apps.Select(app => (App: app, Folder: FolderToCopy(app))).Where(item => item.Folder is not null).Select(item =>
        {
            var (app, folder) = (item.App, item.Folder!);
            var warning = WhyNotAutomatic(app, folder, services, wingetAnswered);
            return new CopyableApp(app.Name, folder, SizeOf(folder), IsChosen(app, warning, choices), warning);
        }).OrderByDescending(app => app.IsChosen).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>Everything Windows lists, and programs that only show in the Start menu.</summary>
    private IReadOnlyList<InstalledApp> ListApps()
    {
        var uninstall = options.ReadUninstall();
        var listed = new AppInventory(() => uninstall, _winget, options.Tokens).Read();
        var extra = UnlistedApps.Find(options.ReadStartMenu(), uninstall, [.. listed.Select(app => app.Name)], options.ProgramFolders);
        return [.. listed.Concat(extra.Select(app => app with { InstallFolder = options.Tokens.ToPortable(app.InstallFolder!) }))
            .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)];
    }

    // Drivers and Microsoft's own programs are too tied to Windows, and Store apps can't be copied at all.
    private string? FolderToCopy(InstalledApp app)
    {
        if (app.WingetId is not null || app.PackageFamily is not null || app.IsRuntime || app.InstallFolder is null) return null;
        if (app.Publisher?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true || app.Name.Contains("driver", StringComparison.OrdinalIgnoreCase)
            || app.Name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase)) return null;
        var folder = app.InstallFolder;
        if (folder.StartsWith("%USERPROFILE%", StringComparison.OrdinalIgnoreCase)) folder = options.Tokens.UserProfile + folder["%USERPROFILE%".Length..];
        if (folder.StartsWith("%PROGRAMDATA%", StringComparison.OrdinalIgnoreCase)) folder = options.Tokens.ProgramData + folder["%PROGRAMDATA%".Length..];
        return CopyRules.Tidy(folder) is { } tidy && IsOneApp(tidy) && Directory.Exists(tidy) ? tidy : null;
    }

    private bool IsOneApp(string folder) => CopyRules.IsOneApp(folder, options.Tokens, options.ProgramFolders, options.WindowsDrive);

    private static bool IsChosen(InstalledApp app, string? warning, CopyChoices? choices) =>
        choices?.Always.Contains(app.Name) == true || (warning is null && choices?.Never.Contains(app.Name) != true);

    /// <summary>Null when Rewind copies the app without being asked.</summary>
    private static string? WhyNotAutomatic(InstalledApp app, string folder, IReadOnlyList<string> services, bool wingetAnswered)
    {
        // Some installers write their paths with doubled slashes.
        if (services.Any(program => program.Replace(@"\\", @"\").Contains(folder + "\\", StringComparison.OrdinalIgnoreCase)))
            return "It runs a background service, so a copy may not work.";
        if (app.Source == "steam") return "Steam can download it again.";
        if (app.Source == "epic") return "Epic Games can download it again.";
        if (CopyRules.DownloadableAgain(folder) is { } reason) return reason;
        return wingetAnswered ? null : "Windows' app installer didn't answer, so Rewind can't tell whether this can be reinstalled.";
    }

    /// <summary>Adds the whole-app copies. Nothing here may stop a backup: an app that causes trouble is left out with a note.</summary>
    private IReadOnlyList<InstalledApp> WithCopies(IReadOnlyList<InstalledApp> apps, Repository repo, List<SkippedItem> notes)
    {
        var choices = Config()?.Copies;
        var services = options.ServicePrograms();
        var wingetAnswered = apps.Any(app => app.WingetId is not null) && notes.Count == 0;
        var before = CopiedLastTime(repo);
        // An automatic copy must never crowd out the user's own files or older backups.
        var room = repo.Space().Free / 2;
        var result = new List<InstalledApp>();
        foreach (var app in apps)
        {
            if (FolderToCopy(app) is not { } folder) { result.Add(app); continue; }
            var known = before.Contains(app.Name) && choices?.Never.Contains(app.Name) != true;
            if (!known && !IsChosen(app, WhyNotAutomatic(app, folder, services, wingetAnswered), choices)) { result.Add(app); continue; }
            try
            {
                if (!known && choices?.Always.Contains(app.Name) != true)
                {
                    var size = SizeOf(folder);
                    if (size > room)
                    {
                        notes.Add(new SkippedItem(app.Name, "Not copied whole, because it would take more than half of the free space. Tick it in Settings to copy it anyway."));
                        result.Add(app);
                        continue;
                    }
                    room -= size;
                }
                result.Add(app with { Copy = options.Machine.Capture(app.Name, folder) with { Folder = options.Tokens.ToPortable(folder) } });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                notes.Add(new SkippedItem(app.Name, "Couldn't be copied whole"));
                result.Add(app);
            }
        }
        return result;
    }

    private HashSet<string> CopiedLastTime(Repository repo)
    {
        var pc = Repository.PcOf(Repository.IdFor(default, options.PcName));
        try
        {
            return repo.ListIds().FirstOrDefault(id => Repository.PcOf(id) == pc) is { } newest
                ? [.. repo.Load(newest).Apps.Where(app => app.Copy is not null).Select(app => app.Name)] : [];
        }
        catch (Exception e) when (e is DamagedSnapshotException or IOException) { return []; }
    }

    private static long SizeOf(string folder) => new DirectoryInfo(folder)
        .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
        .Sum(file => file.Length);

    /// <summary>When Windows' app installer doesn't answer, what it said last time is still the best way to reinstall the apps.</summary>
    private (IReadOnlyList<InstalledApp> Apps, IReadOnlyList<SkippedItem> Notes) FindApps(Repository repo)
    {
        var apps = ListApps();
        if (apps.Count == 0 || apps.Any(app => app.WingetId is not null)) return (apps, []);
        var known = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        var pc = Repository.PcOf(Repository.IdFor(default, options.PcName));
        foreach (var id in repo.ListIds().OrderByDescending(id => Repository.PcOf(id) == pc))
        {
            try
            {
                foreach (var app in repo.Load(id).Apps.Where(app => app.WingetId is not null)) known.TryAdd(app.Name, app);
                if (known.Count > 0) break;
            }
            catch (Exception e) when (e is DamagedSnapshotException or IOException) { }
        }
        return ([.. apps.Select(app => known.TryGetValue(app.Name, out var old)
                ? app with { WingetId = old.WingetId, Source = old.Source, IsRuntime = old.IsRuntime } : app)],
            [new SkippedItem("List of apps", "Windows' app installer didn't answer, so some apps may need installing by hand")]);
    }

    /// <summary>Whether an automatic backup should be made now. The background app asks this every few minutes, so the drive is
    /// left asleep while the answer is already known.</summary>
    public bool IsBackupDue()
    {
        var now = options.Clock.GetUtcNow().UtcDateTime;
        if (Config() is not { EveryHours: > 0 } config) return false;
        var every = TimeSpan.FromHours(config.EveryHours);
        if (_lastKnown is { } known && known.Id == config.RepositoryId && !BackupSchedule.IsDue(known.Time, now, every)) return false;
        if (FindRepository(config) is not { } repo) return false;
        _lastKnown = LastBackup(repo) is { } last ? (repo.Id, last) : null;
        if (!BackupSchedule.IsDue(_lastKnown?.Time, now, every)) return false;
        try { repo.Lock().Dispose(); }
        catch (BackupInUseException) { return false; }
        return true;
    }

    private (Guid Id, DateTime Time)? _lastKnown;

    public IReadOnlyList<SnapshotInfo> Timeline() =>
        [.. Source().ListIds().Select(id => new SnapshotInfo(id, Repository.TimeOf(id)))];

    public SnapshotDetails Details(string snapshotId)
    {
        var (snapshot, catalog) = Load(snapshotId);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var apps = snapshot.Apps.Select(app =>
        {
            var settings = _matcher.Match(app, catalog);
            claimed.UnionWith(settings.Where(match => !match.IsRegistry).Select(match => match.Location));
            if (app.Copy is not null) claimed.Add(app.Copy.Folder);
            return new AppInBackup(app.Name, app.Version, app.WingetId is not null || app.Copy is not null, settings.Count > 0,
                settings.Any(match => match.IsGuess), app.IsRuntime, app.WingetId is null && app.Copy is null ? AppInstaller.HowToInstall(app) : null, app.Copy is not null && app.WingetId is null);
        }).ToList();
        var folders = snapshot.Files.Where(file => file.Kind == EntryKind.File && !claimed.Any(place => PathTokens.IsSameOrInside(file.Path, place)))
            .GroupBy(file => SnapshotFolders.ChoiceFor(file.Path), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key is not null)
            .Select(group => new FolderInBackup(group.Key!, SnapshotFolders.LabelFor(group.Key!), group.Sum(file => file.Size), group.Count()))
            .OrderBy(folder => folder.Label, StringComparer.CurrentCultureIgnoreCase);
        return new SnapshotDetails(snapshot.Id, snapshot.TakenUtc, snapshot.PcName, snapshot.UserName, apps, [.. folders],
            [.. WindowsPreferences.All.Select(group => group.Name)], snapshot.Skipped)
            { FileCount = snapshot.Files.Count(file => file.Kind == EntryKind.File) };
    }

    public IReadOnlyList<AppShare> AppSizes(string snapshotId)
    {
        var (snapshot, catalog) = Load(snapshotId);
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in snapshot.Apps)
        {
            var places = _matcher.Match(app, catalog).Where(match => !match.IsRegistry).Select(match => match.Location);
            foreach (var place in app.Copy is null ? places : places.Append(app.Copy.Folder))
            {
                var key = place.TrimEnd('\\');
                if (!owners.TryGetValue(key, out var names)) owners[key] = names = [];
                names.Add(app.Name);
            }
        }
        var sums = new Dictionary<string, (IReadOnlyList<string> Apps, long Bytes)>();
        var byPath = owners.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var file in snapshot.Files.Where(file => file.Kind == EntryKind.File && file.Size > 0))
        {
            // The file itself, then each folder it is in. Folders inside one another may belong to different apps.
            HashSet<string>? found = null;
            var isShared = false;
            for (var path = file.Path.AsSpan(); path.Length > 0; path = path.LastIndexOf('\\') is > 0 and var at ? path[..at] : default)
            {
                if (!byPath.TryGetValue(path, out var names)) continue;
                if (found is null) found = names;
                else
                {
                    if (!isShared) found = [.. found];
                    isShared = true;
                    found.UnionWith(names);
                }
            }
            if (found is null) continue;
            var apps = found.Order(StringComparer.Ordinal).ToList();
            var together = string.Join('\n', apps);
            sums[together] = (apps, sums.GetValueOrDefault(together).Bytes + file.Size);
        }
        return [.. sums.Values.Select(sum => new AppShare(sum.Apps, sum.Bytes))];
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
        var ownOnly = options.ProtectState && !options.IsElevated;
        if (!ownOnly) ProtectBeforeRestore();
        var report = new RestoreReport();
        var files = Load(snapshotId).Snapshot.Files.Where(file => portablePaths.Any(path => PathTokens.IsSameOrInside(file.Path, path)));
        var undo = new UndoStore(Path.Combine(ownOnly ? options.OwnUndoRoot : options.UndoRoot, "copy " + Repository.IdFor(options.Clock.GetUtcNow().UtcDateTime)));
        new FileRestorer(Source(), options.Tokens, undo).Restore(files, OverwriteRule.KeepNewer, toFolder, report, cancel);
        return report;
    }

    private void ProtectBeforeRestore()
    {
        if (!options.ProtectState) return;
        ProtectedFolder.Ensure(options.StateFolder);
        // Holds earlier versions of private files, which other accounts on this PC must not read.
        ProtectedFolder.MakePrivate(options.UndoRoot);
    }

    public RestorePreview Preview(RestoreSelection selection) => Restorer().Preview(selection);

    public RestoreReport Restore(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel)
    {
        ProtectBeforeRestore();
        var runner = Restorer();
        _lastUndo = null;
        try { return runner.Run(selection, progress, cancel); }
        finally { _lastUndo = runner.UndoName; }
    }

    public RestoreSelection? Unfinished() =>
        options.ProtectState && !ProtectedFolder.IsTrusted(options.StateFolder) ? null : RestoreRunner.FindUnfinished(options.StateFolder);

    public string? UnfinishedNeeds()
    {
        if (Unfinished() is null || RestoreRunner.UnfinishedSource(options.StateFolder) is not { } source) return null;
        var id = RestoreRunner.UnfinishedSourceId(options.StateFolder);
        return (_file?.Id ?? FindRepository(Config())?.Id) == id ? null : source;
    }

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

    public UndoPoint? LastRestore() => UndoPoints().FirstOrDefault(point => Path.GetFileName(point.Folder) == _lastUndo);

    public void Undo(UndoPoint point)
    {
        // A stopped restore must start afresh after this, not skip the steps that are being undone.
        if (RestoreRunner.UnfinishedUndoName(options.StateFolder) == Path.GetFileName(point.Folder)) RestoreRunner.ForgetUnfinished(options.StateFolder);
        // Files come back even if some of a copied app's settings can't be removed.
        IOException? leftovers = null;
        try { options.Machine.Undo(point.Folder); }
        catch (IOException e) { leftovers = e; }
        new UndoStore(point.Folder).UndoAll();
        if (leftovers is not null) throw leftovers;
        // Kept on disk in case it's needed, but no longer offered.
        var done = point.Folder + Undone;
        for (var number = 2; Directory.Exists(done); number++) done = $"{point.Folder}{Undone} {number}";
        Directory.Move(point.Folder, done);
    }

    private RestoreRunner Restorer() => new(Source(), options.Tokens, _matcher, new AppInstaller(_winget, options.Runner),
        options.Closer, options.StateFolder, options.UndoRoot, options.Clock) { Machine = options.Machine, IsOneApp = IsOneApp, Source = _file?.Path ?? Path.GetDirectoryName(_opened?.Folder) };

    private List<string> Roots(IEnumerable<string> extra, IReadOnlyList<InstalledApp> apps)
    {
        var roots = new List<string> { options.Tokens.UserProfile, options.Tokens.ProgramData };
        foreach (var folder in options.KnownFolders().Concat(extra).Concat(apps.Where(app => app.Copy is not null).Select(app => options.Tokens.ToLocal(app.Copy!.Folder))).Concat(_matcher.FoldersOutsideProfile(apps).Where(Directory.Exists)).OrderBy(folder => folder.Length))
        {
            var path = Path.TrimEndingDirectorySeparator(folder);
            if (path.Length == 0 || roots.Any(root => PathTokens.IsSameOrInside(path, root))) continue;
            roots.RemoveAll(root => PathTokens.IsSameOrInside(root, path));
            roots.Add(path);
        }
        return roots;
    }

    private IBackupSource Source() => _file is not null ? _file : Connected();

    private Repository Connected() => FindRepository(Config())
        ?? throw new InvalidOperationException("Connect your backup drive and try again.");

    private Repository? FindRepository(AppConfig? config)
    {
        // Another backup drive may have taken this one's letter since it was opened.
        if (_opened is not null && _opened.IsStillThere()) return _opened;
        var found = config is null ? null : DestinationFinder.Find(config.RepositoryId, [config.LastDestination, .. DestinationFinder.PlacesOn(options.DriveRoots(), config.LastDestination)]);
        if (found is null) return null;
        if (found.IsLocked) TryUnlock(found);
        Use(found);
        return found;
    }

    internal void Use(Repository repo)
    {
        _file?.Dispose();
        (_opened, _file, _loaded) = (repo, null, null);
    }

    private Loaded Load(string id)
    {
        if (_loaded is { } loaded && loaded.Snapshot.Id == id) return loaded;
        var repo = Source();
        var snapshot = repo.Load(id);
        IReadOnlyList<string> keys = [];
        try
        {
            if (snapshot.RegistryPieces.Count > 0) keys = RegistryDump.ShallowKeys([.. snapshot.RegistryPieces.SelectMany(piece => repo.Get(piece))]);
        }
        catch (Exception e) when (e is DamagedPieceException or InvalidDataException) { }
        return _loaded = new Loaded(snapshot, new SettingsCatalog(snapshot.Files.Select(file => file.Path), keys));
    }

    /// <summary>Puts the app on this PC, so the daily backup doesn't depend on the backup drive.</summary>
    private string InstallApp()
    {
        var folder = options.InstallFolder;
        // Windows starts this copy as administrator without asking, so nothing else may be able to change it.
        void Check(bool isFine)
        {
            if (options.ProtectState && !isFine) throw new InvalidOperationException("Other programs can change the folder that Rewind is installed in, so automatic backups weren't switched on.");
        }
        Directory.CreateDirectory(folder);
        Check(ProtectedFolder.IsTrusted(folder));
        if (AppFiles.Missing(options.ExePath) is { Count: > 0 } missing)
            throw new InvalidOperationException($"Some of Rewind's own files are missing beside it, such as {missing[0]}. Use the whole Rewind folder, not just Rewind.exe.");
        AppFiles.CopyTo(options.ExePath, folder, options.ProtectState ? ProtectedFolder.IsTrustedFile : null);
        Check(AppFiles.Beside.Append(AppFiles.Exe).Select(name => Path.Combine(folder, name)).Where(File.Exists).All(ProtectedFolder.IsTrustedFile));
        return Path.Combine(folder, AppFiles.Exe);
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
