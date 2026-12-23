using System.Globalization;
using System.Windows.Data;

namespace Rewind.App.Theme;

/// <summary>Shows text in capitals. Only what is drawn changes; names read aloud stay as written.</summary>
public sealed class Caps : IValueConverter
{
    // Not letter-spaced: in a monospace font even the thinnest space takes a whole column.
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text ? text.ToUpper(culture) : value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Turns a position counted from nought into "01", "02" and so on.</summary>
public sealed class Ordinal : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int at ? (at + 1).ToString("00", CultureInfo.InvariantCulture) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
