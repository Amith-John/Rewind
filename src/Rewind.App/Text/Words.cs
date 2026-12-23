using System.Globalization;

namespace Rewind.App.Text;

/// <summary>Numbers, dates and counts in the person's regional format.</summary>
public static class Words
{
    private static readonly string[] Units = ["bytes", "KB", "MB", "GB", "TB"];

    /// <summary>"Today 14:05", "Yesterday 09:30", "22 Dec 14:05", with the year when it isn't this year.</summary>
    public static string DateLabel(DateTime local, DateTime nowLocal, CultureInfo culture)
    {
        var format = culture.DateTimeFormat;
        var time = local.ToString(format.ShortTimePattern, culture);
        if (local.Date == nowLocal.Date) return $"Today {time}";
        if (local.Date == nowLocal.Date.AddDays(-1)) return $"Yesterday {time}";
        var day = local.ToString(format.MonthDayPattern.Replace("MMMM", "MMM"), culture);
        return local.Year == nowLocal.Year ? $"{day} {time}" : $"{day} {local.Year} {time}";
    }

    public static string Ago(DateTime local, DateTime nowLocal)
    {
        var days = (nowLocal.Date - local.Date).Days;
        return days switch
        {
            <= 0 => "earlier today",
            1 => "a day ago",
            < 14 => $"{days} days ago",
            < 61 => $"{days / 7} weeks ago",
            < 730 => $"{days / 30} months ago",
            _ => $"{days / 365} years ago",
        };
    }

    public static string Size(long bytes, CultureInfo culture)
    {
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value.ToString(value < 10 ? "0.#" : "#,0", culture)} {Units[unit]}";
    }

    /// <summary>Gigabytes, rounded up so freeing that much is always enough.</summary>
    public static string Gigabytes(long bytes, CultureInfo culture) =>
        (Math.Ceiling(bytes / (double)(1L << 30) * 10) / 10).ToString("#,0.0", culture) + " GB";

    public static string Count(int count, string one, string many, CultureInfo culture) =>
        $"{count.ToString("N0", culture)} {(count == 1 ? one : many)}";

    public static string SkippedSummary(int count) =>
        Count(count, "file couldn't be backed up", "files couldn't be backed up", CultureInfo.CurrentCulture);
}
