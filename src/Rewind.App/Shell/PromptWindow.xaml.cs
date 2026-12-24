using System.Windows;
using System.Windows.Threading;

namespace Rewind.App.Shell;

/// <summary>The small box above the taskbar. It never takes the keyboard away from what the person is doing.</summary>
internal partial class PromptWindow : Window
{
    private const double Edge = 12;
    private readonly TaskCompletionSource<bool> _answer = new();

    private PromptWindow(string heading, string yes, string no)
    {
        InitializeComponent();
        Heading.Text = heading;
        Yes.Content = yes;
        No.Content = no;
        SizeChanged += (_, _) => Place();
        Closed += (_, _) => _answer.TrySetResult(false);
    }

    private void Place()
    {
        Left = SystemParameters.WorkArea.Right - ActualWidth - Edge;
        Top = SystemParameters.WorkArea.Bottom - ActualHeight - Edge;
    }

    /// <summary>Asks before an automatic backup. No answer means yes, so backups don't quietly stop.</summary>
    /// <returns>False for "Later".</returns>
    public static async Task<bool> AskAsync(string destination, TimeSpan wait, CancellationToken cancel)
    {
        var window = ForBackup(destination, wait);
        var end = DateTime.UtcNow + wait;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            // The pointer resting on the box means the person is about to answer.
            if (window.IsMouseOver && end - DateTime.UtcNow < TimeSpan.FromSeconds(5)) end = DateTime.UtcNow.AddSeconds(5);
            window.Count(destination, end - DateTime.UtcNow, wait);
            if (DateTime.UtcNow >= end) window._answer.TrySetResult(true);
        };
        using var stop = cancel.Register(() => window._answer.TrySetResult(false));
        window.Show();
        timer.Start();
        try { return await window._answer.Task; }
        finally
        {
            timer.Stop();
            window.Close();
        }
    }

    internal static PromptWindow ForBackup(string destination, TimeSpan wait)
    {
        var window = new PromptWindow("Time to back up", "Back up now", "In an hour");
        window.Count(destination, wait, wait);
        return window;
    }

    private void Count(string destination, TimeSpan left, TimeSpan whole)
    {
        Body.Text = $"Backing up to {destination} in {Math.Max(0, Math.Ceiling(left.TotalSeconds)):0} seconds. You can keep working.";
        TimeLeft.ScaleX = Math.Clamp(left / whole, 0, 1);
    }

    /// <summary>Says that a backup failed. True when the person wants to open Rewind.</summary>
    public static async Task<bool> TellAsync(string problem)
    {
        var window = ForFailure(problem);
        window.Show();
        await Task.WhenAny(window._answer.Task, Task.Delay(TimeSpan.FromMinutes(2)));
        var open = window._answer.Task is { IsCompletedSuccessfully: true, Result: true };
        window.Close();
        return open;
    }

    internal static PromptWindow ForFailure(string problem)
    {
        var window = new PromptWindow("Backup didn't finish", "Open Rewind", "Close");
        window.Body.Text = problem;
        window.Track.Visibility = Visibility.Collapsed;
        return window;
    }

    private void OnYes(object sender, RoutedEventArgs e) => _answer.TrySetResult(true);
    private void OnNo(object sender, RoutedEventArgs e) => _answer.TrySetResult(false);
}
