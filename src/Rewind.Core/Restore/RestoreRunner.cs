using System.Text.Json;
using Rewind.Core.Apps;
using Rewind.Core.Paths;
using Rewind.Core.Service;
using Rewind.Core.Settings;
using Rewind.Core.Storage;

namespace Rewind.Core.Restore;

/// <summary>Runs a whole restore: apps, then their settings, then files, then Windows preferences.
/// Progress is saved after each step, so a restore stopped by a restart can continue.</summary>
public sealed class RestoreRunner(IBackupSource repo, PathTokens tokens, AppSettingsMatcher matcher, AppInstaller installer,
    IAppCloser closer, string stateFolder, string undoRoot, TimeProvider clock)
{
    private const string StateName = "restore.json";
    private static readonly TimeSpan SameTime = TimeSpan.FromSeconds(2);

    private sealed record State(RestoreSelection Selection, string UndoName, HashSet<string> Done, RestoreReport Report, HashSet<string>? AlreadyThere = null, string? Source = null, Guid? SourceId = null);

    private sealed record AppSettings(InstalledApp App, IReadOnlyList<FileEntry> Files, IReadOnlyList<string> Keys);
    private sealed record Group(string Name, IReadOnlyList<FileEntry> Files, IReadOnlyList<string> Keys);
    private sealed record Plan(Snapshot Snapshot, byte[]? Registry, bool RegistryDamaged, IReadOnlyList<InstalledApp> Apps,
        IReadOnlyList<(InstalledApp App, IReadOnlyList<FileEntry> Files)> Copies, IReadOnlyList<AppSettings> Settings, IReadOnlyList<Group> Folders, IReadOnlyList<Group> Preferences);

    /// <summary>The undo folder of a restore that was stopped, or null.</summary>
    public static string? UnfinishedUndoName(string stateFolder) => LoadState(stateFolder)?.UndoName;

    /// <summary>The undo folder this run uses, once it has started.</summary>
    public string? UndoName { get; private set; }

    /// <summary>The drive or .rewind file, remembered so a stopped restore can go on after a restart.</summary>
    public string? Source { get; init; }

    public static string? UnfinishedSource(string stateFolder) => LoadState(stateFolder)?.Source;

    public static Guid? UnfinishedSourceId(string stateFolder) => LoadState(stateFolder)?.SourceId;

    internal Func<string, bool> IsOneApp { get; init; } = _ => true;
    internal MachineSettings Machine { get; init; } = MachineSettings.ThisPc;

    /// <summary>Free bytes on the drive holding a path.</summary>
    internal Func<string, long> FreeSpace { get; set; } = root => DriveSpace.Of(root).Free;

    public static RestoreSelection? FindUnfinished(string stateFolder) => LoadState(stateFolder)?.Selection;

    public static void ForgetUnfinished(string stateFolder) => File.Delete(Path.Combine(stateFolder, StateName));

    public RestorePreview Preview(RestoreSelection selection)
    {
        var plan = MakePlan(selection);
        var counts = Count(plan, selection.PersonalFiles);
        var tight = counts.Needed.Select(drive => (Needed: drive.Value, Free: FreeSpace(drive.Key)))
            .OrderByDescending(drive => drive.Needed - drive.Free).FirstOrDefault((Needed: 0L, Free: FreeSpace(Path.GetPathRoot(tokens.UserProfile)!)));
        return new RestorePreview(
            [.. plan.Apps.Where(app => app.WingetId is not null).Select(app => app.Name), .. plan.Copies.Select(copy => copy.App.Name + " (copied back)")],
            counts.Replace, counts.Add, counts.Kept,
            [.. plan.Apps.Where(app => app.WingetId is null).Select(app => new ReportLine(app.Name, AppInstaller.HowToInstall(app)))],
            [.. plan.Settings.Where(settings => matcher.ProcessesOf(settings.App).Count > 0).Select(settings => settings.App.Name)],
            tight.Needed, tight.Free);
    }

    public RestoreReport Run(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel)
    {
        using var _ = repo.Lock();
        var plan = MakePlan(selection);
        CheckBeforeStarting(plan, selection);

        var state = LoadState(stateFolder) is { } saved && Same(saved.Selection, selection)
            ? saved
            : new State(selection, Repository.IdFor(clock.GetUtcNow().UtcDateTime), [], new RestoreReport(),
                // Looked at once, before anything is installed or copied, so Rewind's own work isn't mistaken for an app that was here.
                [.. plan.Copies.Where(copy => IsInUse(copy.App.Copy!.Folder)).Select(copy => copy.App.Name)], Source, repo.Id);
        UndoName = state.UndoName;
        var undo = new UndoStore(Path.Combine(undoRoot, state.UndoName));
        var files = new FileRestorer(repo, tokens, undo);
        var report = state.Report;
        Save(state);

        void Step(string id, string description, Action action)
        {
            if (state.Done.Contains(id)) return;
            cancel.ThrowIfCancellationRequested();
            progress.Report(description);
            action();
            state.Done.Add(id);
            Save(state);
        }

        void RestoreKeys(IReadOnlyList<string> keys)
        {
            if (keys.Count > 0 && plan.Registry is { } dump)
                RegistryDump.Restore(dump, keys, tokens, plan.Snapshot.UserProfile, undo, report);
        }

        // Not saved: after a restart, any open app was opened by the user.
        var installed = new Dictionary<string, (DateTime, DateTime)>();
        foreach (var app in plan.Apps)
        {
            Step("app:" + app.Name, $"Installing {app.Name}", () =>
            {
                var from = DateTime.UtcNow;
                var result = installer.Install(app, cancel);
                if (result.Outcome is InstallOutcome.Installed or InstallOutcome.InstalledNewerVersion) installed[app.Name] = (from, DateTime.UtcNow);
                Record(app, result, report);
            });
        }
        foreach (var (app, entries) in plan.Copies)
        {
            var folder = app.Copy!.Folder;
            if (!IsOneApp(folder) || entries.All(entry => entry.Kind != EntryKind.File))
            {
                Step("app:" + app.Name, $"Checking {app.Name}", () => report.Failed.Add(new ReportLine(app.Name, "This backup can't put it back. Install it again instead.")));
                continue;
            }
            if (state.AlreadyThere?.Contains(app.Name) == true)
            {
                Step("app:" + app.Name, $"Checking {app.Name}", () => report.Restored.Add(new ReportLine(app.Name, "Already on this PC, so it was left as it is.")));
                continue;
            }
            Step("app:" + app.Name, $"Copying {app.Name} back", () =>
            {
                var failedBefore = report.Failed.Count;
                files.Restore(entries, OverwriteRule.KeepNewer, null, report, cancel);
                var settings = Machine.Restore(app.Copy, app.Name, Path.Combine(undoRoot, state.UndoName));
                if (report.Failed.Count > failedBefore || !settings)
                    report.Failed.Add(new ReportLine(app.Name, "Parts of it couldn't be copied back, so it may not start. Installing it again may be needed."));
                else report.Restored.Add(new ReportLine(app.Name, "Copied back. Its licence may need renewing."));
            });
        }
        if (plan.RegistryDamaged && plan.Settings.Count > 0)
            Step("damaged", "Checking saved settings", () => report.Failed.Add(new ReportLine("App settings kept in the registry", "Damaged in the backup")));

        foreach (var (app, entries, keys) in plan.Settings)
        {
            Step("settings:" + app.Name, $"Restoring {app.Name}'s settings", () =>
            {
                if (closer.Close(matcher.ProcessesOf(app), installed.TryGetValue(app.Name, out var time) ? time : null).Count > 0)
                {
                    report.Failed.Add(new ReportLine(app.Name, "It was open, so its settings were left alone. Close it and restore them again."));
                    return;
                }
                files.Restore(entries, OverwriteRule.AlwaysReplace, null, report, cancel);
                RestoreKeys(keys);
                if (matcher.NeedsSignIn(app)) report.SignInAgain.Add(new ReportLine(app.Name, "Saved logins stay with the old Windows."));
            });
        }

        foreach (var (name, entries, _) in plan.Folders)
        {
            Step("files:" + name, $"Restoring {SnapshotFolders.LabelFor(name)}", () =>
            {
                if (MissingDrive(name) is { } drive) report.Failed.Add(new ReportLine(name, $"This PC has no {drive} drive."));
                else files.Restore(entries, selection.PersonalFiles, null, report, cancel);
            });
        }

        foreach (var (name, entries, keys) in plan.Preferences)
        {
            Step("windows:" + name, $"Restoring {name}", () =>
            {
                var failedBefore = report.Failed.Count;
                files.Restore(entries, OverwriteRule.AlwaysReplace, null, report, cancel);
                if (plan.RegistryDamaged && keys.Count > 0)
                {
                    report.Failed.Add(new ReportLine(name, "Damaged in the backup"));
                    return;
                }
                RestoreKeys(keys);
                if (keys.Count > 0 && plan.Registry is null)
                {
                    report.Kept.Add(new ReportLine(name, "The backup has no settings for this"));
                    return;
                }
                if (report.Failed.Count > failedBefore) return;
                report.Restored.Add(new ReportLine(name, "Sign out of Windows and back in to see it."));
            });
        }

        ForgetUnfinished(stateFolder);
        return report;
    }

    private Plan MakePlan(RestoreSelection selection)
    {
        var snapshot = repo.Load(selection.SnapshotId);
        // Links hold full paths, so they need the new user name too.
        snapshot = snapshot with
        {
            Files = [.. snapshot.Files.Select(file => file.LinkTarget is { } target
                ? file with { LinkTarget = tokens.RewriteText(target, snapshot.UserProfile) } : file)],
        };
        var registry = ReadRegistry(snapshot);
        var catalog = new SettingsCatalog(snapshot.Files.Select(file => file.Path), registry is null ? [] : RegistryDump.ShallowKeys(registry));

        IEnumerable<InstalledApp> Named(IReadOnlyList<string> names) => snapshot.Apps.Where(app => names.Contains(app.Name));
        // Support components come first, because other apps may need them.
        var apps = Named(selection.Apps).Where(app => app.WingetId is not null || app.Copy is null).OrderByDescending(app => app.IsRuntime).ToList();
        var copies = Named(selection.Apps).Where(app => app.WingetId is null && app.Copy is not null)
            .Select(app =>
            {
                var portable = app.Copy!.Folder;
                // Strictly inside: an entry that is the folder's own name could only be a trick to replace a single file.
                IReadOnlyList<FileEntry> files = [.. FilesIn(snapshot, [portable, .. ShortcutsOf(app, snapshot)]).Where(file => file.Kind == EntryKind.Directory || !file.Path.Equals(portable, StringComparison.OrdinalIgnoreCase))];
                var copy = MachineSettings.Move(app.Copy, text => tokens.RewriteText(text, snapshot.UserProfile)) with { Folder = LocalFolder(portable) };
                return (app with { Copy = copy }, files);
            }).ToList();

        var settings = Named(selection.SettingsFor).Select(app =>
        {
            var matches = matcher.Match(app, catalog);
            var folders = matches.Where(match => !match.IsRegistry).Select(match => match.Location).ToList();
            return new AppSettings(app, FilesIn(snapshot, folders), [.. matches.Where(match => match.IsRegistry).Select(match => match.Location)]);
        }).ToList();

        var claimed = selection.Folders.Contains(SnapshotFolders.OtherAppSettings)
            ? snapshot.Apps.SelectMany(app => matcher.Match(app, catalog)).Where(match => !match.IsRegistry).Select(match => match.Location).Distinct().ToList()
            : [];
        var byChoice = snapshot.Files.ToLookup(file => SnapshotFolders.ChoiceFor(file.Path), StringComparer.OrdinalIgnoreCase);
        var chosen = selection.Folders.Select(folder => new Group(folder,
            folder != SnapshotFolders.OtherAppSettings ? [.. byChoice[folder]]
                : [.. byChoice[folder].Where(file => !claimed.Any(place => PathTokens.IsSameOrInside(file.Path, place)))], [])).ToList();

        var preferences = selection.Preferences.Count == 0 ? [] : WindowsPreferences.All
            .Where(group => selection.Preferences.Contains(group.Name))
            .Select(group => new Group(group.Name, FilesIn(snapshot, group.PortableFolders), group.RegistryKeys)).ToList();
        return new Plan(snapshot, registry, registry is null && snapshot.RegistryPieces.Count > 0, apps, copies, settings, chosen, preferences);
    }

    // An unusable path becomes an empty one, which is then refused.
    private string LocalFolder(string portable)
    {
        try { return tokens.ToLocal(portable); }
        catch (InvalidDataException) { return ""; }
    }

    /// <summary>Start menu entries carry the app's name in their folder.</summary>
    private static IEnumerable<string> ShortcutsOf(InstalledApp app, Snapshot snapshot)
    {
        var menu = Scan.ExclusionRules.StartMenu + "\\";
        return snapshot.Files.Where(file => file.Path.StartsWith(menu, StringComparison.OrdinalIgnoreCase))
            .Select(file => menu + file.Path[menu.Length..].Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(entry => Path.GetFileNameWithoutExtension(entry).Equals(app.Name, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(entry).Equals(app.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsInUse(string folder) => File.Exists(folder) || (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any());

    private static List<FileEntry> FilesIn(Snapshot snapshot, IReadOnlyList<string> places) =>
        places.Count == 0 ? [] : [.. snapshot.Files.Where(file => places.Any(place => PathTokens.IsSameOrInside(file.Path, place)))];

    /// <summary>Null when the saved registry settings are missing or damaged. Files can still be restored.</summary>
    private byte[]? ReadRegistry(Snapshot snapshot)
    {
        if (snapshot.RegistryPieces.Count == 0) return null;
        try
        {
            var dump = snapshot.RegistryPieces.SelectMany(piece => repo.Get(piece)).ToArray();
            RegistryDump.ShallowKeys(dump);
            return dump;
        }
        catch (Exception e) when (e is DamagedPieceException or InvalidDataException) { return null; }
    }

    private void CheckBeforeStarting(Plan plan, RestoreSelection selection)
    {
        var automatic = plan.Apps.Any(app => app.WingetId is not null);
        if (automatic && !selection.LicenceTermsAccepted)
            throw new InvalidOperationException("Accept the licence terms of the apps first.");
        if (automatic && !installer.IsAvailable)
            throw new InvalidOperationException("Update App Installer from the Microsoft Store, then try again.");

        foreach (var (drive, needed) in Count(plan, selection.PersonalFiles).Needed)
        {
            var missing = needed - FreeSpace(drive);
            if (missing > 0) throw new InvalidOperationException($"This PC needs {InWords(missing)} more free space.");
        }
    }

    private (int Replace, int Add, int Kept, Dictionary<string, long> Needed) Count(Plan plan, OverwriteRule personal)
    {
        int replace = 0, add = 0, kept = 0;
        var needed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Look(IEnumerable<FileEntry> entries, OverwriteRule rule)
        {
            foreach (var entry in entries.Where(entry => entry.Kind == EntryKind.File))
            {
                string path;
                try { path = tokens.ToLocal(entry.Path); }
                catch (InvalidDataException) { continue; }
                if (MissingDrive(path) is not null) continue;

                var existing = new FileInfo(path);
                var saved = 0L;
                if (existing.Exists)
                {
                    var newerBy = existing.LastWriteTimeUtc - entry.ModifiedUtc;
                    if (existing.Length == entry.Size && newerBy.Duration() <= SameTime) continue;
                    if (rule == OverwriteRule.KeepNewer && newerBy > SameTime) { kept++; continue; }
                    replace++;
                    saved = existing.Length;
                }
                else add++;
                AddTo(Path.GetPathRoot(path)!, entry.Size);
                // The replaced version is kept for undo, on the drive Windows is on.
                AddTo(Path.GetPathRoot(Path.GetFullPath(undoRoot))!, saved);
            }
        }
        void AddTo(string drive, long bytes)
        {
            if (bytes > 0) needed[drive] = needed.GetValueOrDefault(drive) + bytes;
        }

        foreach (var copy in plan.Copies) Look(copy.Files, OverwriteRule.KeepNewer);
        foreach (var settings in plan.Settings) Look(settings.Files, OverwriteRule.AlwaysReplace);
        foreach (var folder in plan.Folders) Look(folder.Files, personal);
        foreach (var group in plan.Preferences) Look(group.Files, OverwriteRule.AlwaysReplace);
        return (replace, add, kept, needed);
    }

    private static void Record(InstalledApp app, InstallResult result, RestoreReport report)
    {
        var (list, words) = result.Outcome switch
        {
            InstallOutcome.Installed => (report.Restored, "Installed."),
            InstallOutcome.InstalledNewerVersion => (report.Restored, "Installed a newer version."),
            InstallOutcome.AlreadyPresent => (report.Restored, "Already installed."),
            InstallOutcome.ByHand => (report.InstallByHand, ""),
            _ => (report.Failed, "It couldn't be installed."),
        };
        list.Add(new ReportLine(app.Name, string.Join(' ', new[] { result.Outcome == InstallOutcome.Failed ? "" : words, result.Note ?? "" }.Where(text => text != ""))));
    }

    /// <summary>"D:" when a path is on a drive this PC doesn't have.</summary>
    private static string? MissingDrive(string path) =>
        path.Length >= 2 && path[1] == ':' && !Directory.Exists(path[..2] + "\\") ? path[..2] : null;

    private static string InWords(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} GB" : $"{Math.Max(1, bytes >> 20)} MB";

    private static bool Same(RestoreSelection a, RestoreSelection b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    private static State? LoadState(string folder)
    {
        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(Path.Combine(folder, StateName)));
            // The name becomes part of a path, so only accept the form Rewind writes.
            if (state is not null) Repository.TimeOf(state.UndoName);
            return state;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException) { return null; }
    }

    private void Save(State state)
    {
        Directory.CreateDirectory(stateFolder);
        var path = Path.Combine(stateFolder, StateName);
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(state));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
