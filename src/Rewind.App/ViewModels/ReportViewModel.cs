using Rewind.App.Mvvm;
using Rewind.App.Text;
using Rewind.Core.Restore;
using Rewind.Core.Service;

namespace Rewind.App.ViewModels;

public sealed record ReportSection(string Title, IReadOnlyList<ReportLine> Lines, bool IsOpen);

public sealed class ReportViewModel : PageViewModel
{
    private UndoPoint? _point;
    private bool _undone, _isUndoing;
    private Task _running = Task.CompletedTask;

    public ReportViewModel(MainViewModel main, RestoreReport report, bool stopped) : base(main)
    {
        Title = stopped ? "Restore stopped" : report.Failed.Count > 0 ? "Restore finished, with some problems" : "Restore finished";
        Intro = stopped ? "Some things may already have been restored. You can undo them, or go back and restore again."
            : "Here is what happened.";
        Sections =
        [
            .. new[]
            {
                Section("Failed", report.Failed, true),
                Section("Install by hand", report.InstallByHand, true),
                Section("Sign in again", report.SignInAgain, true),
                Section("Kept", report.Kept, false),
                Section("Restored", report.Restored, false),
            }.OfType<ReportSection>(),
        ];
        UndoCommand = new AsyncCommand(() => _running = UndoAsync(), () => _point is not null && !_undone);
        DoneCommand = new AsyncCommand(main.ShowHomeAsync, () => !IsUndoing);
    }

    /// <summary>For the small shield on the button.</summary>
    public bool Asks => Host.Service.AsksFirst;

    public string Title { get; }
    public string Intro { get; }
    public IReadOnlyList<ReportSection> Sections { get; }
    public AsyncCommand UndoCommand { get; }
    public AsyncCommand DoneCommand { get; }
    public bool IsUndoing { get => _isUndoing; private set => Set(ref _isUndoing, value); }

    public override string? CloseQuestion => IsUndoing ? "The restore is still being undone. Close Rewind as soon as it has finished?" : null;

    // Undoing can't be interrupted safely, so closing waits for it.
    public override Task StopAsync() => _running;

    public override Task LoadAsync() => Try(async () =>
    {
        _point = await Task.Run(Host.Service.LastRestore);
        UndoCommand.Refresh();
    });

    private ReportSection? Section(string name, List<ReportLine> lines, bool open) => lines.Count == 0 ? null
        : new ReportSection($"{name}: {lines.Count.ToString("N0", Host.Culture)}", lines, open);

    private async Task UndoAsync()
    {
        var taken = Words.DateLabel(Host.Local(_point!.TakenUtc), Host.LocalNow, Host.Culture);
        if (!Host.Dialogs.Confirm("Undo this restore?",
                $"This puts back the files and settings that were there before the restore of {taken}. Apps that were installed stay installed.",
                "Undo restore"))
            return;

        Message = null;
        IsUndoing = true;
        DoneCommand.Refresh();
        var point = _point;
        _undone = await Try(() => Task.Run(() => Host.Service.Undo(point)));
        IsUndoing = false;
        DoneCommand.Refresh();
        if (_undone) Message = "Done. Your files and settings are back to how they were before the restore.";
    }
}
