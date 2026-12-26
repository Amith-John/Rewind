using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Rewind.App.Theme;

/// <summary>Where the falling clocks are. Clocks in one lane fall at the same speed, so they never meet.</summary>
internal sealed class Rain(int width, int height, double cell, Random random)
{
    public const int Small = 11, Large = 15, Times = 8, MostTrail = 4;
    public const double TrailGap = 2.6, Beside = 26, Between = 60;

    public sealed class Clock
    {
        public int Lane, Cells, Time;
        public double Left, Top;
        public bool IsBright;
    }

    private readonly double _laneWidth = Large * cell + Beside;
    private readonly List<(double Speed, double Owed)> _lanes = [];
    public List<Clock> Clocks { get; } = [];
    private double Trail => MostTrail * TrailGap * cell;
    /// <summary>From the top of one clock to where the one above it may begin, at the least.</summary>
    private double Room(int cells) => cells * cell + Trail + Between;

    public void Fill()
    {
        for (var i = 0; i < Math.Max(1, (int)((width + Beside) / _laneWidth)); i++) _lanes.Add((10 + random.NextDouble() * 10, random.NextDouble() * cell));
        var wanted = Math.Clamp((int)Math.Round(30.0 * width * height / (1280 * 820)), 4, 120);
        for (var tries = 0; Clocks.Count < wanted && tries < wanted * 40; tries++)
        {
            var clock = Make(random.Next(_lanes.Count));
            clock.Top = Math.Floor(random.NextDouble() * (height + Trail) / cell) * cell - Trail;
            if (Clocks.All(other => other.Lane != clock.Lane || Apart(clock, other))) Clocks.Add(clock);
        }
    }

    private bool Apart(Clock a, Clock b)
    {
        var (upper, lower) = a.Top < b.Top ? (a, b) : (b, a);
        return lower.Top - upper.Top >= Room(upper.Cells);
    }

    private Clock Make(int lane)
    {
        var cells = random.NextDouble() < 0.45 ? Large : Small;
        return new Clock
        {
            Lane = lane, Cells = cells, Time = random.Next(Times), IsBright = random.Next(5) == 0,
            Left = Math.Round(lane * _laneWidth + random.NextDouble() * (Large - cells) * cell),
        };
    }

    /// <summary>Moves on by some time, in whole cells.</summary>
    /// <param name="push">Extra cells for all, down or up.</param>
    public void Step(double seconds, int push = 0)
    {
        for (var lane = 0; lane < _lanes.Count; lane++)
        {
            var (speed, owed) = _lanes[lane];
            owed += speed * seconds;
            var steps = Math.Floor(owed / cell);
            _lanes[lane] = (speed, owed - steps * cell);
            foreach (var clock in Clocks.Where(clock => clock.Lane == lane)) clock.Top += (steps + push) * cell;
        }
        for (var i = 0; i < Clocks.Count; i++)
        {
            // Its trail has left too.
            if (Clocks[i].Top - Trail <= height) continue;
            var free = Enumerable.Range(0, _lanes.Count).Where(lane => Clocks.All(other => other.Lane != lane || other.Top > 0 && other.Top + Large * cell >= Room(Large))).ToList();
            if (free.Count == 0) continue;
            var next = Make(free[random.Next(free.Count)]);
            next.Top = -next.Cells * cell;
            Clocks[i] = next;
        }
    }
}

/// <summary>The background of every page: small pixel clocks that fall slowly, like rain. It rests while the window isn't in use.</summary>
public sealed class ClockRain : FrameworkElement
{
    private static readonly Brush Ground = Frozen(0x0A, 0x0A, 0x0B);
    // Hour and minute hands in degrees. Only angles that look clean in so few squares.
    private static readonly (double Hour, double Minute)[] Hands = [(270, 0), (90, 0), (180, 90), (0, 90), (180, 270), (0, 180), (135, 0), (225, 0)];
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(90);
    // The large heading stands here on the home page and the settings.
    private static readonly Rect Heading = new(16, 48, 520, 84);

    private readonly VisualCollection _visuals;
    private readonly Dictionary<(int, int, bool), ImageSource> _pictures = [];
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = Tick };
    private Rain? _rain;
    private Window? _window;
    private double _cell, _square, _scale;
    private int _push;

    public ClockRain()
    {
        _visuals = new VisualCollection(this);
        ClipToBounds = true;
        IsHitTestVisible = false;
        _timer.Tick += (_, _) => Fall();
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is null) return;
            _window.Activated += OnUse;
            _window.Deactivated += OnUse;
            _window.StateChanged += OnUse;
            OnUse(null, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            _timer.Stop();
            if (_window is null) return;
            _window.Activated -= OnUse;
            _window.Deactivated -= OnUse;
            _window.StateChanged -= OnUse;
        };
        IsVisibleChanged += (_, _) => OnUse(null, EventArgs.Empty);
    }

    /// <summary>For measuring: go on falling when the window isn't in front.</summary>
    internal bool NeverRests { get; set; }

    private void OnUse(object? sender, EventArgs e) =>
        _timer.IsEnabled = SystemParameters.ClientAreaAnimation && IsVisible && (NeverRests || _window is { IsActive: true, WindowState: not WindowState.Minimized });

    /// <summary>A short rush of time when another backup is chosen.</summary>
    /// <param name="forward">True towards now, false into the past.</param>
    public void Travel(bool forward)
    {
        if (_timer.IsEnabled) _push = forward ? 8 : -8;
    }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override void OnRender(DrawingContext drawing) => drawing.DrawRectangle(Ground, null, new Rect(RenderSize));

    protected override void OnRenderSizeChanged(SizeChangedInfo size)
    {
        base.OnRenderSizeChanged(size);
        Start();
    }

    protected override void OnDpiChanged(DpiScale before, DpiScale now)
    {
        base.OnDpiChanged(before, now);
        Start();
    }

    private void Start()
    {
        if (RenderSize.Width < 1 || RenderSize.Height < 1) return;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale != _scale) _pictures.Clear();
        _scale = scale;
        // Whole pixels of the screen, so every square is sharp and the same size.
        (_cell, _square) = (Math.Round(3.5 * scale) / scale, Math.Max(1, Math.Round(3 * scale)) / scale);
        if (_cell <= _square) _cell = _square + 1 / scale;
        _rain = new Rain((int)RenderSize.Width, (int)RenderSize.Height, _cell, new Random());
        _rain.Fill();
        _visuals.Clear();
        foreach (var clock in _rain.Clocks) _visuals.Add(new DrawingVisual());
        _shown.Clear();
        Place();
    }

    private void Fall()
    {
        var push = Math.Sign(_push);
        _push -= push;
        _rain?.Step(Tick.TotalSeconds, push * 2);
        Place();
    }

    private readonly Dictionary<int, Rain.Clock> _shown = [];

    private void Place()
    {
        for (var i = 0; i < _rain!.Clocks.Count; i++)
        {
            var clock = _rain.Clocks[i];
            var visual = (DrawingVisual)_visuals[i];
            if (_shown.GetValueOrDefault(i) != clock)
            {
                var picture = Picture(clock);
                using (var drawing = visual.RenderOpen()) drawing.DrawImage(picture, new Rect(0, 0, picture.Width, picture.Height));
                _shown[i] = clock;
            }
            var top = Math.Round((clock.Top - TrailHeight) * _scale) / _scale;
            var at = new Vector(Math.Round(clock.Left * _scale) / _scale, top);
            if (visual.Offset == at) continue;
            visual.Offset = at;
            // They fade before the heading and come back after it.
            var bottom = clock.Top + clock.Cells * _cell;
            var away = clock.Left > Heading.Right || clock.Left + clock.Cells * _cell < Heading.Left ? 1 : Math.Max(Heading.Top - bottom, top - Heading.Bottom) / 40;
            visual.Opacity = Math.Clamp(Math.Round(away * 8) / 8, 0, 1);
        }
    }

    private double TrailHeight => Math.Round(Rain.MostTrail * Rain.TrailGap * _cell * _scale) / _scale;

    private ImageSource Picture(Rain.Clock clock)
    {
        if (_pictures.TryGetValue((clock.Cells, clock.Time, clock.IsBright), out var known)) return known;
        var n = clock.Cells;
        var size = n * _cell;
        var visual = new DrawingVisual();
        RenderOptions.SetEdgeMode(visual, EdgeMode.Aliased);
        using (var drawing = visual.RenderOpen())
        {
            var (rim, hand) = clock.IsBright ? (Frozen(0x7A, 0x66, 0xB8), Frozen(0xB5, 0x9B, 0xFF)) : (Frozen(0x4A, 0x45, 0x60), Frozen(0x77, 0x70, 0x8F));
            void Square(double x, double y, Brush colour) => drawing.DrawRectangle(colour, null, new Rect(Math.Round(x * _scale) / _scale, Math.Round(y * _scale) / _scale, _square, _square));
            foreach (var (across, count) in new[] { (0.3, Rain.MostTrail), (0.7, 2) })
                for (var i = 0; i < count; i++)
                {
                    drawing.PushOpacity(0.63 - i * 0.17);
                    Square(across * size, TrailHeight - (i + 1) * Rain.TrailGap * _cell, rim);
                    drawing.Pop();
                }

            var centre = (n - 1) / 2;
            var radius = centre + 0.15;
            for (var y = 0; y < n; y++)
                for (var x = 0; x < n; x++)
                    if (Math.Sqrt((x - centre) * (x - centre) + (y - centre) * (y - centre)) is var far && far > radius - 0.8 && far <= radius + 0.25)
                        Square(x * _cell, TrailHeight + y * _cell, rim);
            var lit = new HashSet<(int, int)>();
            foreach (var (angle, length) in new[] { (Hands[clock.Time].Hour, n * 0.2), (Hands[clock.Time].Minute, n * 0.33) })
                for (var along = 0.0; along <= length; along += 0.25)
                    lit.Add((centre + (int)Math.Round(Math.Sin(angle * Math.PI / 180) * along), centre - (int)Math.Round(Math.Cos(angle * Math.PI / 180) * along)));
            foreach (var (x, y) in lit) Square(x * _cell, TrailHeight + y * _cell, hand);
        }
        var picture = new RenderTargetBitmap((int)Math.Ceiling(size * _scale), (int)Math.Ceiling((size + TrailHeight) * _scale), 96 * _scale, 96 * _scale, PixelFormats.Pbgra32);
        picture.Render(visual);
        picture.Freeze();
        return _pictures[(clock.Cells, clock.Time, clock.IsBright)] = picture;
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
