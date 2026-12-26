using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Schedule;
using Rewind.Core.Service;
using Rewind.Core.Storage;

namespace Rewind.App.Shell;

/// <summary>What the window uses when it has no administrator rights, which is the usual case. It reads by itself. For anything that changes the PC
/// it starts a helper, and Windows asks the person first. A backup is made by Rewind near the clock, which has the rights already.</summary>
/// <param name="start">Starts the helper with the name of the pipe. Throws <see cref="Win32Exception"/> when the person says No.</param>
internal sealed class WindowService(RewindService inner, Func<string, Process> start) : IRewindService
{
    public const string Refused = "You said No to Windows, so nothing was changed.";
    private const int SaidNo = 1223;
    private string? _place, _placePassword;
    private UndoPoint? _lastRestore;

    /// <summary>Runs this program again as administrator, for one step.</summary>
    public static Process StartHelper(string pipe)
    {
        // The installed copy is the better one: no other program can have changed it.
        var installed = Path.Combine(new RewindOptions().InstallFolder, AppFiles.Exe);
        var exe = AppFiles.IsSame(Environment.ProcessPath!, installed) ? installed : Environment.ProcessPath!;
        return Process.Start(new ProcessStartInfo(exe, $"{HelperArgument} {pipe}") { UseShellExecute = true, Verb = "runas" })
            ?? throw new InvalidOperationException("Windows didn't start Rewind's helper.");
    }

    public const string HelperArgument = "--admin-step";

    /// <summary>The helper itself. It ends when its one step is done.</summary>
    public static async Task HelpAsync(string pipe)
    {
        using var talk = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await talk.ConnectAsync(10_000);
        await AdminWork.ServeAsync(talk, () => new RewindService(new RewindOptions()),
            SignedInUser.IsSomeoneElse() ? "Sign in as the person whose files you want to back up." : null);
    }

    private AdminReply Ask(AdminRequest request, Action<AdminReply>? heard = null, CancellationToken cancel = default)
    {
        if (_place is not null && request.Task is not AdminTask.SetUp) request = request with { Place = _place, PlacePassword = _placePassword };
        var name = "Rewind." + Guid.NewGuid().ToString("N");
        using var talk = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        Process helper;
        try { helper = start(name); }
        catch (Win32Exception e) when (e.NativeErrorCode == SaidNo) { throw new InvalidOperationException(Refused); }
        using (helper)
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            patience.CancelAfter(TimeSpan.FromSeconds(30));
            try { talk.WaitForConnectionAsync(patience.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new InvalidOperationException("Rewind's helper didn't answer. Try again."); }
            // It is about to be told passwords and what to change, so it has to be the one just started.
            if (!GetNamedPipeClientProcessId(talk.SafePipeHandle, out var who) || who != helper.Id) throw new InvalidOperationException("Another program answered instead of Rewind's helper, so nothing was done.");
            return AdminWork.AskAsync(talk, request, heard, cancel).GetAwaiter().GetResult();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out int process);

    private AdminReply AskOrThrow(AdminRequest request, Action<AdminReply>? heard = null, CancellationToken cancel = default)
    {
        var reply = Ask(request, heard, cancel);
        AdminWork.ThrowIfProblem(reply, cancel);
        return reply;
    }

    // ---- With the helper

    public bool AsksFirst => true;

    public void SetUp(string destination, IReadOnlyList<string> extraFolders, int everyHours, CopyChoices? copies = null, string? password = null, NewKey? newKey = null, bool duringBackup = false)
    {
        AskOrThrow(new AdminRequest(AdminTask.SetUp)
        {
            Destination = destination, Folders = extraFolders, EveryHours = everyHours, Copies = copies, Password = password, DuringBackup = duringBackup,
        }.With(newKey));
        (_place, _placePassword) = (null, null);
        inner.LookAgain(destination, password, newKey);
    }

    public SavedFile SaveToFile(string path, string? password, NewKey? newKey, IProgress<BackupProgress> progress, CancellationToken cancel) =>
        AskOrThrow(new AdminRequest(AdminTask.SaveToFile) { Destination = path, Password = password }.With(newKey), Pass(progress), cancel).Saved!;

    public void BackUpNow(IProgress<BackupProgress> progress, CancellationToken cancel) => AskOrThrow(new AdminRequest(AdminTask.BackUp), Pass(progress), cancel);

    public RestoreReport Restore(RestoreSelection selection, IProgress<string> progress, CancellationToken cancel)
    {
        _lastRestore = null;
        var reply = Ask(new AdminRequest(AdminTask.Restore) { Selection = selection }, heard => { if (heard.Step is { } step) progress.Report(step); }, cancel);
        _lastRestore = reply.Point;
        AdminWork.ThrowIfProblem(reply, cancel);
        return reply.Report!;
    }

    public UndoPoint? LastRestore() => _lastRestore;

    public void Undo(UndoPoint point)
    {
        AskOrThrow(new AdminRequest(AdminTask.Undo) { UndoFolder = point.Folder });
        _lastRestore = null;
    }

    public void ForgetUnfinished() => AskOrThrow(new AdminRequest(AdminTask.ForgetUnfinished));

    private static Action<AdminReply> Pass(IProgress<BackupProgress> progress) => heard => { if (heard.Progress is { } value) progress.Report(value); };

    // ---- By itself

    public void OpenBackups(string destination, string? password = null)
    {
        inner.OpenBackups(destination, password);
        (_place, _placePassword) = (destination, password);
    }

    public BackgroundState Background() => inner.Background();
    public bool AskForBackup() => _place is null && inner.AskForBackup();
    public bool IsAutomaticOlder() => inner.IsAutomaticOlder();
    public ServiceStatus Status() => inner.Status();
    public IReadOnlyList<DestinationChoice> FindDestinations() => inner.FindDestinations();
    public string? WhyNotUsable(string destination) => inner.WhyNotUsable(destination);
    public NewKey MakeKey(string password) => inner.MakeKey(password);
    public PlaceInfo Inspect(string place) => inner.Inspect(place);
    public IReadOnlyList<CopyableApp> FindCopyableApps() => inner.FindCopyableApps();
    public void CheckPassword(string file, string password) => inner.CheckPassword(file, password);
    public string? LastSavedFile() => inner.LastSavedFile();
    public BackupProgress? BackupElsewhere() => inner.BackupElsewhere();
    public void StopBackupElsewhere() => inner.StopBackupElsewhere();
    public HistoryInfo? History() => inner.History();
    public HistoryInfo? MeasureBackups(CancellationToken cancel = default) => inner.MeasureBackups(cancel);
    public IReadOnlyList<SnapshotInfo> Timeline() => inner.Timeline();
    public SnapshotDetails Details(string snapshotId) => inner.Details(snapshotId);
    public IReadOnlyList<AppShare>? AppSizes(string snapshotId) => inner.AppSizes(snapshotId);
    public IReadOnlyList<BrowseItem> Browse(string snapshotId, string portableFolder) => inner.Browse(snapshotId, portableFolder);
    public RestoreReport CopyOut(string snapshotId, IReadOnlyList<string> portablePaths, string toFolder, CancellationToken cancel) => inner.CopyOut(snapshotId, portablePaths, toFolder, cancel);
    public RestorePreview Preview(RestoreSelection selection) => inner.Preview(selection);
    public RestoreSelection? Unfinished() => inner.Unfinished();
    public string? UnfinishedNeeds() => inner.UnfinishedNeeds();
    // They are private to administrators. The one that matters came back with the restore.
    public IReadOnlyList<UndoPoint> UndoPoints() => _lastRestore is null ? [] : [_lastRestore];
}
