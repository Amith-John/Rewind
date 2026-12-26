using System.Collections.ObjectModel;
using Rewind.App.Mvvm;
using Rewind.Core.Restore;
using Rewind.Core.Service;

namespace Rewind.App.ViewModels;

public sealed record DateEntry(string Id, string Label, string Ago)
{
    public string Day { get; init; } = "";
    public string Time { get; init; } = "";
    /// <summary>How much was new, or a dash.</summary>
    public string Size { get; init; } = "-";
    public string Spoken => $"{Label}, {Ago}" + (Size == "-" ? "" : $", {Size} new");
}

/// <summary>One line in the list of apps. "Support components" stands for all the runtimes at once.</summary>
public sealed class AppRow(string name, string? version, string action, string? hint, IReadOnlyList<AppInBackup> members) : ObservableObject
{
    private bool _isTicked = members.Any(app => app.CanInstall || app.HasSettings);

    public string Name { get; } = name;
    public string? Version { get; } = version;
    public string Action { get; } = action;
    private string? _hint = hint;
    private string _size = "";
    public string? Hint { get => _hint; private set => Set(ref _hint, value); }
    public IReadOnlyList<AppInBackup> Members { get; } = members;
    public bool CanTick => Members.Any(app => app.CanInstall || app.HasSettings);
    public bool IsTicked { get => _isTicked; set => Set(ref _isTicked, value); }
    public string Spoken => $"{Name}: {Action}";
    /// <summary>What it takes up in this backup. Empty until that was worked out.</summary>
    public string Size { get => _size; private set => Set(ref _size, value); }

    public void ShowSize(string? size)
    {
        Size = size ?? "-";
        if (size is null && Hint is null)
            Hint = Members.Any(app => app.HasSettings) ? "Only a few Windows registry settings are stored." : "Nothing is stored for this. It will be downloaded again.";
    }
}

public sealed class PreferenceRow(string name) : ObservableObject
{
    private bool _isTicked = true;

    public string Name { get; } = name;
    public bool IsTicked { get => _isTicked; set => Set(ref _isTicked, value); }
}

/// <summary>A folder or file in the Files tab. A folder's contents are fetched when it is first opened.</summary>
public sealed class FileNode : ObservableObject
{
    private readonly Func<string, Task<IReadOnlyList<FileNode>>>? _browse;
    private Task? _loading;
    private bool _isTicked;
    private bool _isExpanded;

    public FileNode(string portable, string name, string info, bool isRoot, Func<string, Task<IReadOnlyList<FileNode>>>? browse)
    {
        Portable = portable;
        Name = name;
        Info = info;
        IsRoot = isRoot;
        // Leftovers of apps that may not be installed any more are only restored on request.
        _isTicked = isRoot && portable != SnapshotFolders.OtherAppSettings;
        _browse = browse;
        // A stand-in child, so a folder that hasn't been read yet can still be opened.
        if (browse is not null) Children.Add(new FileNode("", "Loading...", "", false, null));
    }

    public string Portable { get; }
    public string Name { get; }
    public string Info { get; }
    /// <summary>Only the top folders have a tick box: those are what a restore takes.</summary>
    public bool IsRoot { get; }
    public ObservableCollection<FileNode> Children { get; } = [];
    public bool IsTicked { get => _isTicked; set => Set(ref _isTicked, value); }
    public string Spoken => Info.Length == 0 ? Name : $"{Name}, {Info}";

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value) && value) _ = ExpandAsync();
        }
    }

    public Task ExpandAsync() => _browse is null ? Task.CompletedTask : _loading ??= LoadAsync();

    private async Task LoadAsync()
    {
        IReadOnlyList<FileNode> found;
        try { found = await _browse!(Portable); }
        catch (Exception e)
        {
            found = [new FileNode("", e.Message, "", false, null)];
            _loading = null;
        }
        Children.Clear();
        foreach (var child in found) Children.Add(child);
    }
}
