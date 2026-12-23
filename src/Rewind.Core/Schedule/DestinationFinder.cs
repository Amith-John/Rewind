using Rewind.Core.Storage;

namespace Rewind.Core.Schedule;

public static class DestinationFinder
{
    /// <summary>Where a backup folder could be now, if its drive has a different letter.</summary>
    public static IReadOnlyList<string> PlacesOn(IReadOnlyList<string> driveRoots, string lastDestination)
    {
        var inside = lastDestination.Length > 3 && lastDestination[1] == ':' ? lastDestination[3..] : "";
        return [.. driveRoots.SelectMany(root => inside.Length > 0 ? new[] { Path.Combine(root, inside), root } : [root])];
    }

    /// <summary>Finds the backup drive by its ID, whatever its letter is now. Null when it isn't connected.</summary>
    public static Repository? Find(Guid id, IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            try
            {
                if (Repository.Open(candidate) is { } repository && repository.Id == id) return repository;
            }
            // Another drive being unready, locked or damaged must not hide the one we want.
            catch (Exception) { }
        }
        return null;
    }

    /// <summary>Root folders of ready drives, except the one Windows is on.</summary>
    public static IReadOnlyList<string> DriveRoots()
    {
        var windows = Path.GetPathRoot(Environment.SystemDirectory);
        return [.. DriveInfo.GetDrives()
            .Where(drive => !string.Equals(drive.Name, windows, StringComparison.OrdinalIgnoreCase) && IsUsable(drive))
            .Select(drive => drive.Name)];
    }

    private static bool IsUsable(DriveInfo drive)
    {
        try
        {
            // IsReady is false, not an error, for a card reader with no card in it.
            return drive.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network && drive.IsReady;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
