using System.Windows;
using System.Windows.Controls;

namespace Rewind.App.Views;

public partial class SettingsView : UserControl
{
    private readonly FrameworkElement[] _sections;
    private bool _following;

    public SettingsView()
    {
        InitializeComponent();
        _sections = [Drive, Schedule, Folders, Apps, Encryption];
        Names.SelectedIndex = 0;
    }

    private double TopOf(int at) => _sections[at].TranslatePoint(new Point(), Sections).Y;

    private void OnName(object sender, SelectionChangedEventArgs e)
    {
        if (!_following && IsLoaded && Names.SelectedIndex >= 0) Scroller.ScrollToVerticalOffset(TopOf(Names.SelectedIndex));
    }

    /// <summary>Marks the section that is at the top.</summary>
    private void OnScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0 || !IsLoaded) return;
        // The last ones may never reach the top, so a chosen one stays marked while it can be seen.
        if (Names.IsKeyboardFocusWithin || Names.IsMouseOver) return;
        var now = Array.FindLastIndex(_sections, section => section.TranslatePoint(new Point(), Sections).Y <= Scroller.VerticalOffset + 40);
        _following = true;
        Names.SelectedIndex = Math.Max(0, now);
        _following = false;
    }
}
