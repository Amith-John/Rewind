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

    public bool Confirm(string title, string message, string yes) =>
        new ConfirmWindow(title, message, yes) { Owner = Application.Current.MainWindow }.ShowDialog() == true;
}
