using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Rewind.App.Theme;

/// <summary>The face of a progress bar: a row of square blocks. With no known length, a short run of them travels along.</summary>
public sealed class Blocks : FrameworkElement
{
    private const double Gap = 3;

    public static readonly DependencyProperty FractionProperty = Register(nameof(Fraction));
    public static readonly DependencyProperty PhaseProperty = Register(nameof(Phase));
    public static readonly DependencyProperty IsIndeterminateProperty = DependencyProperty.Register(nameof(IsIndeterminate), typeof(bool),
        typeof(Blocks), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((Blocks)d).Animate()));

    private static readonly Brush Lit = Frozen(0xB5, 0x9B, 0xFF);
    private static readonly Brush Unlit = Frozen(0x27, 0x27, 0x2A);

    public Blocks() => IsVisibleChanged += (_, _) => Animate();

    /// <summary>Between 0 and 100.</summary>
    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public double Phase { get => (double)GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }
    public bool IsIndeterminate { get => (bool)GetValue(IsIndeterminateProperty); set => SetValue(IsIndeterminateProperty, value); }

    protected override Size MeasureOverride(Size available) => new(0, 8);

    protected override void OnRender(DrawingContext drawing)
    {
        var side = RenderSize.Height;
        var count = (int)((RenderSize.Width + Gap) / (side + Gap));
        if (count <= 0) return;
        var run = Math.Max(3, count / 6);
        var head = (int)(Phase * (count + run));
        var full = (int)Math.Round(Math.Clamp(Fraction, 0, 100) / 100 * count);
        for (var i = 0; i < count; i++)
        {
            var on = IsIndeterminate ? i <= head && i > head - run : i < full;
            drawing.DrawRectangle(on ? Lit : Unlit, null, new Rect(i * (side + Gap), 0, side, side));
        }
    }

    private void Animate()
    {
        if (IsIndeterminate && IsVisible && SystemParameters.ClientAreaAnimation)
        {
            var along = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(along, 30);
            BeginAnimation(PhaseProperty, along);
        }
        else
        {
            BeginAnimation(PhaseProperty, null);
            Phase = 0.3;
        }
    }

    private static DependencyProperty Register(string name) => DependencyProperty.Register(name, typeof(double), typeof(Blocks),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
