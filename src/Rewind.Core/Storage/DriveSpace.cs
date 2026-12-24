using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rewind.Core.Storage;

/// <summary>Free space for any folder, including network folders.</summary>
public static partial class DriveSpace
{
    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string folder, out long free, out long total, out long totalFree);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformation(string root, nint name, int nameLength, nint serial, nint longestName, nint flags,
        [Out] char[] fileSystem, int fileSystemLength);

    /// <summary>True on FAT and FAT32 drives, which can't hold files over 4 GB.</summary>
    public static bool HasSmallFiles(string path)
    {
        var name = new char[32];
        return Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root
            && GetVolumeInformation(Path.TrimEndingDirectorySeparator(root) + "\\", 0, 0, 0, 0, 0, name, name.Length)
            && new string(name).TrimEnd('\0') is "FAT" or "FAT32";
    }

    public static (long Free, long Total) Of(string folder)
    {
        if (GetDiskFreeSpaceEx(Path.TrimEndingDirectorySeparator(folder) + "\\", out var free, out var total, out _)) return (free, total);
        throw new IOException("Couldn't read the free space.", new Win32Exception());
    }
}
