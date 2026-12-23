using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace TileWall.Shell.Interop;

/// <summary>
/// Creates named synchronization mutexes with an explicit protected DACL that
/// allows only the current user SID, LocalSystem (SY), and Administrators (BA).
/// Prevents cross-user squatting/DoS on Global\ named objects.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ScopedMutexSecurity
{
    private const uint SddlRevision1 = 1;
    internal const uint ErrorAlreadyExists = 183;
    internal const uint WaitObject0 = 0x00000000;
    internal const uint WaitAbandoned = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateMutexW(
        ref SecurityAttributes lpMutexAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialOwner,
        string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ReleaseMutex(IntPtr hMutex);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr hObject);

    internal static string BuildCurrentUserMutexSddl(string userSid)
    {
        if (string.IsNullOrWhiteSpace(userSid) || !IsValidSidText(userSid))
            throw new ArgumentException("Invalid user SID for mutex security descriptor.", nameof(userSid));
        return $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{userSid})";
    }

    internal static IntPtr CreateCurrentUserMutex(string name, bool initialOwner, out bool createdNew, string? userSid = null)
    {
        createdNew = false;
        var sid = userSid;
        if (string.IsNullOrWhiteSpace(sid))
        {
            using var identity = WindowsIdentity.GetCurrent();
            sid = identity.User?.Value;
        }
        if (string.IsNullOrWhiteSpace(sid) || !IsValidSidText(sid))
            return IntPtr.Zero;

        var sddl = BuildCurrentUserMutexSddl(sid);
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out var descriptor, out _))
            return IntPtr.Zero;

        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = false,
            };
            var handle = CreateMutexW(ref attributes, initialOwner, name);
            var error = Marshal.GetLastWin32Error();
            if (handle == IntPtr.Zero) return IntPtr.Zero;
            createdNew = error != ErrorAlreadyExists;
            return handle;
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    private static bool IsValidSidText(string sid)
    {
        if (!sid.StartsWith("S-1-", StringComparison.Ordinal) || sid.Length < 6) return false;
        var hasSegment = false;
        var inDigits = false;
        for (var i = 4; i < sid.Length; i++)
        {
            var ch = sid[i];
            if (ch >= '0' && ch <= '9') { inDigits = true; hasSegment = true; }
            else if (ch == '-' && inDigits) { inDigits = false; }
            else return false;
        }
        return hasSegment && inDigits;
    }
}
