using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace Rewind.App.Shell;

/// <summary>Shows the recovery key once. It only closes after the person says they kept it.</summary>
internal partial class RecoveryWindow : Window
{
    public RecoveryWindow(string key)
    {
        TitleMenu.Attach(this);
        InitializeComponent();
        Key.Text = key;
    }

    private void OnKept(object sender, RoutedEventArgs e) => Done.IsEnabled = Kept.IsChecked == true;
    private void OnDone(object sender, RoutedEventArgs e) => Close();

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Key.Text);
            Result.Text = "Copied. Paste it somewhere safe.";
        }
        catch (COMException) { Result.Text = "Another app is using the clipboard. Try again."; }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Title = "Save the recovery key", Filter = "Text (*.txt)|*.txt", FileName = "Rewind recovery key.txt" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, $"Rewind recovery key, made on {DateTime.Now:D}{Environment.NewLine}{Environment.NewLine}{Key.Text}{Environment.NewLine}");
            Result.Text = "Saved. Move it off this PC and the backup drive.";
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Result.Text = problem.Message; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (Kept.IsChecked == true) return;
        e.Cancel = true;
        Result.Text = "Tick the box once you have saved the key.";
    }
}
