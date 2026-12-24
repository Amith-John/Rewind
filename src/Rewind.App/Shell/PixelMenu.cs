using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Rewind.App.Shell;

/// <summary>Opens Rewind's menus at a point of the screen. What they look like is in Styles.xaml.</summary>
internal static class PixelMenu
{
    private const double Margin = 8;

    /// <summary>Opens a menu at a point of the screen, in real pixels, inside the part without the taskbar.</summary>
    /// <param name="on">Something on the same screen, which gives the scaling.</param>
    public static void OpenAt(ContextMenu menu, FrameworkElement on, Point point)
    {
        (menu.PlacementTarget, menu.Placement) = (on, PlacementMode.Custom);
        menu.CustomPopupPlacementCallback = (size, _, _) =>
        {
            var corner = MenuPlacement.Beside(point, size, WorkArea(point), Margin * VisualTreeHelper.GetDpi(on).DpiScaleY);
            var origin = on.PointToScreen(new Point());
            return [new(new Point(corner.X - origin.X, corner.Y - origin.Y), PopupPrimaryAxis.None)];
        };
        menu.IsOpen = true;
    }

    /// <summary>Opens a menu that belongs to no window, such as the one by the clock.</summary>
    public static void OpenAlone(ContextMenu menu, Point point)
    {
        // Windows only closes a menu on a click elsewhere when its program is in front, so an unseen window carries it.
        // It also takes on the scaling of the screen it is put on.
        var carrier = new Window
        {
            Width = 1, Height = 1, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false,
            Topmost = true, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual, Title = "Rewind menu",
            Content = new Grid(),
        };
        var handle = new WindowInteropHelper(carrier).EnsureHandle();
        SetWindowPos(handle, 0, (int)point.X, (int)point.Y, 0, 0, 0x15);
        carrier.Show();
        SetWindowPos(handle, 0, (int)point.X, (int)point.Y, 0, 0, 0x15); // Again, now that the scaling is right.
        SetForegroundWindow(handle);

        menu.Closed += (_, _) => carrier.Dispatcher.BeginInvoke(carrier.Close, DispatcherPriority.Background);
        carrier.Deactivated += (_, _) => menu.IsOpen = false;
        OpenAt(menu, (FrameworkElement)carrier.Content, point);
    }

    private static Rect WorkArea(Point point)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfoW(MonitorFromPoint(new NativePoint { X = (int)point.X, Y = (int)point.Y }, 2), ref info);
        return new Rect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
    }

    private struct NativePoint { public int X, Y; }
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    private struct MonitorInfo { public int Size; public NativeRect Whole, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(NativePoint point, uint otherwise);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint how);
}
