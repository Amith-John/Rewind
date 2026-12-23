using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Rewind.App.Theme;

/// <summary>
/// The dials behind every page: faint rings with tick marks and a few coloured arcs, turning very slowly.
/// They spin briefly when the chosen date changes, and rest while the window isn't in use.
/// </summary>
public sealed class TimeRings : FrameworkElement
{
    private static readonly Brush Ground = Frozen(Color.FromRgb(0x0A, 0x0A, 0x0B));
    private static readonly Color Violet = Color.FromRgb(0xB5, 0x9B, 0xFF), Blue = Color.FromRgb(0x6E, 0xA8, 0xFF),
        Orange = Color.FromRgb(0xFF, 0x9F, 0x5A), Green = Color.FromRgb(0x6B, 0xD6, 0xA0);

    private readonly List<(DrawingVisual Visual, RotateTransform Turn, RotateTransform Spin, double Seconds)> _layers = [];
    private readonly List<AnimationClock> _clocks = [];
    private Window? _window;
    private double _spun;

    public TimeRings()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
        // Negative seconds turn anticlockwise.
        foreach (var seconds in new[] { 900.0, -620, 420, -300 })
        {
            var visual = new DrawingVisual();
            var turn = new RotateTransform();
            var spin = new RotateTransform();
            visual.Transform = new TransformGroup { Children = { turn, spin } };
            AddVisualChild(visual);
            _layers.Add((visual, turn, spin, seconds));
        }
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <param name="forward">True towards now (clockwise), false into the past.</param>
    public void Travel(bool forward)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var by = forward ? 16 : -16;
        var from = _spun;
        _spun += by;
        for (var i = 0; i < _layers.Count; i++)
        {
            var reach = 1 + i * 0.35;
            _layers[i].Spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(from * reach, _spun * reach, TimeSpan.FromMilliseconds(700))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
        }
    }

    protected override int VisualChildrenCount => _layers.Count;
    protected override Visual GetVisualChild(int index) => _layers[index].Visual;

    protected override void OnRender(DrawingContext drawing) => drawing.DrawRectangle(Ground, null, new Rect(RenderSize));

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        var centre = new Point(RenderSize.Width / 2, RenderSize.Height * 0.46);
        var reach = Math.Sqrt(RenderSize.Width * RenderSize.Width + RenderSize.Height * RenderSize.Height) / 2;
        foreach (var layer in _layers)
        {
            layer.Turn.CenterX = layer.Spin.CenterX = centre.X;
            layer.Turn.CenterY = layer.Spin.CenterY = centre.Y;
        }
        Draw(0, drawing => { Dial(drawing, centre, reach * 0.24, 60, 4); Arc(drawing, centre, reach * 0.30, 200, 70, Violet); });
        Draw(1, drawing => { Dial(drawing, centre, reach * 0.45, 120, 5); Arc(drawing, centre, reach * 0.52, 320, 55, Blue); });
        Draw(2, drawing => { Dial(drawing, centre, reach * 0.67, 180, 6); Arc(drawing, centre, reach * 0.73, 95, 45, Orange); });
        Draw(3, drawing => { Dial(drawing, centre, reach * 0.90, 240, 7); Arc(drawing, centre, reach * 0.82, 10, 38, Green); Arc(drawing, centre, reach * 0.96, 165, 30, Violet); });
    }

    private void Draw(int layer, Action<DrawingContext> what)
    {
        using var drawing = _layers[layer].Visual.RenderOpen();
        what(drawing);
    }

    private static void Dial(DrawingContext drawing, Point centre, double radius, int ticks, double length)
    {
        var ring = new Pen(Frozen(Color.FromArgb(150, 0x27, 0x27, 0x2A)), 1);
        var mark = new Pen(Frozen(Color.FromArgb(215, 0x27, 0x27, 0x2A)), 1);
        drawing.DrawEllipse(null, ring, centre, radius, radius);
        for (var tick = 0; tick < ticks; tick++)
        {
            var angle = 360.0 * tick / ticks;
            var inward = tick % 5 == 0 ? length * 2 : length;
            drawing.DrawLine(mark, On(centre, radius, angle), On(centre, radius - inward, angle));
        }
    }

    // Drawn in pieces so the two ends can fade out.
    private static void Arc(DrawingContext drawing, Point centre, double radius, double start, double sweep, Color colour)
    {
        const int Pieces = 24;
        for (var piece = 0; piece < Pieces; piece++)
        {
            var light = (byte)(110 * Math.Sin(Math.PI * (piece + 0.5) / Pieces));
            var shape = new StreamGeometry();
            using (var path = shape.Open())
            {
                path.BeginFigure(On(centre, radius, start + sweep * piece / Pieces), false, false);
                path.ArcTo(On(centre, radius, start + sweep * (piece + 1) / Pieces), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            }
            drawing.DrawGeometry(null, new Pen(Frozen(Color.FromArgb(light, colour.R, colour.G, colour.B)), 1.25), shape);
        }
    }

    private static Point On(Point centre, double radius, double degrees) =>
        new(centre.X + Math.Cos(degrees * Math.PI / 180) * radius, centre.Y + Math.Sin(degrees * Math.PI / 180) * radius);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _window = Window.GetWindow(this);
        if (_window is null || !SystemParameters.ClientAreaAnimation) return;
        if (_clocks.Count == 0)
            foreach (var (_, turn, _, seconds) in _layers)
            {
                var around = new DoubleAnimation(0, Math.Sign(seconds) * 360, TimeSpan.FromSeconds(Math.Abs(seconds)))
                {
                    RepeatBehavior = RepeatBehavior.Forever,
                };
                Timeline.SetDesiredFrameRate(around, 20);
                var clock = around.CreateClock();
                turn.ApplyAnimationClock(RotateTransform.AngleProperty, clock);
                _clocks.Add(clock);
            }
        _window.Activated += OnWindowChanged;
        _window.Deactivated += OnWindowChanged;
        _window.StateChanged += OnWindowChanged;
        OnWindowChanged(this, EventArgs.Empty);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_window is null) return;
        _window.Activated -= OnWindowChanged;
        _window.Deactivated -= OnWindowChanged;
        _window.StateChanged -= OnWindowChanged;
    }

    private void OnWindowChanged(object? sender, EventArgs e)
    {
        var run = _window is { IsActive: true, WindowState: not WindowState.Minimized };
        foreach (var clock in _clocks)
        {
            if (run) clock.Controller!.Resume();
            else clock.Controller!.Pause();
        }
    }

    private static Brush Frozen(Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }
}
