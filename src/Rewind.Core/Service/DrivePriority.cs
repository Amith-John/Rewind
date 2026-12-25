using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rewind.Core.Service;

/// <summary>Windows starts scheduled programs with a low priority for the drive, and anything they open inherits it.
/// Every other program's reading and writing then goes first, which makes a backup crawl.</summary>
public static class DrivePriority
{
    private const int IoPriority = 33, PagePriority = 39, NormalIo = 2, NormalPage = 5;

    /// <summary>Gives this program the usual access to drives and memory. Its use of the processor stays as it was.</summary>
    public static void UseNormal()
    {
        using var me = Process.GetCurrentProcess();
        var (io, page) = (NormalIo, NormalPage);
        // Only speed depends on it, so a refusal doesn't matter.
        _ = NtSetInformationProcess(me.Handle, IoPriority, ref io, sizeof(int));
        _ = NtSetInformationProcess(me.Handle, PagePriority, ref page, sizeof(int));
    }

    [DllImport("ntdll.dll")] private static extern int NtSetInformationProcess(nint process, int what, ref int value, int size);
}
