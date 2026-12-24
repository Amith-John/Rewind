using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Rewind.App.Shell;

internal sealed class Dialogs : IDialogs
{
    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }

    private const string FileTypes = "Rewind backups (*.rewind)|*.rewind";

    public string? PickFileToSave(string? last)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save your backups as one file. Choose the same file again to add only what changed.",
            Filter = FileTypes, DefaultExt = ".rewind", OverwritePrompt = false,
            FileName = last is null ? Environment.MachineName : Path.GetFileName(last),
            InitialDirectory = last is not null && Path.GetDirectoryName(last) is { } folder && Directory.Exists(folder) ? folder : "",
        };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    public string? PickFileToOpen()
    {
        var dialog = new OpenFileDialog { Title = "Choose a .rewind file", Filter = FileTypes };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    public NewPassword? AskNewPassword(string title, string message, bool optional)
    {
        var window = new PasswordWindow(title, message, isNew: true, optional) { Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true ? new NewPassword(window.Password) : null;
    }

    public string? AskPassword(string title, string message)
    {
        var window = new PasswordWindow(title, message, isNew: false, optional: false) { Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true ? window.Password : null;
    }

    public void ShowRecoveryKey(string key) => new RecoveryWindow(key) { Owner = Application.Current.MainWindow }.ShowDialog();

    public bool Confirm(string title, string message, string yes) =>
        new ConfirmWindow(title, message, yes) { Owner = Application.Current.MainWindow }.ShowDialog() == true;
}
