using System.Windows;
using System.Windows.Controls;

namespace Rewind.App.Shell;

/// <summary>The menu of the icon near the clock.</summary>
internal sealed class TrayMenu(Action open, Action backUp, Action stop, Action quit)
{
    private ContextMenu? _menu;
    private MenuItem? _backUp, _stop;
    private bool _busy;

    /// <summary>True while a backup runs. A menu that is already open follows along.</summary>
    public bool Busy
    {
        get => _busy;
        set
        {
            _busy = value;
            Follow();
        }
    }

    /// <summary>A new menu each time, so nothing is left highlighted from before.</summary>
    public ContextMenu Make()
    {
        var menu = new ContextMenu { Tag = "Rewind" };
        menu.Items.Add(Item("Open Rewind", open));
        menu.Items.Add(_backUp = Item("Back up now", backUp));
        menu.Items.Add(_stop = Item("Stop this backup", stop));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Quit until next sign-in", quit));
        Follow();
        return menu;
    }

    /// <param name="point">Where the pointer is, in real pixels of the screen.</param>
    public ContextMenu Open(Point point)
    {
        Close();
        _menu = Make();
        PixelMenu.OpenAlone(_menu, point);
        return _menu;
    }

    public void Close()
    {
        if (_menu is not null) _menu.IsOpen = false;
    }

    private void Follow()
    {
        if (_backUp is null || _stop is null) return;
        _backUp.IsEnabled = !_busy;
        _stop.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private static MenuItem Item(string words, Action run)
    {
        var item = new MenuItem { Header = words };
        item.Click += (_, _) => item.Dispatcher.BeginInvoke(run); // After the menu has gone.
        return item;
    }
}
