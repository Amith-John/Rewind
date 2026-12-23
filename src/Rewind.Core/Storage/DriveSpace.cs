using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rewind.Core.Storage;

/// <summary>Free space for any folder, including network folders.</summary>
public static partial class DriveSpace
{
    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string folder, out long free, out long total, out long totalFree);

    public static (long Free, long Total) Of(string folder)
    {
        if (GetDiskFreeSpaceEx(Path.TrimEndingDirectorySeparator(folder) + "\\", out var free, out var total, out _)) return (free, total);
        throw new IOException("Couldn't read the free space.", new Win32Exception());
    }
}
