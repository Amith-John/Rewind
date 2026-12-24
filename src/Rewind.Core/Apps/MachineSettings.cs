using System.Text.Json;
using Microsoft.Win32;
using Rewind.Core.Paths;
using Rewind.Core.Storage;

namespace Rewind.Core.Apps;

/// <summary>
/// The settings a whole-app copy needs for all users: registry entries and environment variables that point at the app.
/// Putting them back only ever adds what is missing; nothing that is already on the PC is changed.
/// </summary>
/// <param name="software">HKLM\SOFTWARE. Tests pass a throwaway key.</param>
public sealed class MachineSettings(Func<bool, RegistryKey> software, Func<IReadOnlyDictionary<string, string>> readVariables, Action<string, string?> setVariable)
{
    private const string Added = "machine-added.json";

    private static readonly string[] NotAnApps = ["Microsoft", "Classes", "Policies", "WOW6432Node", "Clients", "RegisteredApplications", "Windows", "ODBC", "OEM", "Khronos", "OpenSSH", "Mozilla", "Google", "Chromium"];
    private static readonly string[] NotFileTypes =
        ["CLSID", "TypeLib", "Applications", "SystemFileAssociations", "Interface", "AppID", "Installer", "Extensions", "Local Settings", "ActivatableClasses", "PackagedCom", "WOW6432Node", "Record", "*", "Directory", "Folder", "Drive", "AllFilesystemObjects", "exefile", "lnkfile", "batfile", "cmdfile", "comfile"];
    /// <summary>Below these, every entry belongs to a program of its own.</summary>
    private static readonly string[] Groups = ["CLSID", "TypeLib", "AppID", "Applications", "SystemFileAssociations"];
    private static readonly string[] Runnable =
        [".exe", ".com", ".bat", ".cmd", ".lnk", ".msi", ".msp", ".reg", ".scr", ".ps1", ".dll", ".sys", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".hta", ".cpl", ".url", ".pif", ".inf"];
    // These decide what other programs load or run.
    private static readonly string[] Dangerous =
        ["Path", "PATHEXT", "ComSpec", "windir", "SystemRoot", "SystemDrive", "TEMP", "TMP", "PSModulePath", "OS", "DriverData", "__COMPAT_LAYER"];
    private static readonly string[] DangerousStarts = ["COR_", "CORECLR_", "DOTNET_", "COMPlus_", "JAVA", "JDK_", "_JAVA", "NODE_", "PYTHON", "OPENSSL_", "VK_", "QT_", "GIT_", "PERL", "RUBY", "LD_", "__", "PROCESSOR_", "NUMBER_OF_"];

    public static MachineSettings ThisPc { get; } = new(
        write =>
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            return machine.OpenSubKey("SOFTWARE", write)!;
        },
        () => Environment.GetEnvironmentVariables(EnvironmentVariableTarget.Machine).Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(item => (string)item.Key, item => (string?)item.Value ?? "", StringComparer.OrdinalIgnoreCase),
        (name, value) => Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.Machine));

    public static string? FirstWord(string name) => name.Split([' ', '-', '_', ',', '.', '('], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    public AppCopy Capture(string appName, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        var variables = readVariables().Where(item => MayHold(item.Key, item.Value, folder, appName))
            .ToDictionary(item => item.Key, item => item.Value);
        var keys = new List<MachineKey>();
        using var root = software(false);
        foreach (var name in Names(root).Where(name => !NotAnApps.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            // A maker's key can hold several programs. Take all of it only when it carries this app's own name.
            if (SameMaker(name, appName, folder)) AddIfMentions(root, name, folder, keys);
            else
            {
                using var maker = Open(root, name);
                foreach (var product in maker is null ? [] : Names(maker)) AddIfMentions(root, $@"{name}\{product}", folder, keys);
            }
        }

        using var classes = root.OpenSubKey("Classes");
        if (classes is not null)
        {
            var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = Names(classes).ToList();
            foreach (var name in names.Where(name => name[0] != '.' && !NotFileTypes.Contains(name, StringComparer.OrdinalIgnoreCase)))
                if (AddIfMentions(root, $@"Classes\{name}", folder, keys)) types.Add(name);
            foreach (var group in Groups)
            {
                using var ids = classes.OpenSubKey(group);
                if (ids is null) continue;
                foreach (var id in Names(ids)) AddIfMentions(root, $@"Classes\{group}\{id}", folder, keys);
            }
            foreach (var extension in names.Where(IsFileExtension))
            {
                using var key = Open(classes, extension);
                if (key?.GetValue(null) is string type && types.Contains(type))
                    keys.Add(new MachineKey($@"Classes\{extension}", [new MachineValue("", RegistryValueKind.String, type)]));
            }
        }
        return new AppCopy(folder, variables, keys);
    }

    /// <summary>Adds what is missing. What was added is written to <paramref name="undoFolder"/> first, so it can be removed again.</summary>
    /// <returns>False when something couldn't be written.</returns>
    public bool Restore(AppCopy copy, string appName, string undoFolder)
    {
        var added = Load(undoFolder);
        var complete = true;
        using var root = software(true);
        var alreadyOurs = added.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tops = TopKeys(copy.Keys).Where(top => IsAllowed(top, copy) && (!IsWholeEntry(top) || alreadyOurs.Contains(top) || !Exists(root, top))).ToList();
        var toAdd = new List<MachineKey>();
        foreach (var key in copy.Keys.Where(key => tops.Any(top => PathTokens.IsSameOrInside(key.Path, top))).OrderBy(key => key.Path.Length))
        {
            try
            {
                using var existing = root.OpenSubKey(key.Path);
                var missing = key.Values.Where(value => existing?.GetValue(value.Name) is null).ToList();
                if (existing is not null && missing.Count == 0) continue;
                added.Keys.AddRange(MissingParents(root, key.Path));
                added.Values.Add(new MachineKey(key.Path, missing));
                toAdd.Add(new MachineKey(key.Path, missing));
            }
            catch (Exception e) when (IsRefusal(e)) { complete = false; }
        }
        // Written down before anything changes, and in one go, because there can be thousands.
        if (toAdd.Count > 0) Save(undoFolder, added);
        foreach (var key in toAdd)
        {
            try
            {
                using var target = root.CreateSubKey(key.Path);
                foreach (var value in key.Values) target.SetValue(value.Name, ToObject(value), value.Kind);
            }
            catch (Exception e) when (IsRefusal(e)) { complete = false; }
        }

        var present = readVariables();
        foreach (var (name, value) in copy.Variables)
        {
            if (present.ContainsKey(name) || !MayHold(name, value, copy.Folder, appName)) continue;
            added.Variables[name] = value;
            Save(undoFolder, added);
            try { setVariable(name, value); }
            catch (Exception e) when (IsRefusal(e)) { complete = false; }
        }
        return complete;
    }

    /// <summary>Removes what a restore added, as long as it is still the same.</summary>
    public void Undo(string undoFolder)
    {
        var added = Load(undoFolder);
        if (added.Keys.Count + added.Values.Count + added.Variables.Count == 0) return;
        var failed = new List<string>();
        var present = readVariables();
        foreach (var (name, value) in added.Variables)
            if (present.TryGetValue(name, out var now) && now == value) Try(name, () => setVariable(name, null));

        using var root = software(true);
        foreach (var (path, values) in added.Values)
        {
            Try(path, () =>
            {
                List<string> ours;
                using (var key = root.OpenSubKey(path))
                {
                    if (key is null) return;
                    ours = [.. values.Where(value => key.GetValue(value.Name) is not null && Describe(key, value.Name).Data == value.Data).Select(value => value.Name)];
                }
                if (ours.Count == 0) return;
                using var writable = root.OpenSubKey(path, writable: true)!;
                foreach (var name in ours) writable.DeleteValue(name, throwOnMissingValue: false);
            });
        }
        foreach (var path in added.Keys.OrderByDescending(path => path.Length))
        {
            Try(path, () =>
            {
                using (var key = root.OpenSubKey(path)) if (key is null || key.ValueCount > 0 || key.SubKeyCount > 0) return;
                root.DeleteSubKey(path, throwOnMissingSubKey: false);
            });
        }
        if (failed.Count > 0) throw new IOException($"Some settings of a copied app couldn't be removed: {string.Join(", ", failed.Take(3))}{(failed.Count > 3 ? $" and {failed.Count - 3} more" : "")}");

        void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception e) when (IsRefusal(e)) { failed.Add(what); }
        }
    }

    /// <summary>The same copy for a PC where the user folder has another name.</summary>
    public static AppCopy Move(AppCopy copy, Func<string, string> rewrite) => copy with
    {
        Variables = copy.Variables.ToDictionary(item => item.Key, item => rewrite(item.Value)),
        Keys = [.. copy.Keys.Select(key => key with { Values = [.. key.Values.Select(value => value.Kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => value with { Data = rewrite(value.Data) },
            RegistryValueKind.MultiString => value with { Data = JsonSerializer.Serialize(JsonSerializer.Deserialize<string[]>(value.Data)!.Select(rewrite)) },
            _ => value,
        })] })],
    };

    private static bool SameMaker(string key, string appName, string folder) =>
        FirstWord(key) is { Length: >= 3 } word && new[] { appName, Path.GetFileName(folder) }.Any(name => word.Equals(FirstWord(name), StringComparison.OrdinalIgnoreCase));

    private static bool IsFileExtension(string name) => name.Length > 1 && name[0] == '.' && !Runnable.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Entries that are one thing. If the PC has one already, adding to it could change how it works.</summary>
    private static bool IsWholeEntry(string top) => top.StartsWith(@"Classes\", StringComparison.OrdinalIgnoreCase) && top[8] != '.';

    private static bool Exists(RegistryKey root, string path)
    {
        using var key = Open(root, path);
        return key is not null;
    }

    private static bool MayHold(string name, string value, string folder, string appName) =>
        !Dangerous.Contains(name, StringComparer.OrdinalIgnoreCase)
        && !DangerousStarts.Any(start => name.StartsWith(start, StringComparison.OrdinalIgnoreCase))
        && (PathTokens.IsSameOrInside(value.Trim('"').Replace('/', '\\'), folder) || (FirstWord(appName) is { Length: >= 3 } word && value.Equals(word, StringComparison.OrdinalIgnoreCase)));

    // The backup drive could have been changed by someone, so the same limits apply again when putting things back.
    private static bool IsAllowed(string top, AppCopy copy)
    {
        var parts = top.Split('\\');
        if (parts.Any(part => part.Length == 0)) return false;
        bool mentions = copy.Keys.Any(key => PathTokens.IsSameOrInside(key.Path, top) && key.Values.Any(value => Mentions(TextOf(value), copy.Folder)));
        if (!parts[0].Equals("Classes", StringComparison.OrdinalIgnoreCase))
            return parts.Length == 1 && mentions && !NotAnApps.Contains(parts[0], StringComparer.OrdinalIgnoreCase);
        if (parts.Length == 2 && parts[1][0] == '.')
        {
            // A file extension may only be pointed at a file type that comes back with the app.
            return IsFileExtension(parts[1]) && copy.Keys.Where(key => PathTokens.IsSameOrInside(key.Path, top)).All(key => key.Path.Length == top.Length
                && key.Values is [{ Name: "", Kind: RegistryValueKind.String } type] && copy.Keys.Any(other => other.Path.Equals($@"Classes\{type.Data}", StringComparison.OrdinalIgnoreCase)));
        }
        return mentions && (parts.Length == 2 ? !NotFileTypes.Contains(parts[1], StringComparer.OrdinalIgnoreCase)
            : parts.Length == 3 && Groups.Contains(parts[1], StringComparer.OrdinalIgnoreCase));
    }

    private static List<string> TopKeys(IReadOnlyList<MachineKey> keys) => [.. keys.Select(key =>
    {
        var parts = key.Path.Split('\\');
        var length = !parts[0].Equals("Classes", StringComparison.OrdinalIgnoreCase) ? 1
            : parts.Length > 1 && Groups.Contains(parts[1], StringComparer.OrdinalIgnoreCase) ? 3 : 2;
        return string.Join('\\', parts.Take(length));
    }).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static bool AddIfMentions(RegistryKey root, string path, string folder, List<MachineKey> keys)
    {
        var found = new List<MachineKey>();
        Read(root, path, found);
        if (!found.Any(key => key.Values.Any(value => Mentions(TextOf(value), folder)))) return false;
        keys.AddRange(found);
        return true;
    }

    private static void Read(RegistryKey root, string path, List<MachineKey> found)
    {
        using var key = Open(root, path);
        if (key is null) return;
        try { found.Add(new MachineKey(path, [.. key.GetValueNames().Select(name => Describe(key, name)).Where(value => value.Kind != RegistryValueKind.Unknown)])); }
        catch (Exception e) when (IsRefusal(e)) { return; }
        foreach (var name in Names(key)) Read(root, $@"{path}\{name}", found);
    }

    private static MachineValue Describe(RegistryKey key, string name)
    {
        var kind = key.GetValueKind(name);
        var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value switch
        {
            string text => new(name, kind, text),
            string[] list => new(name, kind, JsonSerializer.Serialize(list)),
            int number => new(name, kind, number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            long number => new(name, kind, number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            byte[] bytes => new(name, kind, Convert.ToBase64String(bytes)),
            _ => new(name, RegistryValueKind.Unknown, ""),
        };
    }

    private static object ToObject(MachineValue value) => value.Kind switch
    {
        RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(value.Data)!,
        RegistryValueKind.DWord => int.Parse(value.Data, System.Globalization.CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => long.Parse(value.Data, System.Globalization.CultureInfo.InvariantCulture),
        RegistryValueKind.Binary or RegistryValueKind.None => Convert.FromBase64String(value.Data),
        _ => value.Data,
    };

    private static string TextOf(MachineValue value) => value.Kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => value.Data,
        RegistryValueKind.MultiString => string.Join('\n', JsonSerializer.Deserialize<string[]>(value.Data) ?? []),
        _ => "",
    };

    /// <summary>Whether a text names the app's folder itself, not another one that merely starts the same.</summary>
    private static bool Mentions(string text, string folder)
    {
        if (folder.Length < 4) return false;
        text = text.Replace('/', '\\');
        for (var at = 0; (at = text.IndexOf(folder, at, StringComparison.OrdinalIgnoreCase)) >= 0; at += folder.Length)
        {
            var end = at + folder.Length;
            if (end == text.Length || "\\\";,'\n".Contains(text[end])) return true;
        }
        return false;
    }

    private static IEnumerable<string> MissingParents(RegistryKey root, string path)
    {
        for (var at = path; at.Length > 0; at = at.LastIndexOf('\\') is > 0 and var cut ? at[..cut] : "")
        {
            using var key = root.OpenSubKey(at);
            if (key is not null) yield break;
            yield return at;
        }
    }

    private static IEnumerable<string> Names(RegistryKey key)
    {
        try { return key.GetSubKeyNames(); }
        catch (Exception e) when (IsRefusal(e)) { return []; }
    }

    private static RegistryKey? Open(RegistryKey key, string path)
    {
        try { return key.OpenSubKey(path); }
        catch (Exception e) when (IsRefusal(e)) { return null; }
    }

    private static bool IsRefusal(Exception e) =>
        e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or FormatException or JsonException;

    private sealed record AddedItems(List<string> Keys, List<MachineKey> Values, Dictionary<string, string> Variables);

    private static AddedItems Load(string folder)
    {
        var file = Path.Combine(folder, Added);
        return File.Exists(file) ? JsonSerializer.Deserialize<AddedItems>(File.ReadAllBytes(file))! : new([], [], []);
    }

    private static void Save(string folder, AddedItems added)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Added);
        File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(added));
        File.Move(file + ".tmp", file, overwrite: true);
    }
}
