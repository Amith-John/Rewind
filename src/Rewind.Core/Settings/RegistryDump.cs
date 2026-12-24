using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Rewind.Core.Paths;
using Rewind.Core.Restore;

namespace Rewind.Core.Settings;

/// <param name="Data">The value's raw bytes in base64, so every kind comes back exactly.</param>
public record RegistryValueDump(string Name, RegistryValueKind Kind, string Data);
public record RegistryKeyDump(string Path, IReadOnlyList<RegistryValueDump> Values);

/// <summary>Saves registry keys to bytes and puts them back. Key paths look like "HKCU\Software\Valve".</summary>
public static class RegistryDump
{
    private const int FormatVersion = 1;
    private record DumpFile(int Version, IReadOnlyList<RegistryKeyDump> Keys);

    public static byte[] Capture(IEnumerable<string> keyPaths) => Capture(keyPaths, RegistryAccess.ThisPc);

    internal static byte[] Capture(IEnumerable<string> keyPaths, RegistryAccess registry)
    {
        var requested = keyPaths.Select(RegistryRules.Normalise).OfType<string>().ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var output = new DumpWriter();
        foreach (var path in requested)
        {
            try
            {
                registry.Walk(path, at => RegistryRules.CanCapture(at, requested) && seen.Add(at),
                    key => output.Add(key with { Values = [.. key.Values.Where(value => IsWorthSaving(key.Path, value))] }), _ => { });
            }
            catch (Exception e) when (RegistryAccess.IsRefusal(e)) { }
        }
        return output.Finish();
    }

    // A name with a null inside can't be written back, so saving it would only cause a failure later.
    private static bool IsWorthSaving(string path, RegistryValueDump value) =>
        RegistryRules.AllowsValue(path, value.Name) && !value.Name.Contains('\0');

    internal static byte[] ToBytes(IEnumerable<RegistryKeyDump> keys)
    {
        using var output = new DumpWriter();
        foreach (var key in keys) output.Add(key);
        return output.Finish();
    }

    /// <summary>Writes key by key, because everything at once can be tens of megabytes.</summary>
    private sealed class DumpWriter : IDisposable
    {
        private readonly MemoryStream _bytes = new();
        private readonly Utf8JsonWriter _json;

        public DumpWriter()
        {
            _json = new Utf8JsonWriter(_bytes, new JsonWriterOptions { Encoder = RegistryJson.Options.Encoder });
            _json.WriteStartObject();
            _json.WriteNumber(nameof(DumpFile.Version), FormatVersion);
            _json.WriteStartArray(nameof(DumpFile.Keys));
        }

        public void Add(RegistryKeyDump key)
        {
            JsonSerializer.Serialize(_json, key, RegistryJson.Options);
            if (_json.BytesPending > 65_536) _json.Flush();
        }

        public byte[] Finish()
        {
            _json.WriteEndArray();
            _json.WriteEndObject();
            _json.Flush();
            return _bytes.ToArray();
        }

        public void Dispose() => _json.Dispose();
    }

    /// <summary>Checks everything, so that nothing is written from a damaged backup.</summary>
    internal static IReadOnlyList<RegistryKeyDump> Parse(byte[] dump)
    {
        try
        {
            var file = JsonSerializer.Deserialize<DumpFile>(dump, RegistryJson.Options);
            if (file is null || file.Version != FormatVersion || !file.Keys.All(IsSound)) throw new InvalidDataException();
            return file.Keys;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("The saved settings in this backup are damaged.", e);
        }
    }

    internal static bool IsSound(RegistryKeyDump? key) =>
        key is not null && RegistryRules.Normalise(key.Path) == key.Path
        && key.Values.All(value => value is not null && System.Buffers.Text.Base64.IsValid(value.Data));

    /// <summary>Key paths inside a dump, no deeper than two levels below "HKCU\Software". Empty for a backup without settings.</summary>
    public static IReadOnlyList<string> ShallowKeys(byte[] dump)
    {
        if (dump.Length == 0) return [];
        const string software = RegistryRules.Software + @"\";
        return [.. Parse(dump)
            .Where(key => key.Path.StartsWith(software, StringComparison.OrdinalIgnoreCase))
            .Select(key => software + string.Join('\\', key.Path[software.Length..].Split('\\').Take(2)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            // Saved for the Windows preferences only. Offered as an app's settings, it would be refused later.
            .Where(path => RegistryRules.CanCapture(path, [path]))];
    }

    public static void Restore(byte[] dump, IEnumerable<string> keyPaths, PathTokens tokens, string oldProfile,
        UndoStore undo, RestoreReport report)
    {
        var saved = Parse(dump);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asked in keyPaths)
        {
            var path = RegistryRules.Normalise(asked);
            if (path is null || !RegistryRules.IsUserKey(path))
            {
                report.Failed.Add(new ReportLine(asked, "Only your own settings can be restored"));
                continue;
            }
            if (!done.Add(path)) continue;
            if (!RegistryRules.CanRestore(path, path))
            {
                report.Failed.Add(new ReportLine(asked, "Rewind doesn't change this part of Windows"));
                continue;
            }
            var keys = saved.Where(key => PathTokens.IsSameOrInside(key.Path, path) && RegistryRules.CanRestore(key.Path, path)).ToList();
            if (keys.Count == 0)
            {
                report.Kept.Add(new ReportLine(asked, "The backup has no settings for this"));
                continue;
            }
            var savedFirst = KeysToSaveFirst(path, keys).ToList();
            try
            {
                foreach (var key in savedFirst) undo.SaveRegistry(key);
            }
            catch (Exception)
            {
                report.Failed.Add(new ReportLine(asked, "Left as it was, because the current settings couldn't be saved first"));
                continue;
            }
            var complete = WriteAll(keys, undo.RegistryRoot, text => tokens.RewriteText(text, oldProfile));
            try { undo.RecordRegistryResult(savedFirst); }
            catch (Exception e) when (RegistryAccess.IsRefusal(e)) { } // Undo then falls back to putting everything back exactly.
            if (complete)
                report.Restored.Add(new ReportLine(asked, "Settings restored"));
            else
                report.Failed.Add(new ReportLine(asked, "Some of these settings couldn't be written"));
        }
    }

    /// <summary>Undo keeps only the direct values of a main key such as HKCU\Software, so the keys below it are saved one by one.</summary>
    private static IEnumerable<string> KeysToSaveFirst(string requested, IReadOnlyList<RegistryKeyDump> keys)
    {
        var first = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { requested };
        foreach (var key in keys)
        {
            for (var at = requested; RegistryRules.IsMainKey(at) && at.Length < key.Path.Length; first.Add(at))
            {
                var next = key.Path.IndexOf('\\', at.Length + 1);
                at = next < 0 ? key.Path : key.Path[..next];
            }
        }
        return first;
    }

    private static bool WriteAll(IEnumerable<RegistryKeyDump> keys, RegistryAccess registry, Func<string, string> rewrite)
    {
        var complete = true;
        foreach (var key in keys)
        {
            try
            {
                using var target = registry.Open(key.Path, write: true)!;
                var current = new Dictionary<string, RegistryValueDump>(StringComparer.OrdinalIgnoreCase);
                foreach (var value in registry.ReadValues(target)) current[value.Name] = value;
                foreach (var value in key.Values)
                {
                    if (!RegistryRules.AllowsValue(key.Path, value.Name) || value is { Name: RegistryAccess.LinkValue, Kind: RegistryAccess.LinkKind }) continue;
                    try
                    {
                        var existing = current.GetValueOrDefault(value.Name);
                        var wanted = Rewrite(value, rewrite);
                        if (IsPath(key.Path, value.Name)) wanted = MergePath(existing, wanted);
                        if (existing is null || existing.Kind != wanted.Kind || existing.Data != wanted.Data) registry.SetValue(target, wanted);
                    }
                    catch (Exception e) when (RegistryAccess.IsRefusal(e)) { complete = false; }
                }
            }
            catch (Exception e) when (RegistryAccess.IsRefusal(e)) { complete = false; }
        }
        return complete;
    }

    private static bool IsText(RegistryValueKind kind) =>
        kind is RegistryValueKind.String or RegistryValueKind.ExpandString or RegistryValueKind.MultiString;

    private static RegistryValueDump Rewrite(RegistryValueDump value, Func<string, string> rewrite)
    {
        if (!IsText(value.Kind) || TextOf(value) is not { } text) return value;
        // Nulls end and separate texts. Rewriting between them keeps their number, and so the exact shape.
        var changed = string.Join('\0', text.Split('\0').Select(rewrite));
        return changed == text ? value : value with { Data = DataOf(changed) };
    }

    private static bool IsPath(string key, string name) =>
        key.Equals(RegistryRules.Environment, StringComparison.OrdinalIgnoreCase) && name.Equals("Path", StringComparison.OrdinalIgnoreCase);

    private static RegistryValueDump MergePath(RegistryValueDump? current, RegistryValueDump fromBackup)
    {
        if (!IsSingleText(fromBackup)) throw new IOException("The saved Path isn't text.");
        if (current is null) return fromBackup;
        if (!IsSingleText(current)) throw new IOException("The current Path isn't text.");
        var before = FirstText(current);
        var merged = EnvironmentPath.Merge(before, FirstText(fromBackup));
        if (merged == before) return current;
        var kind = fromBackup.Kind == RegistryValueKind.ExpandString ? fromBackup.Kind : current.Kind;
        return current with { Kind = kind, Data = DataOf(merged + '\0') };
    }

    private static bool IsSingleText(RegistryValueDump value) =>
        value.Kind is RegistryValueKind.String or RegistryValueKind.ExpandString && TextOf(value) is not null;

    private static string FirstText(RegistryValueDump value) => TextOf(value)!.Split('\0')[0];

    // Copies the characters as they are. A text decoder would replace broken ones. Null when the bytes aren't whole characters.
    private static string? TextOf(RegistryValueDump value)
    {
        var bytes = Convert.FromBase64String(value.Data);
        return bytes.Length % 2 == 0 ? new string(MemoryMarshal.Cast<byte, char>(bytes)) : null;
    }

    private static string DataOf(string text) => Convert.ToBase64String(MemoryMarshal.AsBytes(text.AsSpan()));
}
