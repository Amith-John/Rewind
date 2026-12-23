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
        InitializeComponent();
    }

    internal void Travel(bool forward) => Sky.Travel(forward);

    /// <summary>Closing in the middle of a backup or restore asks first, then stops it cleanly.</summary>
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing || _main.Current is not { CloseQuestion: { } question } page) return;
        e.Cancel = true;
        if (!new ConfirmWindow("Close Rewind?", question, "Close") { Owner = this }.ShowDialog()!.Value) return;
        _closing = true;
        await page.StopAsync();
        Close();
    }
}
