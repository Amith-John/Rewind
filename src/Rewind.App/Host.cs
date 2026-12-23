using System.Globalization;
using Rewind.Core.Service;

namespace Rewind.App;

/// <summary>The questions a view model may need to ask the person.</summary>
public interface IDialogs
{
    /// <summary>Null when the person closed the box without choosing.</summary>
    string? PickFolder(string title);

    bool Confirm(string title, string message, string yes);
}

/// <summary>Remembers the extra folders, which the service can be told but not asked for.</summary>
public interface IFolderMemory
{
    IReadOnlyList<string> Load();
    void Save(IReadOnlyList<string> folders);
}

/// <summary>Everything the view models get from outside.</summary>
public record Host(IRewindService Service, IDialogs Dialogs, TimeProvider Clock, IFolderMemory Folders, CultureInfo Culture)
{
    public DateTime Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Clock.LocalTimeZone);

    public DateTime LocalNow => Local(Clock.GetUtcNow().UtcDateTime);
}
