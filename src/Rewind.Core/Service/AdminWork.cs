using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rewind.Core.Backup;
using Rewind.Core.Restore;
using Rewind.Core.Schedule;
using Rewind.Core.Storage;

namespace Rewind.Core.Service;

public enum AdminTask { SetUp, SaveToFile, BackUp, Restore, Undo, ForgetUnfinished }

/// <summary>One step for the helper that runs as administrator.</summary>
/// <param name="Place">The backups that were opened by hand, or null for the ones that are set up.</param>
public sealed record AdminRequest(AdminTask Task, string? Place = null, string? PlacePassword = null)
{
    /// <summary>A drive, or the .rewind file to save to.</summary>
    public string Destination { get; init; } = "";
    public string? Password { get; init; }
    public KeyInfo? NewLock { get; init; }
    public byte[]? NewMaster { get; init; }
    public IReadOnlyList<string> Folders { get; init; } = [];
    public int EveryHours { get; init; }
    public CopyChoices? Copies { get; init; }
    public bool DuringBackup { get; init; }
    public RestoreSelection? Selection { get; init; }
    public string? UndoFolder { get; init; }

    public AdminRequest With(NewKey? key) => key is null ? this : this with { NewLock = key.Info, NewMaster = key.Key.Master };
    internal NewKey? NewKey => NewLock is null || NewMaster is null ? null : new NewKey(NewLock, new BackupKey(NewMaster), "");

    // Not the passwords, wherever this may be written.
    public override string ToString() => Task.ToString();
}

/// <summary>What the helper says back: progress, and at last either a result or a problem.</summary>
public sealed record AdminReply
{
    public BackupProgress? Progress { get; init; }
    public string? Step { get; init; }
    public bool IsDone { get; init; }
    public SavedFile? Saved { get; init; }
    public RestoreReport? Report { get; init; }
    public UndoPoint? Point { get; init; }
    public string? Problem { get; init; }
    public string? Kind { get; init; }
}

/// <summary>The talk between the window and its helper. The helper does one thing and ends, so nothing with administrator rights stays behind.</summary>
public static class AdminWork
{
    private const string CancelWord = "cancel";
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The helper's side.</summary>
    /// <param name="refuse">A reason not to do anything, or null.</param>
    public static async Task ServeAsync(Stream talk, Func<IRewindService> open, string? refuse = null)
    {
        using var reader = new StreamReader(talk, Encoding.UTF8, leaveOpen: true);
        if (await reader.ReadLineAsync() is not { } line || JsonSerializer.Deserialize<AdminRequest>(line, Json) is not { } request) return;
        using var cancel = new CancellationTokenSource();
        // When the window goes away, this stops too.
        _ = Task.Run(async () =>
        {
            try { while (await reader.ReadLineAsync() is { } word && word != CancelWord) { } }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            try { cancel.Cancel(); }
            catch (ObjectDisposedException) { }
        });
        var gate = new Lock();
        void Say(AdminReply reply)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, Json);
            try
            {
                lock (gate)
                {
                    talk.Write([.. bytes, (byte)'\n']);
                    talk.Flush();
                }
            }
            catch (IOException) { }
        }

        AdminReply last;
        try
        {
            if (refuse is not null) throw new InvalidOperationException(refuse);
            last = await Task.Run(() => Do(open(), request, Say, cancel.Token));
        }
        catch (Exception e) { last = new AdminReply { Problem = e.Message, Kind = KindOf(e) }; }
        Say(last with { IsDone = true });
    }

    private static string KindOf(Exception e) => e switch
    {
        OperationCanceledException => nameof(OperationCanceledException),
        WrongPasswordException => nameof(WrongPasswordException),
        LockedBackupException => nameof(LockedBackupException),
        _ => "",
    };

    private static AdminReply Do(IRewindService service, AdminRequest request, Action<AdminReply> say, CancellationToken cancel)
    {
        if (request.Place is { } place) service.OpenBackups(place, request.PlacePassword);
        var shown = 0L;
        BackupPhase? phase = null;
        var progress = new Direct<BackupProgress>(value =>
        {
            if (value.Phase == phase && Environment.TickCount64 - shown < 100) return;
            (phase, shown) = (value.Phase, Environment.TickCount64);
            say(new AdminReply { Progress = value });
        });
        switch (request.Task)
        {
            case AdminTask.SetUp:
                service.SetUp(request.Destination, request.Folders, request.EveryHours, request.Copies, request.Password, request.NewKey, request.DuringBackup);
                return new AdminReply();
            case AdminTask.SaveToFile:
                return new AdminReply { Saved = service.SaveToFile(request.Destination, request.Password, request.NewKey, progress, cancel) };
            case AdminTask.BackUp:
                service.BackUpNow(progress, cancel);
                service.WakeBackground();
                return new AdminReply();
            case AdminTask.Restore:
                RestoreReport? report = null;
                try { report = service.Restore(request.Selection!, new Direct<string>(step => say(new AdminReply { Step = step })), cancel); }
                catch (Exception e)
                {
                    // What was done until then can still be undone.
                    return new AdminReply { Problem = e.Message, Kind = KindOf(e), Point = service.LastRestore() };
                }
                return new AdminReply { Report = report, Point = service.LastRestore() };
            case AdminTask.Undo:
                // Only one of Rewind's own, never just any folder.
                service.Undo(service.UndoPoints().FirstOrDefault(point => string.Equals(point.Folder, request.UndoFolder, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("There is nothing left to undo."));
                return new AdminReply();
            case AdminTask.ForgetUnfinished:
                service.ForgetUnfinished();
                return new AdminReply();
            default: throw new InvalidOperationException("This helper belongs to another version of Rewind.");
        }
    }

    /// <summary>The window's side.</summary>
    public static async Task<AdminReply> AskAsync(Stream talk, AdminRequest request, Action<AdminReply>? heard, CancellationToken cancel)
    {
        async Task Say(string line)
        {
            await talk.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), CancellationToken.None);
            await talk.FlushAsync(CancellationToken.None);
        }
        await Say(JsonSerializer.Serialize(request, Json));
        using var stop = cancel.Register(() => _ = Task.Run(async () =>
        {
            try { await Say(CancelWord); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }));
        using var reader = new StreamReader(talk, Encoding.UTF8, leaveOpen: true);
        string? line;
        while ((line = await ReadAsync()) is not null)
        {
            var reply = JsonSerializer.Deserialize<AdminReply>(line, Json)!;
            if (reply.IsDone) return reply;
            heard?.Invoke(reply);
        }
        throw new InvalidOperationException("Rewind's helper stopped before it was done. Try again.");

        async Task<string?> ReadAsync()
        {
            try { return await reader.ReadLineAsync(CancellationToken.None); }
            catch (IOException) { return null; }
        }
    }

    public static void ThrowIfProblem(AdminReply reply, CancellationToken cancel)
    {
        if (reply.Problem is null) return;
        throw reply.Kind switch
        {
            nameof(OperationCanceledException) => new OperationCanceledException(cancel),
            nameof(WrongPasswordException) => new WrongPasswordException(),
            nameof(LockedBackupException) => new LockedBackupException(),
            _ => new InvalidOperationException(reply.Problem),
        };
    }

    private sealed class Direct<T>(Action<T> run) : IProgress<T> { public void Report(T value) => run(value); }
}
