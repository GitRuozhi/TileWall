using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TileWall.Shell.Interop;
using Xunit;

namespace TileWall.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class ScopedMutexSecurityTests
{
    private const uint DaclSecurityInformation = 0x00000004;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(
        IntPtr handle,
        uint requestedInformation,
        byte[]? pSecurityDescriptor,
        uint nLength,
        out uint lpnLengthNeeded);

    [Fact]
    public void BuildCurrentUserMutexSddl_RejectsInvalidSid()
    {
        Assert.Throws<ArgumentException>(() => ScopedMutexSecurity.BuildCurrentUserMutexSddl(""));
        Assert.Throws<ArgumentException>(() => ScopedMutexSecurity.BuildCurrentUserMutexSddl("S-1-5-18)(A;;GA;;;WD"));
        Assert.Throws<ArgumentException>(() => ScopedMutexSecurity.BuildCurrentUserMutexSddl("WD"));
    }

    [Fact]
    public void CreateCurrentUserMutex_AppliesProtectedMinimalDacl_AndDetectsExisting()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User;
        Assert.NotNull(userSid);
        var sid = userSid.Value;
        Assert.False(string.IsNullOrWhiteSpace(sid));

        var name = $@"Global\TileWall.CoreTests.MutexDacl.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var first = ScopedMutexSecurity.CreateCurrentUserMutex(name, initialOwner: true, out var createdFirst, sid);
        Assert.NotEqual(IntPtr.Zero, first);
        Assert.True(createdFirst);

        try
        {
            var sd = ReadDaclSecurityDescriptor(first);
            Assert.True((sd.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0);
            Assert.NotNull(sd.DiscretionaryAcl);

            var allowedSids = sd.DiscretionaryAcl
                .OfType<CommonAce>()
                .Where(ace => ace.AceType == AceType.AccessAllowed)
                .Select(ace => ace.SecurityIdentifier)
                .ToHashSet();

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            Assert.Equal(3, allowedSids.Count);
            Assert.Contains(systemSid, allowedSids);
            Assert.Contains(adminsSid, allowedSids);
            Assert.Contains(userSid, allowedSids);
            Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.WorldSid, null), allowedSids);
            Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), allowedSids);
            Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), allowedSids);

            var second = ScopedMutexSecurity.CreateCurrentUserMutex(name, initialOwner: false, out var createdSecond, sid);
            Assert.NotEqual(IntPtr.Zero, second);
            Assert.False(createdSecond);
            Assert.True(ScopedMutexSecurity.CloseHandle(second));
        }
        finally
        {
            _ = ScopedMutexSecurity.ReleaseMutex(first);
            Assert.True(ScopedMutexSecurity.CloseHandle(first));
        }
    }

    private static RawSecurityDescriptor ReadDaclSecurityDescriptor(IntPtr handle)
    {
        _ = GetKernelObjectSecurity(handle, DaclSecurityInformation, null, 0, out var needed);
        Assert.True(needed > 0);
        var buffer = new byte[needed];
        Assert.True(GetKernelObjectSecurity(handle, DaclSecurityInformation, buffer, needed, out _));
        return new RawSecurityDescriptor(buffer, 0);
    }
}
