using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rewind.App.Shell;

namespace Rewind.App.Demo;

/// <summary>The small windows on their own, for <c>--page</c>.</summary>
internal static class SmallWindows
{
    public static Window? Make(string page) => page switch
    {
        "prompt" => PromptWindow.ForBackup(@"E:\", TimeSpan.FromSeconds(60)),
        "failed" => PromptWindow.ForFailure("The backup drive was disconnected. Your earlier backups are safe."),
        "password" => new PasswordWindow("Save as a file", "All your backups go into this one file. Next time, choose the same file and only the changes are added.", true, true)
            .With(window => window.Encrypt.IsChecked = true),
        "recovery" => new RecoveryWindow("7K2M-QX9D-4HTV-B6NE-0RWP-J3GA-5YCS-8ZF1"),
        "menu" => TrayMenuPage(busy: false),
        "menu-busy" => TrayMenuPage(busy: true),
        _ => null,
    };

    /// <summary>The menu by the clock, without the clock. Its choices only say which one was made.</summary>
    private static Window TrayMenuPage(bool busy)
    {
        var line = new TextBlock
        {
            Text = "Right-click anywhere to see the menu.", Style = (Style)Application.Current.FindResource("Quiet"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var window = new Window
        {
            Title = "Rewind", Width = 480, Height = 320, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = (FontFamily)Application.Current.FindResource("Mono"), Background = (Brush)Application.Current.FindResource("Ground"),
            Content = new Grid { Background = Brushes.Transparent, Children = { line } },
        };
        void Say(string choice) => line.Text = choice + " was chosen.";
        var menu = new TrayMenu(() => Say("Open Rewind"), () => Say("Back up now"), () => Say("Stop this backup"), () => Say("Quit")) { Busy = busy };
        window.MouseRightButtonUp += (_, click) => menu.Open(window.PointToScreen(click.GetPosition(window)));
        // Not while taking a screenshot, when the window is off the screen and never active.
        window.ContentRendered += (_, _) => { if (window.ShowActivated) menu.Open(window.PointToScreen(new Point(40, 30))); };
        return window;
    }

    private static T With<T>(this T item, Action<T> change)
    {
        change(item);
        return item;
    }
}
