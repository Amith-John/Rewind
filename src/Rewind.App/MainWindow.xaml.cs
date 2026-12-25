using System.ComponentModel;
using System.Windows;
using Rewind.App.Shell;
using Rewind.App.ViewModels;

namespace Rewind.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _main;
    private bool _closing;

    public MainWindow(MainViewModel main)
    {
        _main = main;
        DataContext = main;
        TitleMenu.Attach(this);
        InitializeComponent();
        StateChanged += (_, _) => FitToState();
        var second = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var ticks = 0;
        second.Tick += async (_, _) =>
        {
            await main.Job.LookAsync();
            if (++ticks % 4 == 0 && main.Current is TimelineViewModel page) await page.LookForDriveAsync();
        };
        Loaded += (_, _) => second.Start();
        Closed += (_, _) => second.Stop();
    }

    private void OnMinimise(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximise(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void FitToState()
    {
        // A maximised window without a title bar hangs over the screen's edges, so its contents are moved in.
        var full = WindowState == WindowState.Maximized;
        Root.Margin = new Thickness(full ? 8 : 0);
        MaximiseButton.Tag = full ? "M2,2 V0 H10 V8 H8 M0,2 H8 V10 H0 Z" : "M0,0 H10 V10 H0 Z";
        var name = full ? "Restore window size" : "Maximise";
        MaximiseButton.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(MaximiseButton, name);
    }

    internal void Travel(bool forward) => Sky.Travel(forward);

    /// <summary>Closing in the middle of a backup or restore asks first, then stops it cleanly.</summary>
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing || _main.CloseQuestion is not { } question) return;
        e.Cancel = true;
        if (!new ConfirmWindow("Close Rewind?", question, "Close") { Owner = this }.ShowDialog()!.Value) return;
        _closing = true;
        await _main.StopAsync();
        Close();
    }
}
