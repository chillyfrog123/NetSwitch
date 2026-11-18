using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NetSwitch.Service;

internal static class ProtectedDataDirectory
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetSwitch");

    public static void Prepare(string path, bool systemService)
    {
        path = Path.GetFullPath(path);
        if (!systemService) { Directory.CreateDirectory(path); return; }
        if (!string.Equals(path.TrimEnd(Path.DirectorySeparatorChar), DefaultPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The installed service must use its protected ProgramData directory.");
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Service storage cannot use reparse points.");
        Directory.CreateDirectory(path);
        RequireTrusted(new DirectoryInfo(path).GetAccessControl());
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint) || Directory.Exists(entry))
                throw new InvalidOperationException("Unexpected directory or reparse point in service storage.");
            RequireTrusted(new FileInfo(entry).GetAccessControl());
            RequireSingleLink(entry);
        }
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
        foreach (var file in Directory.EnumerateFileSystemEntries(path))
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Service storage contains a reparse point.");
            if (Directory.Exists(file)) throw new InvalidOperationException("Unexpected directory in service storage.");
            var fileSecurity = new FileSecurity();
            fileSecurity.SetAccessRuleProtection(true, false);
            fileSecurity.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                fileSecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(file).SetAccessControl(fileSecurity);
        }
    }

    internal static void RequireTrusted(FileSystemSecurity security)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var owner = security.GetOwner(typeof(SecurityIdentifier));
        if (!system.Equals(owner) && !admins.Equals(owner))
            throw new InvalidOperationException("Existing service data has an untrusted owner. An administrator must remove or explicitly migrate it before service startup.");
        const FileSystemRights writes = FileSystemRights.Write | FileSystemRights.Modify | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & writes) != 0
                && !system.Equals(rule.IdentityReference) && !admins.Equals(rule.IdentityReference)
                && !rule.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null)))
                throw new InvalidOperationException("Existing service data grants write access to an untrusted account.");
    }

    internal static void RequireSingleLink(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(handle, out var information) || information.NumberOfLinks != 1)
            throw new InvalidOperationException("Service storage must contain ordinary files with exactly one hard link.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation information);
}
