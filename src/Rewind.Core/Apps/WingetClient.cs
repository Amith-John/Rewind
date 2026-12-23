using System.Text;

namespace Rewind.Core.Apps;

/// <summary>One row of "winget list". Source is "winget", "msstore" or null.</summary>
public record WingetRow(string Name, string Id, string? Version, string? Source);

public sealed class WingetClient(IProcessRunner runner, string? exe = "winget")
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    /// <summary>Full path to winget, or null when it isn't on this PC.</summary>
    public string? Exe { get; } = exe;

    private ProcessResult Run(IReadOnlyList<string> args)
    {
        if (Exe is null) return new ProcessResult(-1, "");
        using var limit = new CancellationTokenSource(Patience);
        try { return runner.Run(Exe, args, limit.Token); }
        catch (OperationCanceledException) { return new ProcessResult(-1, ""); }
    }

    /// <summary>Null when winget is missing.</summary>
    public string? Version()
    {
        var result = Run(["--version"]);
        return result.ExitCode == 0 ? result.Output.Trim() : null;
    }

    /// <summary>Empty when winget is missing or fails.</summary>
    /// <param name="acceptTerms">Only true after the user agreed to the source terms.</param>
    public IReadOnlyList<WingetRow> List(bool acceptTerms = false)
    {
        List<string> args = ["list", "--disable-interactivity"];
        if (acceptTerms) args.Add("--accept-source-agreements");
        var result = Run(args);
        return result.ExitCode == 0 ? Parse(result.Output) : [];
    }

    private static List<WingetRow> Parse(string output)
    {
        // The progress spinner redraws itself with bare carriage returns, so only the last redraw of a line counts
        var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).Select(line => line[(line.LastIndexOf('\r') + 1)..]).ToArray();
        var dashes = Array.FindIndex(lines, line => line.Length > 0 && line.All(c => c == '-'));
        var rows = new List<WingetRow>();
        if (dashes < 1) return rows;

        // Columns are found by position, because winget translates the header words
        var starts = ColumnStarts(lines[dashes - 1]);
        if (starts.Count < 3) return rows;

        foreach (var line in lines.Skip(dashes + 1))
        {
            if (string.IsNullOrWhiteSpace(line)) break;
            var cells = Slice(line, starts);
            // Footer sentences run across the column borders; real rows never do
            if (cells is null || cells[1].Length == 0) continue;
            var source = starts.Count > 3 ? cells[^1] : "";
            rows.Add(new(cells[0], cells[1],
                cells[2] is "" or "Unknown" ? null : cells[2],
                source is "winget" or "msstore" ? source : null));
        }
        return rows;
    }

    private static List<int> ColumnStarts(string header)
    {
        var starts = new List<int>();
        var column = 0;
        var afterSpace = true;
        foreach (var rune in header.EnumerateRunes())
        {
            var space = Rune.IsWhiteSpace(rune);
            if (!space && afterSpace) starts.Add(column);
            afterSpace = space;
            column += Width(rune);
        }
        return starts;
    }

    /// <summary>Cuts a row at the given display columns. Null if text crosses a border.</summary>
    private static string[]? Slice(string line, List<int> starts)
    {
        var cells = new StringBuilder[starts.Count];
        for (var i = 0; i < cells.Length; i++) cells[i] = new();

        var column = 0;
        var cell = 0;
        var previousWasSpace = true;
        foreach (var rune in line.EnumerateRunes())
        {
            while (cell + 1 < starts.Count && column >= starts[cell + 1])
            {
                // Only the first three borders matter; Available and Source can be narrower than their text
                if (!previousWasSpace && cell < 2) return null;
                cell++;
            }
            cells[cell].Append(rune.ToString());
            previousWasSpace = Rune.IsWhiteSpace(rune);
            column += Width(rune);
        }
        return [.. cells.Select(c => c.ToString().Trim())];
    }

    /// <summary>How many console columns a character takes: CJK and emoji take two.</summary>
    private static int Width(Rune rune)
    {
        var c = rune.Value;
        if (Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.Format) return 0;
        return c is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x33FF
            or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xA000 and <= 0xA4CF
            or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE4F
            or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F64F
            or >= 0x1F900 and <= 0x1F9FF or >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    }
}
