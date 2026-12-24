using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Rewind.App.Shell;

/// <summary>Rewind's own menu on a title bar, in place of Windows' grey one. Alt+Space still opens that one, for Move and Size.</summary>
internal static class TitleMenu
{
    private const int RightDown = 0xA4, RightUp = 0xA5, OnCaption = 2, OnSystemIcon = 3;

    public static void Attach(Window window) => window.SourceInitialized += (_, _) =>
    {
        // A Windows subclass, not an HwndSource hook: it hears messages before WindowChrome, which would open Windows' menu.
        SubclassProc hear = (handle, message, where, at, _, _) =>
        {
            if (message is not (RightDown or RightUp) || where is not (OnCaption or OnSystemIcon)) return DefSubclassProc(handle, message, where, at);
            // The press is swallowed too: left to itself, Windows waits there for the release and opens its own menu.
            if (message == RightUp)
            {
                var point = new Point((short)at, (short)(at >> 16));
                window.Dispatcher.BeginInvoke(() => PixelMenu.OpenAt(Make(window), (FrameworkElement)window.Content, point));
            }
            return 0;
        };
        var own = new WindowInteropHelper(window).Handle;
        SetWindowSubclass(own, hear, 1, 0);
        // Holding on to it here also keeps it alive for as long as Windows may call it.
        window.Closed += (_, _) => RemoveWindowSubclass(own, hear, 1);
    };

    /// <summary>A window that cannot change size can only be closed.</summary>
    public static ContextMenu Make(Window window)
    {
        var menu = new ContextMenu();
        if (window.ResizeMode != ResizeMode.NoResize)
        {
            menu.Items.Add(Item("Restore", () => window.WindowState = WindowState.Normal, window.WindowState != WindowState.Normal));
            menu.Items.Add(Item("Minimise", () => window.WindowState = WindowState.Minimized));
            menu.Items.Add(Item("Maximise", () => window.WindowState = WindowState.Maximized, window.WindowState != WindowState.Maximized));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Item("Close", window.Close));
        return menu;
    }

    private static MenuItem Item(string words, Action run, bool enabled = true)
    {
        var item = new MenuItem { Header = words, IsEnabled = enabled };
        item.Click += (_, _) => item.Dispatcher.BeginInvoke(run); // After the menu has gone.
        return item;
    }

    private delegate nint SubclassProc(nint window, int message, nint where, nint at, nuint id, nuint data);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint window, SubclassProc hear, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint window, SubclassProc hear, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, int message, nint where, nint at);
}
