using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rewind.App.Shell;

internal static class SignedInUser
{
    private const int UserName = 5;

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool Query(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSFreeMemory")]
    private static extern void Free(IntPtr memory);

    /// <summary>True when Rewind was given another person's administrator password, so it sees their files, not yours.</summary>
    public static bool IsSomeoneElse()
    {
        using var process = Process.GetCurrentProcess();
        if (!Query(IntPtr.Zero, process.SessionId, UserName, out var buffer, out _)) return false;
        try
        {
            var signedIn = Marshal.PtrToStringUni(buffer);
            return !string.IsNullOrEmpty(signedIn) && !signedIn.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase);
        }
        finally { Free(buffer); }
    }
}
