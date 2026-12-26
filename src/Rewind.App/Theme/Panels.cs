using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Media;

namespace Rewind.App.Theme;

public enum DayLevel { None, Future, Unknown, Little, Some, Much, Most }

/// <summary>One square of the activity grid.</summary>
public sealed record DayCell(DateTime Date, bool IsToday, DayLevel Level)
{
    public const int Weeks = 12;
}

/// <summary>Shared by the small drawings below: sharp edges, and a repaint when a value changes.</summary>
public abstract class Drawing : FrameworkElement
{
    protected Drawing() => RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);

    protected static DependencyProperty Register<T>(string name, Type owner, T fallback) => DependencyProperty.Register(name, typeof(T), owner,
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    protected static Brush Colour(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(Drawing owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    }
}

/// <summary>A row of blocks that shows how something is divided: first in violet, second in grey, the rest dark.</summary>
public sealed class ShareBar : Drawing
{
    public static readonly DependencyProperty FirstProperty = Register(nameof(First), typeof(ShareBar), 0.0);
    public static readonly DependencyProperty SecondProperty = Register(nameof(Second), typeof(ShareBar), 0.0);
    public static readonly DependencyProperty CountProperty = Register(nameof(Count), typeof(ShareBar), 40);
    private static readonly Brush Violet = Colour("#B59BFF"), Grey = Colour("#B2B1BA"), Dark = Colour("#2F2F35");

    public double First { get => (double)GetValue(FirstProperty); set => SetValue(FirstProperty, value); }
    public double Second { get => (double)GetValue(SecondProperty); set => SetValue(SecondProperty, value); }
    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        var step = (RenderSize.Width + 2) / Count;
        // Something small still gets a block, so it can be seen.
        int Blocks(double share) => share <= 0 ? 0 : Math.Max(1, (int)Math.Round(share * Count));
        var (first, second) = (Blocks(First), Blocks(Second));
        for (var i = 0; i < Count; i++)
            drawing.DrawRectangle(i < first ? Violet : i < first + second ? Grey : Dark, null, new Rect(Math.Round(i * step), 0, Math.Max(1, Math.Round((i + 1) * step) - Math.Round(i * step) - 2), RenderSize.Height));
    }
}

/// <summary>The large progress bar: tall white blocks on a violet base.</summary>
public sealed class TallBar : Drawing
{
    public static readonly DependencyProperty PercentProperty = Register(nameof(Percent), typeof(TallBar), 0.0);
    public static readonly DependencyProperty IsOpenEndedProperty = DependencyProperty.Register(nameof(IsOpenEnded), typeof(bool), typeof(TallBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (bar, _) => ((TallBar)bar).Animate()));
    public static readonly DependencyProperty AlongProperty = Register(nameof(Along), typeof(TallBar), 0.3);
    private const int Count = 100, Run = 14;

    public TallBar() => IsVisibleChanged += (_, _) => Animate();

    /// <summary>True while nobody can say how long it takes. A short run of blocks then travels along.</summary>
    public bool IsOpenEnded { get => (bool)GetValue(IsOpenEndedProperty); set => SetValue(IsOpenEndedProperty, value); }
    public double Along { get => (double)GetValue(AlongProperty); set => SetValue(AlongProperty, value); }

    private void Animate()
    {
        var moves = IsOpenEnded && IsVisible && SystemParameters.ClientAreaAnimation;
        var along = moves ? new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromSeconds(2.4)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever } : null;
        if (along is not null) System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(along, 24);
        BeginAnimation(AlongProperty, along);
    }

    private static readonly Brush White = Colour("#F4F4F5"), Violet = Colour("#B59BFF"), Dark = Colour("#27272A");

    public double Percent { get => (double)GetValue(PercentProperty); set => SetValue(PercentProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        var step = (RenderSize.Width + 2) / Count;
        var (height, foot) = (RenderSize.Height, Math.Round(RenderSize.Height / 4.5));
        for (var i = 0; i < Count; i++)
        {
            var left = Math.Round(i * step);
            var width = Math.Max(1, Math.Round((i + 1) * step) - left - 2);
            drawing.DrawRectangle(Dark, null, new Rect(left, 0, width, height));
            var head = (int)(Along * (Count + Run));
            var part = IsOpenEnded ? i <= head && i > head - Run ? width : 0 : Math.Round(width * Math.Clamp(Percent - i, 0, 1));
            if (part <= 0) continue;
            drawing.DrawRectangle(White, null, new Rect(left, 0, part, height));
            drawing.DrawRectangle(Violet, null, new Rect(left, height - foot, part, foot));
        }
    }
}

/// <summary>The speed over the last two minutes.</summary>
public sealed class SpeedGraph : Drawing
{
    public static readonly DependencyProperty SpeedsProperty = Register<IReadOnlyList<double>>(nameof(Speeds), typeof(SpeedGraph), []);
    private const int Count = 24;
    private static readonly Brush Violet = Colour("#B59BFF"), Under = Colour("#2D2842"), Dark = Colour("#27272A");

    public IReadOnlyList<double> Speeds { get => (IReadOnlyList<double>)GetValue(SpeedsProperty); set => SetValue(SpeedsProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        var (width, height) = (RenderSize.Width, RenderSize.Height);
        drawing.DrawRectangle(Dark, null, new Rect(0, height - 1, width, 1));
        if (Speeds.Count == 0) return;
        var most = Math.Max(1, Speeds.Max());
        var step = width / Count;
        for (var i = 0; i < Speeds.Count; i++)
        {
            // The newest is at the right.
            var left = Math.Round((Count - Speeds.Count + i) * step);
            var tall = Math.Max(3, Math.Round(Speeds[i] / most * (height - 4) / 3) * 3);
            drawing.DrawRectangle(Under, null, new Rect(left, height - 1 - tall, Math.Round(step) - 2, tall));
            drawing.DrawRectangle(Violet, null, new Rect(left, height - 1 - tall, Math.Round(step), 3));
        }
    }
}

/// <summary>A square for each day of the last twelve weeks, brighter when more was new.</summary>
public sealed class ActivityGrid : Drawing
{
    public static readonly DependencyProperty DaysProperty = Register<IReadOnlyList<DayCell>>(nameof(Days), typeof(ActivityGrid), []);
    private const double Left = 23, Top = 18, Across = 22, Down = 20, Wide = 18, High = 16;
    private static readonly Dictionary<DayLevel, Brush> Fills = new()
    {
        [DayLevel.None] = Colour("#26262B"), [DayLevel.Unknown] = Colour("#B59BFF"), [DayLevel.Little] = Colour("#4A3F70"), [DayLevel.Some] = Colour("#7C69B8"),
        [DayLevel.Much] = Colour("#B59BFF"), [DayLevel.Most] = Colour("#DCCFFF"),
    };
    private static readonly Brush Quiet = Colour("#B2B1BA"), White = Colour("#F4F4F5"), Line = Colour("#27272A");

    public IReadOnlyList<DayCell> Days { get => (IReadOnlyList<DayCell>)GetValue(DaysProperty); set => SetValue(DaysProperty, value); }

    protected override Size MeasureOverride(Size available) => new(Left + DayCell.Weeks * Across - 4, Top + 7 * Down - 4);

    protected override void OnRender(DrawingContext drawing)
    {
        void Write(string text, double x, double y) => drawing.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("JetBrains Mono, Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 11, Quiet,
            VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));

        var written = -9;
        for (var i = 0; i < Days.Count; i++)
        {
            var (day, x, y) = (Days[i], Left + i / 7 * Across, Top + i % 7 * Down);
            if (i < 7 && i % 2 == 0) Write(day.Date.ToString("ddd", CultureInfo.CurrentCulture)[..1].ToUpper(CultureInfo.CurrentCulture), 0, y + 1);
            // A month's name stands above the week it starts in, if there is room for it.
            if (i % 7 == 0 && (i == 0 || Days[i - 7].Date.Month != day.Date.Month) && i / 7 - written >= 2 && (i > 0 || Days[Math.Min(14, Days.Count - 1)].Date.Month == day.Date.Month))
            {
                Write(day.Date.ToString("MMM", CultureInfo.CurrentCulture).ToUpper(CultureInfo.CurrentCulture), x, 0);
                written = i / 7;
            }
            var place = new Rect(x, y, Wide, High);
            if (day.Level == DayLevel.Future) drawing.DrawRectangle(null, new Pen(Line, 1), new Rect(x + 0.5, y + 0.5, Wide - 1, High - 1));
            else drawing.DrawRectangle(Fills[day.Level], null, place);
            if (day.IsToday) drawing.DrawRectangle(null, new Pen(White, 2), new Rect(x + 1, y + 1, Wide - 2, High - 2));
        }
    }
}

/// <summary>A small extra word on a control, such as the count on a tab.</summary>
public static class Note
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Note), new PropertyMetadata(""));
    public static string GetText(DependencyObject item) => (string)item.GetValue(TextProperty);
    public static void SetText(DependencyObject item, string value) => item.SetValue(TextProperty, value);
}

/// <summary>For a row of choices: true when the value is the parameter.</summary>
public sealed class IsValue : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value?.ToString() == parameter?.ToString();
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? int.Parse((string)parameter!, CultureInfo.InvariantCulture) : Binding.DoNothing;
}

/// <summary>The height of a page that fills its scroll area, without its margins of 14 in all.</summary>
public sealed class LessMargin : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is double height ? Math.Max(0, height - 14) : 0.0;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Marks a button that makes Windows ask for permission.</summary>
public static class Shield
{
    public static readonly DependencyProperty ShowsProperty = DependencyProperty.RegisterAttached("Shows", typeof(bool), typeof(Shield), new PropertyMetadata(false,
        (item, e) => System.Windows.Automation.AutomationProperties.SetHelpText(item, e.NewValue is true ? "Windows will ask for permission" : "")));
    public static bool GetShows(DependencyObject item) => (bool)item.GetValue(ShowsProperty);
    public static void SetShows(DependencyObject item, bool value) => item.SetValue(ShowsProperty, value);
}
