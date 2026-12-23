namespace Rewind.Core.Settings;

internal static class EnvironmentPath
{
    /// <summary>Keeps the current text as it is and adds the entries it lacks, so programs on this PC stay reachable.</summary>
    public static string Merge(string current, string fromBackup)
    {
        var known = Entries(current).Select(Comparable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = string.Join(';', Entries(fromBackup).Where(entry => known.Add(Comparable(entry))));
        if (added.Length == 0) return current;
        return current.Length == 0 || current.EndsWith(';') ? current + added : $"{current};{added}";
    }

    private static IEnumerable<string> Entries(string path) => path.Split(';').Where(entry => !string.IsNullOrWhiteSpace(entry));

    private static string Comparable(string entry) => entry.Trim().TrimEnd('\\');
}
