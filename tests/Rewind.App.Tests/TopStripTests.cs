using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Rewind.App.ViewModels;
using Rewind.Core.Backup;
using Rewind.Core.Restore;

namespace Rewind.App.Tests;

/// <summary>The window has no title bar of its own, so Windows asks what is under the mouse: a button, or a place to drag the window by.
/// Pressing a button in code doesn't ask, so only this shows whether a real click arrives.</summary>
public sealed class TopStripTests
{
    private const int HitTest = 0x84, Down = 0x201, Up = 0x202, Client = 1, Caption = 2, LeftButton = 1;

    [DllImport("user32.dll")] private static extern nint SendMessageW(nint window, int message, nint wide, nint large);
    // Only for this thread. The real mouse isn't touched.
    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint window);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();

    private static nint Pack(Point point) => (nint)(((int)point.Y << 16) | ((int)point.X & 0xFFFF));

    private static int At(Window window, FrameworkElement on, double x, double y) =>
        (int)SendMessageW(new WindowInteropHelper(window).Handle, HitTest, 0, Pack(on.PointToScreen(new Point(x, y))));

    private static IEnumerable<T> Inside<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) yield return found;
            foreach (var deeper in Inside<T>(child)) yield return deeper;
        }
    }

    private static List<Button> TopButtons(Window window) => [.. Inside<Button>(window).Where(button => button.IsVisible && button.TranslatePoint(new Point(), window).Y < 48)];

    private static string NameOf(Button button) => System.Windows.Automation.AutomationProperties.GetName(button) is { Length: > 0 } name ? name : button.Content?.ToString() ?? "?";

    private static MainWindow Open(MainViewModel main)
    {
        var window = new MainWindow(main);
        Ui.Away(window);
        window.Show();
        Ui.Pump();
        return window;
    }

    private static void Wait(Task task)
    {
        for (var i = 0; i < 500 && !task.IsCompleted; i++)
        {
            Ui.Pump();
            Thread.Sleep(5);
        }
        Assert.True(task.IsCompletedSuccessfully);
        Ui.Pump();
    }

    [Theory]
    [InlineData("home", false)]
    [InlineData("home", true)]
    [InlineData("settings", false)]
    [InlineData("settings", true)]
    [InlineData("set up", false)]
    [InlineData("find", false)]
    [InlineData("restore", false)]
    [InlineData("report", false)]
    public void Clicks_reach_every_button_at_the_top(string page, bool busy) => Ui.Run(() =>
    {
        var service = Make.SetUpService(0, Make.App("Discord"));
        using var release = new ManualResetEventSlim();
        service.Backup = (_, _) => release.Wait(10_000);
        var main = Make.Window(service);
        var window = Open(main);
        try
        {
            Wait(main.StartAsync());
            if (busy) _ = ((TimelineViewModel)main.Current!).BackUpCommand.ExecuteAsync();
            if (page == "settings") Wait(main.ShowSetupAsync(SetupMode.Settings));
            if (page == "set up") Wait(main.ShowSetupAsync(SetupMode.SetUp));
            if (page == "find") Wait(main.ShowSetupAsync(SetupMode.Restore));
            if (page == "restore") Wait(((TimelineViewModel)main.Current!).RestoreCommand.ExecuteAsync());
            if (page == "report") Wait(main.ShowReportAsync(new RestoreReport(), false));
            foreach (var state in new[] { WindowState.Normal, WindowState.Maximized })
            {
                if (state == WindowState.Maximized && page != "home") continue;
                window.WindowState = state;
                Ui.Pump();
                // One that is off has nothing to click.
                var buttons = TopButtons(window).Where(button => button.IsEnabled).ToList();
                Assert.True(buttons.Count >= 3, "The window's own three buttons should be there.");
                if (page is "home" or "settings") Assert.True(buttons.Count > 3);
                foreach (var button in buttons)
                    foreach (var (x, y) in new[] { (0.5, 0.5), (0.05, 0.5), (0.95, 0.5), (0.5, 0.2), (0.5, 0.8) })
                        Assert.True(Client == At(window, button, x * button.ActualWidth, y * button.ActualHeight), $"{NameOf(button)} on {page} at {x}, {y}, {state}");
                Assert.Equal(Caption, At(window, window, window.ActualWidth / 4, 24));
            }
        }
        finally
        {
            release.Set();
            Wait(main.Job.StopAsync());
            window.Close();
        }
    });

    [Fact]
    public void A_mouse_click_on_settings_opens_them() => Ui.Run(() =>
    {
        var main = Make.Window(Make.SetUpService());
        var window = Open(main);
        var keys = new byte[256];
        GetKeyboardState(keys);
        try
        {
            Wait(main.StartAsync());
            var button = TopButtons(window).Single(one => one.Content as string == "Settings");
            var middle = new Point(button.ActualWidth / 2, button.ActualHeight / 2);
            Assert.Equal(Client, At(window, button, middle.X, middle.Y));
            var handle = new WindowInteropHelper(window).Handle;
            var inWindow = PresentationSource.FromVisual(window)!.CompositionTarget.TransformToDevice.Transform(button.TranslatePoint(middle, (UIElement)PresentationSource.FromVisual(window)!.RootVisual));
            // WPF ignores a click while the real pointer is elsewhere, unless the window has asked for all of them.
            SetCapture(handle);
            keys[LeftButton] = 0x80;
            SetKeyboardState(keys);
            SendMessageW(handle, Down, LeftButton, Pack(inWindow));
            keys[LeftButton] = 0;
            SetKeyboardState(keys);
            SendMessageW(handle, Up, 0, Pack(inWindow));
            for (var i = 0; i < 200 && main.Current is not SetupViewModel; i++) { Ui.Pump(); Thread.Sleep(5); }
            Assert.IsType<SetupViewModel>(main.Current);
        }
        finally
        {
            keys[LeftButton] = 0;
            SetKeyboardState(keys);
            ReleaseCapture();
            window.Close();
        }
    });
}
