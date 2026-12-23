using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Rewind.App.Theme;

/// <summary>The night sky behind every page. Stars rush past briefly when the chosen date changes.</summary>
public sealed class SpaceBackdrop : FrameworkElement
{
    public static readonly DependencyProperty DepthProperty = DependencyProperty.Register(nameof(Depth), typeof(double),
        typeof(SpaceBackdrop), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    // The same stars every time, so the sky doesn't jump when the window is resized.
    private static readonly (double Angle, double Distance, double Size, byte Light)[] Stars = MakeStars();
    private static readonly Brush[] StarBrushes = [.. Enumerable.Range(0, 256).Select(light => Frozen(new SolidColorBrush(Color.FromArgb((byte)light, 226, 232, 255))))];
    private static readonly Brush Sky = Frozen(new LinearGradientBrush(
        [new(Color.FromRgb(5, 6, 18), 0), new(Color.FromRgb(13, 14, 38), 0.55), new(Color.FromRgb(6, 7, 20), 1)], 90));
    private static readonly Brush WarmCloud = Cloud(Color.FromArgb(92, 156, 62, 128), 0.76, 0.28, 0.52);
    private static readonly Brush CoolCloud = Cloud(Color.FromArgb(105, 46, 86, 176), 0.24, 0.66, 0.6);
    private static readonly Brush Core = Cloud(Color.FromArgb(70, 150, 170, 255), 0.5, 0.42, 0.34);

    /// <summary>How far we have travelled. Only the fraction matters: a whole step brings the stars back to their places.</summary>
    public double Depth { get => (double)GetValue(DepthProperty); set => SetValue(DepthProperty, value); }

    /// <param name="forward">True towards now, false into the past.</param>
    public void Travel(bool forward)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var from = Depth - Math.Floor(Depth);
        BeginAnimation(DepthProperty, new DoubleAnimation(from, from + (forward ? 0.22 : -0.22), TimeSpan.FromMilliseconds(520))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var area = new Rect(RenderSize);
        drawing.PushClip(new RectangleGeometry(area));
        foreach (var brush in new[] { Sky, CoolCloud, WarmCloud, Core }) drawing.DrawRectangle(brush, null, area);
        var centre = new Point(area.Width / 2, area.Height * 0.42);
        var reach = Math.Sqrt(area.Width * area.Width + area.Height * area.Height) * 0.62;
        foreach (var (angle, distance, size, light) in Stars)
        {
            var travelled = distance + Depth;
            travelled -= Math.Floor(travelled);
            var radius = Math.Pow(travelled, 0.75) * reach;
            var place = new Point(centre.X + Math.Cos(angle) * radius, centre.Y + Math.Sin(angle) * radius);
            var grown = size * (0.55 + travelled * 0.75);
            drawing.DrawEllipse(StarBrushes[(int)(light * Math.Min(1, travelled * 4))], null, place, grown, grown);
        }
        drawing.Pop();
    }

    private static (double, double, double, byte)[] MakeStars()
    {
        var random = new Random(1984);
        return [.. Enumerable.Range(0, 420).Select(_ => (random.NextDouble() * Math.Tau, random.NextDouble(),
            0.45 + Math.Pow(random.NextDouble(), 5) * 1.5, (byte)random.Next(70, 245)))];
    }

    private static Brush Cloud(Color colour, double x, double y, double radius) => Frozen(new RadialGradientBrush(
        [new(colour, 0), new(Color.FromArgb((byte)(colour.A / 3), colour.R, colour.G, colour.B), 0.5), new(Color.FromArgb(0, colour.R, colour.G, colour.B), 1)])
    {
        Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = radius, RadiusY = radius,
    });

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
