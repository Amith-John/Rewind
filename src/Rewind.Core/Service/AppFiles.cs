namespace Rewind.Core.Service;

/// <summary>The files that make up Rewind. They always go together, and they are never unpacked to a temporary folder:
/// Rewind runs as administrator, and there any other program could swap them.</summary>
public static class AppFiles
{
    public const string Exe = "Rewind.exe";

    /// <summary>The parts of Windows' drawing system that .NET brings along. Only these are copied, not whatever else lies beside the program.</summary>
    public static IReadOnlyList<string> Beside { get; } =
        ["D3DCompiler_47_cor3.dll", "PenImc_cor3.dll", "PresentationNative_cor3.dll", "vcruntime140_cor3.dll", "wpfgfx_cor3.dll"];

    /// <summary>A program that brings .NET along is far larger than this. A developer's build is small and finds these files elsewhere.</summary>
    private const long Whole = 50_000_000;

    /// <summary>Files that should be beside the program but aren't. Without them a copy wouldn't start.</summary>
    public static IReadOnlyList<string> Missing(string exe) => new FileInfo(exe) is not { Exists: true, Length: >= Whole } ? []
        : [.. Beside.Where(name => !File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exe))!, name)))];

    /// <summary>Copies the program into a folder. Either all files are replaced or none.</summary>
    /// <param name="isTrusted">Whether an existing file can be kept. Null keeps any that looks the same.</param>
    /// <returns>False when nothing was copied: the older files are in use, or the new ones aren't complete.</returns>
    public static bool CopyTo(string exe, string folder, Func<string, bool>? isTrusted = null)
    {
        var from = Path.GetDirectoryName(Path.GetFullPath(exe))!;
        if (string.Equals(from, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase)) return true;
        // Half a set would replace a copy that works by one that doesn't.
        if (Missing(exe).Count > 0) return false;
        Directory.CreateDirectory(folder);
        ClearOld(folder);
        // The program itself comes last, so its new version never stands beside older parts for longer than it takes to rename one file.
        var files = Beside.Select(name => (Source: Path.Combine(from, name), Target: Path.Combine(folder, name))).Where(file => File.Exists(file.Source))
            .Append((Source: exe, Target: Path.Combine(folder, Exe)))
            .Where(file => !IsSame(file.Source, file.Target) || isTrusted?.Invoke(file.Target) == false).ToList();
        if (files.Count == 0) return true;

        var mark = Guid.NewGuid().ToString("N");
        string Fresh(string target) => $"{target}.{mark}.new";
        string Old(string target) => $"{target}.{mark}.old";
        var swapped = new List<string>();
        try
        {
            foreach (var (source, target) in files) File.Copy(source, Fresh(target));
            foreach (var (_, target) in files)
            {
                // A running program can't be overwritten, but it can be renamed.
                if (File.Exists(target)) File.Move(target, Old(target));
                swapped.Add(target);
                File.Move(Fresh(target), target);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            foreach (var target in swapped)
            {
                // Without an older one there was nothing here before.
                if (File.Exists(target)) File.Delete(target);
                if (File.Exists(Old(target))) File.Move(Old(target), target);
            }
            foreach (var (_, target) in files) TryDelete(Fresh(target));
            if (e is IOException && File.Exists(Path.Combine(folder, Exe))) return false;
            throw;
        }
        ClearOld(folder);
        return true;
    }

    /// <summary>Whether two copies are of the same build, judged by size and date.</summary>
    public static bool IsSame(string source, string target)
    {
        var (from, to) = (new FileInfo(source), new FileInfo(target));
        return to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc;
    }

    /// <summary>Older files that were still in use the last time.</summary>
    private static void ClearOld(string folder)
    {
        foreach (var name in Beside.Append(Exe))
            foreach (var file in Directory.EnumerateFiles(folder, name + ".*").Where(file => file.EndsWith(".old", StringComparison.OrdinalIgnoreCase)).ToList()) TryDelete(file);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
