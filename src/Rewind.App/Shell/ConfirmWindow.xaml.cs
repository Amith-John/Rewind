using System.Windows;

namespace Rewind.App.Shell;

/// <summary>A yes-or-no question whose buttons say what they will do. Cancel is what Escape does.</summary>
internal partial class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string message, string yes)
    {
        TitleMenu.Attach(this);
        InitializeComponent();
        Title = title;
        Heading.Text = title;
        Body.Text = message;
        Yes.Content = yes;
    }

    private void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
}
