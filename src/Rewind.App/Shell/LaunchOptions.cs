using System.Globalization;
using System.Windows;
using Rewind.Core.Storage;

namespace Rewind.App.Shell;

/// <summary>The command line, used to try the window out and to check what it looks like.</summary>
internal sealed record LaunchOptions(bool Demo, string? Page, string? Screenshot, string? Theme, Size? Size, double Scale,
    bool Busy, bool Interrupted, string? File)
{
    public static LaunchOptions Parse(string[] args)
    {
        string? Value(string name)
        {
            var at = Array.IndexOf(args, name);
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        }

        Size? size = Value("--size")?.Split('x') is [var w, var h]
            && double.TryParse(w, CultureInfo.InvariantCulture, out var width)
            && double.TryParse(h, CultureInfo.InvariantCulture, out var height) ? new Size(width, height) : null;
        var scale = double.TryParse(Value("--scale"), CultureInfo.InvariantCulture, out var s) ? s : 1;
        var page = Value("--page")?.ToLowerInvariant();
        var screenshot = Value("--screenshot");
        return new LaunchOptions(args.Contains("--demo") || page is not null || screenshot is not null, page, screenshot,
            Value("--theme")?.ToLowerInvariant(), size, scale, args.Contains("--busy"), args.Contains("--interrupted"),
            args.FirstOrDefault() is { } first && first.EndsWith(ArchiveFile.Extension, StringComparison.OrdinalIgnoreCase) ? first : null);
    }
}
