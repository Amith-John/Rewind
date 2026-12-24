using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rewind.Core.Paths;

namespace Rewind.Core.Settings;

/// <summary>Keeps one numbered file per registry key, holding the key exactly as it was before the first change.</summary>
internal sealed partial class RegistryUndo(string folder, RegistryAccess registry)
{
    /// <param name="Unreadable">Subkeys that couldn't be read. Undo leaves them alone, because it can't tell what they held.</param>
    private record SavedKey(string Path, bool Existed, IReadOnlyList<string> Unreadable, IReadOnlyList<RegistryKeyDump> Keys);

    [GeneratedRegex(@"^registry-(\d{6,9})-([0-9A-F]{64})\.json$")]
    private static partial Regex FileName();

    public void Save(string keyPath)
    {
        var path = RegistryRules.Normalise(keyPath);
        if (path is null || !RegistryRules.IsUserKey(path)) throw new ArgumentException("Only your own settings can be changed.", nameof(keyPath));

        var name = NameFor(path);
        var files = SavedFiles();
        if (files.Any(file => file.Name == name)) return;

        var number = files.Count == 0 ? 1 : files[0].Number + 1;
        Write(Read(path), Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"registry-{number:D6}-{name}.json")));
    }

    /// <summary>Remembers how the restore left a key.</summary>
    public void SaveAfter(string keyPath)
    {
        var path = RegistryRules.Normalise(keyPath);
        if (path is not null && RegistryRules.IsUserKey(path)) Write(Read(path), AfterFile(path));
    }

    private string AfterFile(string path) => Path.Combine(folder, $"registry-after-{NameFor(path)}.json");

    private static string NameFor(string path) => Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(path.ToUpperInvariant())));

    private SavedKey Read(string path)
    {
        var keys = new List<RegistryKeyDump>();
        var unreadable = new List<string>();
        // Everything below a main key would be half of Windows, and putting that back days later would do harm.
        var onlyValues = RegistryRules.IsMainKey(path);
        var existed = registry.Walk(path, at => !onlyValues || at == path, keys.Add, unreadable.Add);
        return new SavedKey(path, existed, unreadable, keys);
    }

    private void Write(SavedKey saved, string target)
    {
        Directory.CreateDirectory(folder);
        using (var file = new FileStream(target + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, saved, RegistryJson.Options);
            file.Flush(flushToDisk: true);
        }
        File.Move(target + ".tmp", target, overwrite: true);
        // Once more under the final name, so the renaming has reached the disk too before anything changes.
        using var renamed = File.OpenHandle(target, FileMode.Open, FileAccess.Write);
        RandomAccess.FlushToDisk(renamed);
    }

    /// <summary>Newest first.</summary>
    private List<(int Number, string Name, string File)> SavedFiles()
    {
        if (!Directory.Exists(folder)) return [];
        return [.. Directory.EnumerateFiles(folder, "registry-*")
            .Select(file => (File: file, Match: FileName().Match(Path.GetFileName(file))))
            .Where(item => item.Match.Success)
            .Select(item => (int.Parse(item.Match.Groups[1].Value, CultureInfo.InvariantCulture), item.Match.Groups[2].Value, item.File))
            .OrderByDescending(item => item.Item1)];
    }

    /// <summary>Puts every saved key back. The files stay, so an undo that was cut short can simply run again.</summary>
    public void PutBackAll()
    {
        var problems = new List<(string Where, Exception Why)>();
        foreach (var (_, _, file) in SavedFiles())
        {
            try
            {
                var saved = Load(file);
                void Failed(string where, Exception why) => problems.Add((where, why));
                if (File.Exists(AfterFile(saved.Path))) PutBackOwnChanges(saved, Load(AfterFile(saved.Path)), Failed);
                else PutBack(saved, Failed);
            }
            catch (Exception e) when (RegistryAccess.IsRefusal(e) || e is InvalidDataException) { problems.Add((Path.GetFileName(file), e)); }
        }
        if (problems.Count == 0) return;
        var names = problems.Select(problem => problem.Where).Distinct().ToList();
        throw new IOException($"Some settings couldn't be put back: {string.Join(", ", names.Take(3))}{(names.Count > 3 ? $" and {names.Count - 3} more" : "")}",
            new AggregateException(problems.Select(problem => problem.Why)));
    }

    private static SavedKey Load(string file)
    {
        SavedKey? saved;
        try { saved = JsonSerializer.Deserialize<SavedKey>(File.ReadAllBytes(file), RegistryJson.Options); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { throw new InvalidDataException("A saved copy of the settings is damaged.", e); }
        if (saved is null || RegistryRules.Normalise(saved.Path) != saved.Path || !RegistryRules.IsUserKey(saved.Path)
            || saved.Existed != saved.Keys.Any(key => key.Path == saved.Path)
            || !saved.Keys.All(key => RegistryDump.IsSound(key) && PathTokens.IsSameOrInside(key.Path, saved.Path)))
            throw new InvalidDataException("A saved copy of the settings is damaged.");
        return saved;
    }

    /// <summary>Reverts only what still holds what the restore wrote. Anything changed since, by the user or an app, stays.</summary>
    private void PutBackOwnChanges(SavedKey before, SavedKey after, Action<string, Exception> failed)
    {
        static Dictionary<string, Dictionary<string, RegistryValueDump>> ByName(SavedKey state) => state.Keys.ToDictionary(key => key.Path,
            key => key.Values.ToDictionary(value => value.Name, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        static bool Same(RegistryValueDump? a, RegistryValueDump? b) => a?.Kind == b?.Kind && a?.Data == b?.Data;

        var (old, written) = (ByName(before), ByName(after));
        // Deepest first, so keys the restore added are empty by the time they are looked at.
        foreach (var path in written.Keys.OrderByDescending(path => path.Length))
        {
            var wasThere = old.TryGetValue(path, out var oldValues);
            oldValues ??= [];
            var names = written[path].Keys.Union(oldValues.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(name => !Same(oldValues.GetValueOrDefault(name), written[path].GetValueOrDefault(name))).ToList();
            try
            {
                using (var exists = registry.Open(path)) if (exists is null) continue;
                using (var key = registry.Open(path, write: true)!)
                {
                    var now = new Dictionary<string, RegistryValueDump>(StringComparer.OrdinalIgnoreCase);
                    foreach (var value in registry.ReadValues(key)) now[value.Name] = value;
                    foreach (var name in names.Where(name => Same(now.GetValueOrDefault(name), written[path].GetValueOrDefault(name))))
                    {
                        if (oldValues.TryGetValue(name, out var value)) registry.SetValue(key, value);
                        else registry.DeleteValue(key, name);
                    }
                    if (wasThere || RegistryRules.IsMainKey(path) || registry.ReadValues(key).Count > 0 || registry.SubkeyNames(key).Count > 0) continue;
                }
                registry.DeleteTree(path, failed);
            }
            catch (Exception e) when (RegistryAccess.IsRefusal(e)) { failed(path, e); }
        }
    }

    private void PutBack(SavedKey saved, Action<string, Exception> failed)
    {
        var isMain = RegistryRules.IsMainKey(saved.Path);
        if (!saved.Existed)
        {
            if (!isMain) registry.DeleteTree(saved.Path, failed);
            else if (registry.Open(saved.Path) is { } key)
            {
                key.Dispose();
                PutValuesBack(new RegistryKeyDump(saved.Path, []), failed);
            }
            return;
        }

        var known = saved.Keys.Select(key => key.Path).Concat(saved.Unreadable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in saved.Keys)
        {
            try
            {
                PutValuesBack(key, failed);
                if (isMain) continue;
                using var current = registry.Open(key.Path);
                if (current is null) continue;
                foreach (var added in registry.SubkeyNames(current).Select(name => $@"{key.Path}\{name}").Where(path => !known.Contains(path)))
                    registry.DeleteTree(added, failed);
            }
            catch (Exception e) when (RegistryAccess.IsRefusal(e)) { failed(key.Path, e); }
        }
    }

    private void PutValuesBack(RegistryKeyDump saved, Action<string, Exception> failed)
    {
        using var key = registry.Open(saved.Path, write: true)!;
        var added = new Dictionary<string, RegistryValueDump>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in registry.ReadValues(key)) added[value.Name] = value;
        foreach (var value in saved.Values)
        {
            // Unchanged values are left alone: Windows blocks writing some of them, which would look like a failure.
            if (added.Remove(value.Name, out var current) && current.Kind == value.Kind && current.Data == value.Data) continue;
            Try(() => registry.SetValue(key, value));
        }
        foreach (var name in added.Keys) Try(() => registry.DeleteValue(key, name));

        void Try(Action change)
        {
            try { change(); }
            catch (Exception e) when (RegistryAccess.IsRefusal(e)) { failed(saved.Path, e); }
        }
    }
}
