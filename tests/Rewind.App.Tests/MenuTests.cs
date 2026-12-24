using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Rewind.App.Shell;
using Rewind.App.Theme;

namespace Rewind.App.Tests;

/// <summary>The one thread the menu tests draw on, with the app's styles. WPF allows one Application in a process.</summary>
internal static class Ui
{
    private static readonly Lazy<Dispatcher> Thread = new(Start);

    public static void Run(Action test) => Thread.Value.Invoke(test);

    /// <summary>Lets clicks, bindings and command checks happen.</summary>
    public static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ApplicationIdle);
        Dispatcher.PushFrame(frame);
    }

    /// <summary>A window far off the screen that never takes the keyboard.</summary>
    public static void Away(Window window) => (window.ShowActivated, window.ShowInTaskbar, window.WindowStartupLocation, window.Left, window.Top) =
        (false, false, WindowStartupLocation.Manual, -20000, -20000);

    private static Dispatcher Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
#pragma warning disable WPF0001 // Dark, as the app is: that changes the order in which a window is put together.
                app.ThemeMode = ThemeMode.Dark;
#pragma warning restore WPF0001
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml") });
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Rewind;component/Theme/Styles.xaml") });
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception e) { ready.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.Result;
    }
}

public sealed class MenuTests
{
    private static readonly Rect Area = new(0, 0, 1000, 800);

    [Theory]
    [InlineData(100, 100, 100, 100)] // Below and right of the pointer.
    [InlineData(900, 100, 700, 100)] // Right edge: to the left.
    [InlineData(100, 750, 100, 650)] // Bottom edge: above.
    [InlineData(999, 799, 792, 692)] // Corner: inside the margin.
    [InlineData(2, 2, 8, 8)]
    public void A_menu_stays_on_the_screen(double x, double y, double left, double top) =>
        Assert.Equal(new Point(left, top), MenuPlacement.Beside(new(x, y), new(200, 100), Area, 8));

    [Fact]
    public void A_screen_left_of_and_above_the_first_has_negative_numbers()
    {
        var area = new Rect(-1920, -200, 1920, 1040);
        Assert.Equal(new Point(-1000, 0), MenuPlacement.Beside(new(-1000, 0), new(200, 100), area, 8));
        Assert.Equal(new Point(-210, 690), MenuPlacement.Beside(new(-10, 790), new(200, 100), area, 8));
    }

    [Fact]
    public void A_menu_larger_than_the_screen_starts_at_the_top_left() =>
        Assert.Equal(new Point(8, 8), MenuPlacement.Beside(new(500, 500), new(2000, 2000), Area, 8));

    private static TrayMenu Tray(List<string> chosen) =>
        new(() => chosen.Add("open"), () => chosen.Add("back up"), () => chosen.Add("stop"), () => chosen.Add("quit"));

    private static MenuItem Row(ContextMenu menu, string words) => menu.Items.OfType<MenuItem>().Single(item => (string)item.Header == words);

    private static string Seen(ContextMenu menu) => string.Join(", ", menu.Items.Cast<FrameworkElement>()
        .Where(item => item.Visibility == Visibility.Visible)
        .Select(item => item is MenuItem row ? $"{row.Header}{(row.IsEnabled ? "" : " (off)")}" : "-"));

    [Fact]
    public void The_tray_menu_follows_a_backup() => Ui.Run(() =>
    {
        var tray = Tray([]);
        var menu = tray.Make();
        Assert.Equal("Rewind", menu.Tag);
        Assert.Equal("Open Rewind, Back up now, -, Quit until next sign-in", Seen(menu));
        tray.Busy = true;
        Assert.Equal("Open Rewind, Back up now (off), Stop this backup, -, Quit until next sign-in", Seen(menu));
        Assert.Equal(Seen(menu), Seen(tray.Make()));
        tray.Busy = false;
        Assert.Equal("Open Rewind, Back up now, -, Quit until next sign-in", Seen(tray.Make()));
    });

    [Theory]
    [InlineData("Open Rewind", "open")]
    [InlineData("Back up now", "back up")]
    [InlineData("Stop this backup", "stop")]
    [InlineData("Quit until next sign-in", "quit")]
    public void Each_choice_does_its_own_thing(string words, string done) => Ui.Run(() =>
    {
        var chosen = new List<string>();
        Row(Tray(chosen).Make(), words).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Empty(chosen); // Not before the menu has gone.
        Ui.Pump();
        Assert.Equal([done], chosen);
    });

    [Fact]
    public void Menus_take_Rewinds_own_look() => Ui.Run(() =>
    {
        var menu = Tray([]).Make();
        menu.ApplyTemplate();
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var open = Row(menu, "Open Rewind");
        open.ApplyTemplate();
        Ui.Pump();
        var words = (TextBlock)open.Template.FindName("Words", open);
        Assert.Equal("OPEN REWIND", words.Text);
        Assert.Equal("Open Rewind", new MenuItemAutomationPeer(open).GetName());
        Assert.Equal(32, ((Border)open.Template.FindName("Face", open)).Height);
        var line = menu.Items.OfType<Separator>().Single();
        Assert.Same(Application.Current.FindResource(MenuItem.SeparatorStyleKey), line.Style);
        Assert.False(menu.HasDropShadow);
        Assert.True(menu.DesiredSize.Width >= 220);
        var head = (StackPanel)menu.Template.FindName("Head", menu);
        Assert.Equal("Rewind", head.Children.OfType<PixelText>().Single().Text);
        // A menu without words as its Tag has no heading.
        menu.Tag = null;
        Assert.Equal(Visibility.Collapsed, head.Visibility);
    });

    /// <summary>Which choices of a field's menu can be made. Nothing is chosen, so the clipboard is left alone.</summary>
    private static Dictionary<string, bool> Choices(Control field)
    {
        var window = new Window { Width = 300, Height = 100, Content = field };
        Ui.Away(window);
        window.Show();
        try
        {
            if (field is TextBox text) text.SelectAll();
            if (field is PasswordBox password) password.SelectAll();
            var menu = field.ContextMenu!;
            menu.PlacementTarget = field;
            CommandManager.InvalidateRequerySuggested();
            Ui.Pump();
            return menu.Items.Cast<MenuItem>().ToDictionary(item => (string)item.Header, item =>
            {
                Assert.Same(field, item.CommandTarget);
                return item.IsEnabled;
            });
        }
        finally { window.Close(); }
    }

    [Fact]
    public void A_text_box_offers_cut_copy_and_paste() => Ui.Run(() =>
    {
        var choices = Choices(new TextBox { Text = "words" });
        Assert.Equal(["Cut", "Copy", "Paste"], choices.Keys);
        Assert.True(choices["Cut"] && choices["Copy"]);
        // Whether Paste can be chosen depends on what is on the clipboard.
    });

    [Fact]
    public void A_password_cannot_be_cut_or_copied() => Ui.Run(() =>
    {
        var choices = Choices(new PasswordBox { Password = "secret words" });
        Assert.False(choices["Cut"]);
        Assert.False(choices["Copy"]);
    });

    [Fact]
    public void A_read_only_box_can_only_be_copied_from() => Ui.Run(() =>
    {
        var choices = Choices(new TextBox { Text = "7K2M-QX9D", IsReadOnly = true });
        Assert.Equal([false, true, false], choices.Values);
    });

    [Theory]
    [InlineData(ResizeMode.CanResize, WindowState.Normal, "Restore (off), Minimise, Maximise, -, Close")]
    [InlineData(ResizeMode.CanResize, WindowState.Maximized, "Restore, Minimise, Maximise (off), -, Close")]
    [InlineData(ResizeMode.NoResize, WindowState.Normal, "Close")]
    public void The_title_menu_fits_its_window(ResizeMode resize, WindowState state, string expected) => Ui.Run(() =>
        Assert.Equal(expected, Seen(TitleMenu.Make(new Window { ResizeMode = resize, WindowState = state }))));

    [DllImport("user32.dll")] private static extern nint SendMessageW(nint window, int message, nint where, nint at);
    [DllImport("user32.dll")] private static extern bool EndMenu();

    [Fact]
    public void A_right_click_on_the_title_strip_opens_our_menu_ahead_of_Windows_own() => Ui.Run(() =>
    {
        var opened = new List<string>();
        var watching = true;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (!watching) return;
            var menu = (ContextMenu)sender;
            opened.Add(Seen(menu));
            menu.IsOpen = false;
        }));
        var window = new MainWindow(Make.Window(new FakeService()));
        Ui.Away(window);
        window.Show();
        // Were Windows' menu to open instead, this would shut it, so that the test fails and does not hang.
        var rescue = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Send, (_, _) => EndMenu(), window.Dispatcher);
        try
        {
            SendMessageW(new WindowInteropHelper(window).Handle, 0xA5, 2, 0);
            Ui.Pump();
            Assert.Equal(["Restore (off), Minimise, Maximise, -, Close"], opened);
        }
        finally
        {
            watching = false;
            rescue.Stop();
            window.Close();
        }
    });
}
