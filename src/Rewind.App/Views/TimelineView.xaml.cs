using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Rewind.App.ViewModels;

namespace Rewind.App.Views;

public partial class TimelineView : UserControl
{
    private const int MostBehind = 2;
    private const double Peek = 20, Inset = 16;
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
        var newer = _shown < before;
        (Window.GetWindow(this) as MainWindow)?.Travel(newer);
        Animate(FrontScale, ScaleTransform.ScaleXProperty, newer ? 1.1 : 0.93, 1);
        Animate(FrontScale, ScaleTransform.ScaleYProperty, newer ? 1.1 : 0.93, 1);
        Animate(FrontMove, TranslateTransform.YProperty, newer ? 46 : -14, 0);
        Front.BeginAnimation(OpacityProperty, Ease(newer ? 0 : 0.35, 1));
    }

    /// <summary>The next one or two older backups, peeking out above.</summary>
    private void ShowWindowsBehind(int chosen)
    {
        Distance.Children.Clear();
        var behind = Math.Min(Ruler.Items.Count - 1 - chosen, MostBehind);
        for (var step = behind; step > 0; step--)
            Distance.Children.Add(new Border
            {
                Style = (Style)FindResource("TimeWindow"), BorderBrush = Faded(0x6E, 0x6E, 0x78, 1 - (step - 1) * 0.17), Height = Peek + 8,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(step * Inset, (behind - step) * Peek, step * Inset, 0),
                Child = new TextBlock
                {
                    Text = Ruler.Items[chosen + step] is DateEntry entry ? entry.Label : "", FontSize = 11, Foreground = Faded(0xB2, 0xB1, 0xBA, 1 - (step - 1) * 0.11),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0),
                },
            });
        Front.Margin = new Thickness(0, behind * Peek, 0, 0);
    }

    /// <summary>A colour mixed into the background, as far as <paramref name="amount"/> leaves it.</summary>
    private static SolidColorBrush Faded(byte r, byte g, byte b, double amount)
    {
        byte Mix(byte colour, byte ground) => (byte)(ground + (colour - ground) * amount);
        return new SolidColorBrush(Color.FromRgb(Mix(r, 0x0A), Mix(g, 0x0A), Mix(b, 0x0B)));
    }

    private static void Animate(Animatable target, DependencyProperty property, double from, double to) =>
        target.BeginAnimation(property, Ease(from, to));

    private static DoubleAnimation Ease(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(380))
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };
}
