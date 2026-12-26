using System.Windows;
using Rewind.Core.Storage;

namespace Rewind.App.Shell;

/// <summary>Asks for the password of a backup, or for a new one.</summary>
internal partial class PasswordWindow : Window
{
    private readonly bool _isNew;

    public PasswordWindow(string title, string message, bool isNew, bool optional)
    {
        TitleMenu.Attach(this);
        InitializeComponent();
        _isNew = isNew;
        Title = title;
        Heading.Text = title;
        Body.Text = message;
        Again.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
        Encrypt.Visibility = optional ? Visibility.Visible : Visibility.Collapsed;
        Encrypt.IsChecked = !optional;
        Loaded += (_, _) => { if (Boxes.IsVisible) First.Focus(); };
        Refresh();
    }

    /// <summary>Null when the person chose no encryption.</summary>
    public string? Password => Encrypt.IsChecked == true ? First.Password : null;

    private void OnTyped(object sender, RoutedEventArgs e) => Refresh();

    private void OnEncrypt(object sender, RoutedEventArgs e)
    {
        Refresh();
        if (Boxes.IsVisible) First.Focus();
    }

    private void Refresh()
    {
        if (Yes is null) return;
        var encrypt = Encrypt.IsChecked == true;
        Boxes.Visibility = encrypt ? Visibility.Visible : Visibility.Collapsed;
        var problem = !encrypt ? null
            : !_isNew ? First.Password.Length == 0 ? "" : null
            : First.Password.Length < KeyInfo.ShortestPassword ? $"Use at least {KeyInfo.ShortestPassword} characters. A few random words work well."
            : First.Password != Second.Password ? "The two passwords aren't the same yet."
            : null;
        Hint.Text = problem ?? "If you lose this password and the recovery key you get next, nobody can open the backup.";
        Yes.IsEnabled = problem is null;
    }

    private void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
}
