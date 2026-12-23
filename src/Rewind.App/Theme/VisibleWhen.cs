using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Rewind.App.Theme;

/// <summary>Shows something when the value is true, or is text, or is any object. Invert flips it.</summary>
public sealed class VisibleWhen : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var on = value switch { bool flag => flag, string text => text.Length > 0, null => false, _ => true };
        return on != Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
