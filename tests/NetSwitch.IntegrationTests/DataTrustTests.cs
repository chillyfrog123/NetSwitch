using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using NetSwitch.Service;
using Xunit;

namespace NetSwitch.IntegrationTests;

public sealed class DataTrustTests
{
    [Fact]
    public void Preseeded_user_owned_state_and_user_writable_state_are_rejected()
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var user = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var security = new FileSecurity();
        security.SetOwner(user);
        Assert.Throws<InvalidOperationException>(() => ProtectedDataDirectory.RequireTrusted(security));
        security.SetOwner(system);
        security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Write, AccessControlType.Allow));
        Assert.Throws<InvalidOperationException>(() => ProtectedDataDirectory.RequireTrusted(security));
        security.RemoveAccessRuleAll(new FileSystemAccessRule(users, FileSystemRights.Write, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
        ProtectedDataDirectory.RequireTrusted(security);
    }

    [Fact]
    public void Hard_link_alias_is_rejected_before_service_storage_can_be_repermissioned_or_opened()
    {
        var root = Path.Combine(Path.GetTempPath(), "NetSwitchTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "source.db"); var alias = Path.Combine(root, "alias.db");
            File.WriteAllText(file, "private-test-state");
            ProtectedDataDirectory.RequireSingleLink(file);
            Assert.True(CreateHardLink(alias, file, IntPtr.Zero));
            Assert.Throws<InvalidOperationException>(() => ProtectedDataDirectory.RequireSingleLink(alias));
        }
        finally { Directory.Delete(root, true); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
