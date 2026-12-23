using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace Rewind.App.Theme;

/// <summary>A thin row between hairlines that names what follows: "01 / APPS" on the left, a quiet note on the right.</summary>
public sealed class SectionStrip : Control
{
    public static readonly DependencyProperty TitleProperty = Register(nameof(Title), "");
    public static readonly DependencyProperty NoteProperty = Register(nameof(Note), "");
    public static readonly DependencyProperty NumberProperty = Register(nameof(Number), "01");

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }
    public string Number { get => (string)GetValue(NumberProperty); set => SetValue(NumberProperty, value); }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static DependencyProperty Register(string name, string fallback) =>
        DependencyProperty.Register(name, typeof(string), typeof(SectionStrip), new PropertyMetadata(fallback));

    private sealed class Peer(SectionStrip owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => owner.Title;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    }
}

/// <summary>Numbers the section strips inside it in order, passing over the hidden ones.</summary>
public sealed class NumberedPanel : StackPanel
{
    protected override Size MeasureOverride(Size constraint)
    {
        var at = 0;
        Number(this, ref at);
        return base.MeasureOverride(constraint);
    }

    private static void Number(DependencyObject parent, ref int at)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { Visibility: not Visibility.Visible }) continue;
            if (child is SectionStrip strip) strip.Number = (++at).ToString("00");
            else Number(child, ref at);
        }
    }
}
