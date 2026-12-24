using System.Windows;

namespace Rewind.App.Shell;

/// <summary>Where a menu goes beside a clicked point. Everything is in real pixels.</summary>
internal static class MenuPlacement
{
    /// <param name="area">The part of the screen without the taskbar.</param>
    /// <param name="margin">Kept free along the edges of that part.</param>
    /// <returns>The top left corner of the menu.</returns>
    public static Point Beside(Point point, Size menu, Rect area, double margin)
    {
        var (left, right) = (area.Left + margin, area.Right - margin - menu.Width);
        var (top, bottom) = (area.Top + margin, area.Bottom - margin - menu.Height);
        var x = point.X > right ? point.X - menu.Width : point.X;
        var y = point.Y > bottom ? point.Y - menu.Height : point.Y;
        // A menu larger than the screen starts at the top left.
        return new Point(Math.Max(left, Math.Min(x, right)), Math.Max(top, Math.Min(y, bottom)));
    }
}
