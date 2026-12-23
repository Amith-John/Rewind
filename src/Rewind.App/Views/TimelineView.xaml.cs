using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Rewind.App.ViewModels;

namespace Rewind.App.Views;

public partial class TimelineView : UserControl
{
    private const int MostBehind = 5;
    private const double Room = 84;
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
                Text = step <= 3 && Ruler.Items[older - step] is DateEntry entry ? entry.Label : "", FontSize = step < 3 ? 11.5 : 10.5,
                Foreground = Faded(0xB2, 0xB1, 0xBA, 1 - (step - 1) * 0.11),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            };
            // The windows stay solid, so lines don't show through; their edges fade with distance instead.
            Distance.Children.Add(new Border
            {
                Style = (Style)FindResource("TimeWindow"), Child = title, BorderBrush = Faded(0x6E, 0x6E, 0x78, 1 - (step - 1) * 0.17),
                Margin = new Thickness(0, Room - Offset(step), 0, 0),
                RenderTransformOrigin = new Point(0.5, 0), RenderTransform = new ScaleTransform(scale, scale),
            });
        }
    }

    /// <summary>A colour mixed into the background, as far as <paramref name="amount"/> leaves it.</summary>
    private static SolidColorBrush Faded(byte r, byte g, byte b, double amount)
    {
        byte Mix(byte colour, byte ground) => (byte)(ground + (colour - ground) * amount);
        return new SolidColorBrush(Color.FromRgb(Mix(r, 0x0A), Mix(g, 0x0A), Mix(b, 0x0B)));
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
