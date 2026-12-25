using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Rewind.Core.Service;

/// <summary>Rewind near the clock runs as administrator and the window doesn't. This lets the signed-in person's own programs, and nobody else's,
/// use one of its signals.</summary>
internal static class LetUser
{
    public const int Read = 0x0004, Signal = 0x0002, Wait = 0x00100000, SeePermissions = 0x00020000;

    /// <param name="handle">An event, a mutex or shared memory that this program has just made.</param>
    public static void Do(SafeHandle handle, int rights)
    {
        using var me = WindowsIdentity.GetCurrent();
        var words = $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x{rights | SeePermissions:x};;;{me.User!.Value})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(words, 1, out var descriptor, 0)) throw new Win32Exception();
        try
        {
            const int permissions = 4;
            if (!SetKernelObjectSecurity(handle, permissions, descriptor)) throw new UnauthorizedAccessException("Windows didn't accept the permissions.", new Win32Exception());
        }
        finally { LocalFree(descriptor); }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string words, int version, out nint descriptor, nint size);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetKernelObjectSecurity(SafeHandle handle, int what, nint descriptor);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
