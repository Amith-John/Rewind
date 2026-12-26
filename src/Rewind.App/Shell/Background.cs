using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Rewind.App.Text;
using Rewind.App.ViewModels;
using Rewind.Core.Backup;
using Rewind.Core.Service;
using Rewind.Core.Storage;
using Forms = System.Windows.Forms;

namespace Rewind.App.Shell;

/// <summary>Rewind without its window: an icon near the clock that makes the automatic backups. Windows starts it at sign-in.</summary>
internal sealed class Background : IDisposable
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(10), Later = TimeSpan.FromHours(1), Answer = TimeSpan.FromSeconds(60);

    private readonly RewindOptions _options;
    private readonly RewindService _service;
    private readonly Forms.NotifyIcon _icon;
    private readonly TrayMenu _menu;
    private readonly CancellationTokenSource _close = new();
    private CancellationTokenSource? _backup;
    private TaskCompletionSource _wake = new();
    private bool _askedFor;

    public static async Task RunAsync()
    {
        var options = new RewindOptions();
        if (QuitMark.IsSet(options)) return;
        var window = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        Background? background = null;
        using var claim = options.Background.Claim(() => window.BeginInvoke(() => background?.Close()), () => window.BeginInvoke(() => background?.AskFromWindow()));
        if (claim is null) return;
        using (background = new Background(options)) await background.LoopAsync();
    }

    private Background(RewindOptions options)
    {
        _options = options;
        _service = new RewindService(options);
        using var picture = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/rewind.ico")).Stream;
        _menu = new TrayMenu(OpenWindow, Ask, () => _backup?.Cancel(), () =>
        {
            QuitMark.Set(_options);
            _backup?.Cancel();
            Close();
        });
        _icon = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(picture, Forms.SystemInformation.SmallIconSize), Text = "Rewind", Visible = true };
        _icon.MouseClick += (_, click) =>
        {
            if (click.Button == Forms.MouseButtons.Left) OpenWindow();
            if (click.Button == Forms.MouseButtons.Right) _menu.Open(new Point(Forms.Cursor.Position.X, Forms.Cursor.Position.Y));
        };
    }

    private void Close()
    {
        _close.Cancel();
        _wake.TrySetResult();
    }

    /// <summary>The window asks for a backup. While one runs there is nothing to add.</summary>
    private void AskFromWindow()
    {
        if (_backup is null) Ask();
    }

    private void Ask()
    {
        _askedFor = true;
        _wake.TrySetResult();
    }

    private async Task LoopAsync()
    {
        // Signing in is busy enough without a backup starting at once.
        var pause = TimeSpan.FromMinutes(2);
        while (true)
        {
            await Task.WhenAny(_wake.Task, Task.Delay(pause));
            _wake = new TaskCompletionSource();
            if (_close.IsCancellationRequested) return;
            try { pause = await CheckAsync(); }
            catch (Exception e)
            {
                Log("Check failed: " + e.Message);
                pause = CheckEvery;
            }
        }
    }

    /// <returns>How long to wait before looking again.</returns>
    private async Task<TimeSpan> CheckAsync()
    {
        var askedFor = _askedFor;
        _askedFor = false;
        if (!askedFor)
        {
            if (!await Task.Run(_service.IsBackupDue)) return CheckEvery;
            // Never over a game, a film or a presentation.
            if (Screen.IsTaken()) return TimeSpan.FromMinutes(5);
            var where = (await Task.Run(_service.Status)).Destination ?? "your drive";
            if (!await PromptWindow.AskAsync(where, Answer, _close.Token)) return Later;
        }
        return await BackUpAsync(askedFor) ? CheckEvery : Later;
    }

    private async Task<bool> BackUpAsync(bool askedFor)
    {
        using var backup = _backup = new CancellationTokenSource();
        _menu.Busy = true;
        try
        {
            _pace = new BackupPace(CultureInfo.CurrentCulture);
            var progress = new Reporter<BackupProgress>(Show);
            await Task.Run(() => _service.BackUpNow(progress, backup.Token));
            Log("Backup finished.");
            return true;
        }
        catch (OperationCanceledException)
        {
            Log("Backup stopped.");
            return false;
        }
        catch (Exception e)
        {
            Log("Backup failed: " + e.Message);
            // The window is already making one, so there is nothing to worry anybody about.
            if (e is BackupInUseException && !askedFor) return true;
            if (await PromptWindow.TellAsync(e.Message)) OpenWindow();
            return false;
        }
        finally
        {
            _backup = null;
            _menu.Busy = false;
            _icon.Text = "Rewind";
        }
    }

    private BackupPace _pace = new(CultureInfo.CurrentCulture);
    private DateTime _shown;

    private void Show(BackupProgress progress)
    {
        var now = DateTime.UtcNow;
        if (_backup is null) return;
        _pace.Add(progress, now);
        if (now - _shown < TimeSpan.FromSeconds(1)) return;
        _shown = now;
        // Windows takes no more than 127 letters here.
        var text = $"Rewind {_pace.PercentText}".TrimEnd() + "\n" + _pace.Describe(now, isShort: true);
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    private static void OpenWindow()
    {
        // Through Explorer, so that the window doesn't get this program's administrator rights.
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        try { Process.Start(new ProcessStartInfo(explorer, $"\"{Environment.ProcessPath}\"") { UseShellExecute = false })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void Log(string text)
    {
        try
        {
            if (!ProtectedFolder.IsTrusted(_options.StateFolder)) return;
            var file = Path.Combine(_options.StateFolder, "log.txt");
            if (File.Exists(file) && new FileInfo(file).Length > 1_000_000) File.Delete(file);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm}  {text}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _menu.Close();
        _icon.Visible = false;
        _icon.Dispose();
    }

    private static class Screen
    {
        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);

        /// <summary>True during a full-screen app, a game or a presentation.</summary>
        public static bool IsTaken() => SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;
    }
}

/// <summary>Remembers that the person chose Quit, because Windows would otherwise start Rewind again within the hour.
/// It counts until they sign in again or restart.</summary>
internal static class QuitMark
{
    private static string PathIn(RewindOptions options) => Path.Combine(options.StateFolder, RewindService.QuitFile);

    public static void Set(RewindOptions options)
    {
        try { File.WriteAllText(PathIn(options), FormattableString.Invariant($"{Process.GetCurrentProcess().SessionId} {Started()}")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static bool IsSet(RewindOptions options)
    {
        try
        {
            return File.ReadAllText(PathIn(options)).Split(' ') is [var session, var started]
                && session == Process.GetCurrentProcess().SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                && long.TryParse(started, out var minutes) && Math.Abs(minutes - Started()) <= 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>When Windows started, in minutes. It moves a little when the clock is corrected.</summary>
    private static long Started() => (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).Ticks / TimeSpan.TicksPerMinute;
}
