using System.ComponentModel;
using System.Diagnostics;

namespace Rewind.Core.Restore;

public interface IAppCloser
{
    /// <summary>Asks apps to close and returns the names of those still open.</summary>
    /// <param name="installed">When its installer ran, if it just did. Only an app started in that time may be ended, because its installer started it.</param>
    IReadOnlyList<string> Close(IReadOnlyList<string> processNames, (DateTime FromUtc, DateTime ToUtc)? installed);
}

public sealed class AppCloser(TimeSpan patience) : IAppCloser
{
    public IReadOnlyList<string> Close(IReadOnlyList<string> processNames, (DateTime FromUtc, DateTime ToUtc)? installed)
    {
        var open = processNames.SelectMany(Process.GetProcessesByName).ToList();
        try
        {
            foreach (var process in open) Try(() => process.CloseMainWindow());
            var deadline = DateTime.UtcNow + patience;
            while (DateTime.UtcNow < deadline && open.Any(IsRunning)) Thread.Sleep(100);
            foreach (var process in open.Where(IsRunning))
            {
                Try(() =>
                {
                    var started = process.StartTime.ToUniversalTime();
                    if (installed is not { } time || started < time.FromUtc || started > time.ToUtc) return;
                    process.Kill();
                    process.WaitForExit(2000);
                });
            }
            return [.. open.Where(IsRunning).Select(process => process.ProcessName).Distinct()];
        }
        finally { foreach (var process in open) process.Dispose(); }
    }

    private static bool IsRunning(Process process)
    {
        try { return !process.HasExited; }
        catch (Win32Exception) { return true; }
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
    }
}
