using System.Windows.Controls;
using Rewind.App.ViewModels;

namespace Rewind.App.Views;

public partial class SetupView : UserControl
{
    public SetupView()
    {
        InitializeComponent();
        // The same choices, arranged for someone who has made them before.
        DataContextChanged += (_, e) => { if (e.NewValue is SetupViewModel { Mode: SetupMode.Settings }) Content = new SettingsView(); };
    }
}
