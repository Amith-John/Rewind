using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace Rewind.App.Theme;

/// <summary>
/// A heading in chunky capitals on a 5 by 7 grid, with a block shadow one cell below.
/// It wraps between words, and draws smaller rather than cutting a word off.
/// Text with letters it has no drawing for is set in the ordinary monospace font instead.
/// </summary>
public sealed class PixelText : FrameworkElement
{
    private const int Advance = 6, GlyphHeight = 7, ShadowCells = 1, LineCells = 10;

    public static readonly DependencyProperty TextProperty = Register(nameof(Text), "");
    public static readonly DependencyProperty CellSizeProperty = Register(nameof(CellSize), 3.0);
    public static readonly DependencyProperty ForegroundProperty = Register<Brush>(nameof(Foreground), Frozen(0xF4, 0xF4, 0xF5));
    public static readonly DependencyProperty ShadowProperty = Register<Brush>(nameof(Shadow), Frozen(0xB5, 0x9B, 0xFF));
    public static readonly DependencyProperty TextAlignmentProperty = Register(nameof(TextAlignment), TextAlignment.Left);

    private List<string> _lines = [];
    private double _cell;
    private FormattedText? _plain;

    public PixelText() => RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public double CellSize { get => (double)GetValue(CellSizeProperty); set => SetValue(CellSizeProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public Brush Shadow { get => (Brush)GetValue(ShadowProperty); set => SetValue(ShadowProperty, value); }
    public TextAlignment TextAlignment { get => (TextAlignment)GetValue(TextAlignmentProperty); set => SetValue(TextAlignmentProperty, value); }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    protected override Size MeasureOverride(Size available)
    {
        _plain = null;
        _lines = [];
        var shown = Drawable(Text ?? "");
        var width = available.Width;
        if (shown is null) return MeasurePlain(width);

        var words = shown.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return default;
        _cell = CellSize;
        var longest = words.Max(word => word.Length) * Advance - 1;
        if (longest * _cell > width) _cell = Math.Max(1, Math.Floor(width / longest * 2) / 2);
        var most = double.IsInfinity(width) ? int.MaxValue : Math.Max(1, (int)((width / _cell + 1) / Advance));

        var line = new StringBuilder();
        foreach (var word in words)
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > most)
            {
                _lines.Add(line.ToString());
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        _lines.Add(line.ToString());
        return new Size((_lines.Max(l => l.Length) * Advance - 1) * _cell, (_lines.Count * LineCells - (LineCells - GlyphHeight - ShadowCells)) * _cell);
    }

    private Size MeasurePlain(double width)
    {
        _plain = new FormattedText(Text.ToUpper(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("JetBrains Mono, Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            CellSize * 8, Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (!double.IsInfinity(width) && width > 0) _plain.MaxTextWidth = width;
        return new Size(_plain.Width, _plain.Height + CellSize);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (_plain is not null)
        {
            _plain.SetForegroundBrush(Shadow);
            drawing.DrawText(_plain, new Point(0, CellSize));
            _plain.SetForegroundBrush(Foreground);
            drawing.DrawText(_plain, new Point(0, 0));
            return;
        }

        var letters = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var shape = letters.Open())
        {
            for (var row = 0; row < _lines.Count; row++)
            {
                var line = _lines[row];
                var left = TextAlignment == TextAlignment.Center ? Math.Floor((RenderSize.Width - (line.Length * Advance - 1) * _cell) / 2) : 0;
                for (var at = 0; at < line.Length; at++)
                {
                    if (!Glyphs.TryGetValue(line[at], out var glyph)) continue;
                    for (var y = 0; y < GlyphHeight; y++)
                        for (var x = 0; x < 5; x++)
                        {
                            if (glyph[y * 6 + x] != '#') continue;
                            var corner = new Point(left + (at * Advance + x) * _cell, (row * LineCells + y) * _cell);
                            shape.BeginFigure(corner, true, true);
                            shape.PolyLineTo([new(corner.X + _cell, corner.Y), new(corner.X + _cell, corner.Y + _cell), new(corner.X, corner.Y + _cell)], false, false);
                        }
                }
            }
        }
        letters.Freeze();
        drawing.PushTransform(new TranslateTransform(0, ShadowCells * _cell));
        drawing.DrawGeometry(Shadow, null, letters);
        drawing.Pop();
        drawing.DrawGeometry(Foreground, null, letters);
    }

    /// <summary>The text in the characters there are drawings for, or null when some letter has none.</summary>
    private static string? Drawable(string text)
    {
        var shown = new StringBuilder();
        foreach (var raw in text.ToUpperInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(raw) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) continue;
            var letter = char.IsWhiteSpace(raw) ? ' ' : raw switch
            {
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u2013' or '\u2014' or '\u2212' => '-',
                '\u00B7' => '.',
                _ => raw,
            };
            if (letter == '\u2026') shown.Append("...");
            else if (letter == ' ' || Glyphs.ContainsKey(letter)) shown.Append(letter);
            else return null;
        }
        return shown.ToString();
    }

    private static DependencyProperty Register<T>(string name, T fallback) => DependencyProperty.Register(name, typeof(T), typeof(PixelText),
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private sealed class Peer(PixelText owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => owner.Text ?? "";
        protected override string GetClassNameCore() => nameof(PixelText);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override bool IsControlElementCore() => true;
    }

    // Seven rows of five cells each.
    private static readonly Dictionary<char, string> Glyphs = new()
    {
        ['A'] = ".###. #...# #...# ##### #...# #...# #...#",
        ['B'] = "####. #...# #...# ####. #...# #...# ####.",
        ['C'] = ".#### #.... #.... #.... #.... #.... .####",
        ['D'] = "####. #...# #...# #...# #...# #...# ####.",
        ['E'] = "##### #.... #.... ####. #.... #.... #####",
        ['F'] = "##### #.... #.... ####. #.... #.... #....",
        ['G'] = ".#### #.... #.... #.### #...# #...# .###.",
        ['H'] = "#...# #...# #...# ##### #...# #...# #...#",
        ['I'] = "##### ..#.. ..#.. ..#.. ..#.. ..#.. #####",
        ['J'] = "..### ...#. ...#. ...#. ...#. #..#. .##..",
        ['K'] = "#...# #..#. #.#.. ##... #.#.. #..#. #...#",
        ['L'] = "#.... #.... #.... #.... #.... #.... #####",
        ['M'] = "#...# ##.## #.#.# #.#.# #...# #...# #...#",
        ['N'] = "#...# ##..# ##..# #.#.# #..## #..## #...#",
        ['O'] = ".###. #...# #...# #...# #...# #...# .###.",
        ['P'] = "####. #...# #...# ####. #.... #.... #....",
        ['Q'] = ".###. #...# #...# #...# #.#.# #..#. .##.#",
        ['R'] = "####. #...# #...# ####. #.#.. #..#. #...#",
        ['S'] = ".#### #.... #.... .###. ....# ....# ####.",
        ['T'] = "##### ..#.. ..#.. ..#.. ..#.. ..#.. ..#..",
        ['U'] = "#...# #...# #...# #...# #...# #...# .###.",
        ['V'] = "#...# #...# #...# #...# #...# .#.#. ..#..",
        ['W'] = "#...# #...# #...# #.#.# #.#.# ##.## #...#",
        ['X'] = "#...# #...# .#.#. ..#.. .#.#. #...# #...#",
        ['Y'] = "#...# #...# .#.#. ..#.. ..#.. ..#.. ..#..",
        ['Z'] = "##### ....# ...#. ..#.. .#... #.... #####",
        ['0'] = ".###. #...# #..## #.#.# ##..# #...# .###.",
        ['1'] = "..#.. .##.. ..#.. ..#.. ..#.. ..#.. .###.",
        ['2'] = ".###. #...# ....# ...#. ..#.. .#... #####",
        ['3'] = "####. ....# ....# .###. ....# ....# ####.",
        ['4'] = "...#. ..##. .#.#. #..#. ##### ...#. ...#.",
        ['5'] = "##### #.... ####. ....# ....# #...# .###.",
        ['6'] = ".###. #.... #.... ####. #...# #...# .###.",
        ['7'] = "##### ....# ...#. ..#.. .#... .#... .#...",
        ['8'] = ".###. #...# #...# .###. #...# #...# .###.",
        ['9'] = ".###. #...# #...# .#### ....# ....# .###.",
        ['.'] = "..... ..... ..... ..... ..... .##.. .##..",
        [','] = "..... ..... ..... ..... .##.. ..#.. .#...",
        [':'] = "..... .##.. .##.. ..... .##.. .##.. .....",
        [';'] = "..... .##.. .##.. ..... .##.. ..#.. .#...",
        ['!'] = "..#.. ..#.. ..#.. ..#.. ..#.. ..... ..#..",
        ['?'] = ".###. #...# ....# ...#. ..#.. ..... ..#..",
        ['-'] = "..... ..... ..... ##### ..... ..... .....",
        ['+'] = "..... ..#.. ..#.. ##### ..#.. ..#.. .....",
        ['\''] = "..#.. ..#.. ..... ..... ..... ..... .....",
        ['"'] = ".#.#. .#.#. ..... ..... ..... ..... .....",
        ['/'] = "....# ...#. ...#. ..#.. .#... .#... #....",
        ['('] = "...#. ..#.. .#... .#... .#... ..#.. ...#.",
        [')'] = ".#... ..#.. ...#. ...#. ...#. ..#.. .#...",
        ['&'] = ".##.. #..#. #.#.. .#... #.#.# #..#. .##.#",
        ['%'] = "##..# ##..# ...#. ..#.. .#... #..## #..##",
    };
}
