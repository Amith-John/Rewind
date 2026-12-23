using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Rewind.App.ViewModels;

namespace Rewind.App.Views;

public partial class TimelineView : UserControl
{
    private const int MostBehind = 5;
    private const double Room = 76;
    private int _shown = -1;

    public TimelineView() => InitializeComponent();

    // A tree's chosen item can't be bound, so it is passed on here.
    private void OnFileChosen(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is TimelineViewModel page) page.SelectedFile = e.NewValue as FileNode;
    }

    private void OnDateChosen(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Ruler || Ruler.SelectedIndex < 0) return;
        Ruler.ScrollIntoView(Ruler.SelectedItem);
        var before = _shown;
        _shown = Ruler.SelectedIndex;
        ShowWindowsBehind(_shown);
        if (before < 0 || before == _shown || !SystemParameters.ClientAreaAnimation) return;

        // An older backup comes forward out of the distance; a newer one drops in from in front.
        var newer = _shown > before;
        (Window.GetWindow(this) as MainWindow)?.Travel(newer);
        Animate(FrontScale, ScaleTransform.ScaleXProperty, newer ? 1.1 : 0.93, 1);
        Animate(FrontScale, ScaleTransform.ScaleYProperty, newer ? 1.1 : 0.93, 1);
        Animate(FrontMove, TranslateTransform.YProperty, newer ? 46 : -14, 0);
        Front.BeginAnimation(OpacityProperty, Ease(newer ? 0 : 0.35, 1));
    }

    /// <summary>One faded window for each older backup, up to five.</summary>
    private void ShowWindowsBehind(int older)
    {
        Distance.Children.Clear();
        for (var step = Math.Min(older, MostBehind); step > 0; step--)
        {
            var scale = Math.Pow(0.945, step);
            var title = new TextBlock
            {
                // Beyond the third there is no room for a readable date.
                Text = step <= 3 && Ruler.Items[older - step] is DateEntry entry ? entry.Label : "", FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0xD5, 0xDA, 0xF2)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0),
            };
            Distance.Children.Add(new Border
            {
                Style = (Style)FindResource("SpaceWindow"), Child = title, Opacity = 0.88 - step * 0.13,
                Margin = new Thickness(0, Room - Offset(step), 0, 0),
                RenderTransformOrigin = new Point(0.5, 0), RenderTransform = new ScaleTransform(scale, scale),
            });
        }
    }

    // Each window peeks out a little less than the one in front of it, as things do when they are further away.
    private static double Offset(int step) => Room * (1 - Math.Pow(0.74, step)) / (1 - Math.Pow(0.74, MostBehind));

    private static void Animate(Animatable target, DependencyProperty property, double from, double to) =>
        target.BeginAnimation(property, Ease(from, to));

    private static DoubleAnimation Ease(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(380))
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };
}
