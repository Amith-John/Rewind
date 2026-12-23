using System.Text.Json;
using System.Text.RegularExpressions;
using Rewind.Core.Storage;

namespace Rewind.Core.Apps;

/// <param name="Location">A portable path, or a key such as "HKCU\Software\Valve".</param>
public record SettingsMatch(string Location, bool IsRegistry, bool IsGuess);

/// <summary>Everything in a backup that could be an app's settings. Build once, then match many apps.</summary>
public sealed class SettingsCatalog(IEnumerable<string> portablePaths, IEnumerable<string> registryKeys)
{
    private readonly Lazy<PathIndex> _files = new(() => new PathIndex(portablePaths));
    private readonly Lazy<PathIndex> _registry = new(() => new PathIndex(registryKeys));
    private Lazy<GuessIndex>? _guesses;

    public IEnumerable<string> PortablePaths { get; } = portablePaths;
    public IEnumerable<string> RegistryKeys { get; } = registryKeys;

    internal PathIndex Files => _files.Value;
    internal PathIndex Registry => _registry.Value;

    internal GuessIndex Guesses =>
        LazyInitializer.EnsureInitialized(ref _guesses, () => new Lazy<GuessIndex>(() => new GuessIndex(Files, Registry))).Value;
}

/// <summary>Every path in a list and every folder above it, with each folder's direct children.</summary>
internal sealed class PathIndex
{
    private readonly HashSet<string> _all = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _children = new(StringComparer.OrdinalIgnoreCase);

    public PathIndex(IEnumerable<string> paths)
    {
        var seen = _all.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var path in paths)
        {
            var current = path.TrimEnd('\\');
            // Stop at the first folder already known: everything above it is known too
            while (_all.Add(current))
            {
                var cut = current.LastIndexOf('\\');
                if (cut <= 0) break;
                var parent = seen.TryGetValue(current.AsSpan(0, cut), out var known) ? known : current[..cut];
                if (!_children.TryGetValue(parent, out var list)) _children[parent] = list = [];
                list.Add(current);
                current = parent;
            }
        }
    }

    public IReadOnlyList<string> Children(string folder) => _children.TryGetValue(folder, out var list) ? list : [];

    /// <summary>The paths matching a location whose last part may end in "*".</summary>
    public IEnumerable<string> Find(string location)
    {
        if (!location.EndsWith('*'))
            return _all.TryGetValue(location, out var found) ? [found] : [];
        var prefix = location[..^1];
        var cut = prefix.LastIndexOf('\\');
        return cut <= 0 ? [] : Children(prefix[..cut]).Where(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Settings folders and keys by plain name, so an app without a rule is found without a search.</summary>
internal sealed partial class GuessIndex
{
    private const string Profile = @"%USERPROFILE%\AppData\";
    private static readonly string[] Roots = [Profile + "Roaming", Profile + "Local", Profile + "LocalLow", "%PROGRAMDATA%"];

    // Shared places that are never one app's settings
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        Profile + @"Local\Programs", Profile + @"Local\Packages", Profile + @"Local\Temp",
    };

    private readonly Dictionary<string, List<(string Location, bool IsRegistry)>> _byName = [];
    private readonly Dictionary<(string, string), List<(string Location, bool IsRegistry)>> _byPublisher = [];

    public GuessIndex(PathIndex files, PathIndex registry)
    {
        foreach (var root in Roots) Add(files, root, false);
        Add(registry, @"HKCU\Software", true);
    }

    private void Add(PathIndex index, string root, bool isRegistry)
    {
        foreach (var folder in index.Children(root))
        {
            if (Skipped.Contains(folder)) continue;
            var own = folder[(folder.LastIndexOf('\\') + 1)..];
            var name = Name(own);
            // These two hold the settings of Windows and of many apps at once
            if (name is not ("microsoft" or "windows")) Put(_byName, name, (folder, isRegistry));
            var publisher = Publisher(own);
            foreach (var child in index.Children(folder))
                Put(_byPublisher, (publisher, Name(child[(child.LastIndexOf('\\') + 1)..])), (child, isRegistry));
        }
    }

    private static void Put<TKey>(Dictionary<TKey, List<(string, bool)>> map, TKey key, (string, bool) value) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(value);
    }

    public IEnumerable<(string Location, bool IsRegistry)> Find(InstalledApp app)
    {
        var name = Name(app.Name);
        if (name.Length < 3) return [];
        IEnumerable<(string, bool)> found = _byName.GetValueOrDefault(name) ?? [];
        if (app.Publisher is { } publisher && Publisher(publisher) is { Length: > 0 } maker)
            found = found.Concat(_byPublisher.GetValueOrDefault((maker, name)) ?? []);
        return found;
    }

    /// <summary>"Everything 1.4.1.1032 (x64)" and "everything" are the same name.</summary>
    private static string Name(string text)
    {
        var plain = Brackets().Replace(text, " ");
        plain = VersionWord().Replace(plain, " ");
        plain = TrailingNumbers().Replace(plain, "");
        return string.Concat(plain.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    }

    private static string Publisher(string text) => Name(CompanyWords().Replace(text, " "));

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\bversion\b.*", RegexOptions.IgnoreCase)]
    private static partial Regex VersionWord();

    [GeneratedRegex(@"(\s+v?\d+(\.\d+)*)+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingNumbers();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(inc|llc|ltd|limited|corporation|corp|co|gmbh|s\.r\.o)(?![\p{L}\p{N}])\.?", RegexOptions.IgnoreCase)]
    private static partial Regex CompanyWords();
}

public sealed class AppSettingsMatcher
{
    private static readonly Lazy<AppSettingsMatcher> BuiltIn = new(() =>
    {
        using var stream = typeof(AppSettingsMatcher).Assembly.GetManifestResourceStream("Rewind.Core.Apps.app-rules.json")!;
        using var reader = new StreamReader(stream);
        return FromJson(reader.ReadToEnd());
    });

    private readonly Rule[] _rules;

    private AppSettingsMatcher(Rule[] rules) => _rules = rules;

    /// <summary>Uses the rules built into Rewind (app-rules.json).</summary>
    public static AppSettingsMatcher Default => BuiltIn.Value;

    public static AppSettingsMatcher FromJson(string json)
    {
        var rules = JsonSerializer.Deserialize<Rule[]>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        return new([.. rules.Select(r => r with { Folders = [.. (r.Folders ?? []).Select(Portable)] })]);
    }

    public IReadOnlyList<SettingsMatch> Match(InstalledApp app, SettingsCatalog catalog)
    {
        var rules = RulesFor(app).ToList();
        IEnumerable<SettingsMatch> matches;
        if (rules.Count > 0)
        {
            matches = rules.SelectMany(r => r.Folders ?? []).SelectMany(catalog.Files.Find)
                .Select(f => new SettingsMatch(f, false, false))
                .Concat(rules.SelectMany(r => r.RegistryKeys ?? []).SelectMany(catalog.Registry.Find)
                    .Select(k => new SettingsMatch(k, true, false)));
        }
        else if (app.PackageFamily is { } family)
        {
            matches = catalog.Files.Find($@"%USERPROFILE%\AppData\Local\Packages\{family}")
                .Select(f => new SettingsMatch(f, false, false));
        }
        else
        {
            // The program's own folder is not its settings, even when it sits among them
            matches = catalog.Guesses.Find(app)
                .Where(g => g.IsRegistry || app.InstallFolder is not { } install
                    || !Paths.PathTokens.IsSameOrInside(install, g.Location))
                .Select(g => new SettingsMatch(g.Location, g.IsRegistry, true));
        }
        return [.. matches.Distinct()];
    }

    /// <summary>Process names, without ".exe", to close before the app's settings are restored.</summary>
    public IReadOnlyList<string> ProcessesOf(InstalledApp app) =>
        [.. RulesFor(app).SelectMany(r => r.Processes ?? []).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>True when the app's saved login is tied to the old Windows.</summary>
    public bool NeedsSignIn(InstalledApp app) => RulesFor(app).Any(r => r.SignIn);

    /// <summary>Settings folders kept in places Rewind doesn't normally back up, such as Program Files.</summary>
    public IReadOnlyList<string> FoldersOutsideProfile(IEnumerable<InstalledApp> apps) =>
    [
        .. apps.SelectMany(RulesFor).SelectMany(r => r.Folders ?? [])
            .Where(f => f.Length > 1 && f[1] == ':')
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    private IEnumerable<Rule> RulesFor(InstalledApp app) => _rules.Where(r =>
        (app.WingetId is { } id && (r.WingetIds?.Contains(id, StringComparer.OrdinalIgnoreCase) ?? false))
        || (r.Names?.Any(n => app.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase)) ?? false));

    private static string Portable(string folder) => folder
        .Replace("%APPDATA%", @"%USERPROFILE%\AppData\Roaming", StringComparison.OrdinalIgnoreCase)
        .Replace("%LOCALAPPDATA%", @"%USERPROFILE%\AppData\Local", StringComparison.OrdinalIgnoreCase)
        .TrimEnd('\\');

    private sealed record Rule(string[]? WingetIds, string[]? Names, string[]? Folders, string[]? RegistryKeys,
        string[]? Processes, bool SignIn);
}
