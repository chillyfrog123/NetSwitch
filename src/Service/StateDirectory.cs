using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NetSwitch.Service;

internal static class StateDirectory
{
    internal static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetSwitch", "Manual");
    private static readonly SecurityIdentifier Admin = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);

    internal static FileStream OpenExclusive()
    {
        var directory = new DirectoryInfo(Path);
        EnsureTrusted(directory.Parent!);
        EnsureTrusted(directory);
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry is not FileInfo file || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected entry in the NetSwitch state directory.");
            Validate(file.GetAccessControl());
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(handle, out var information) || information.NumberOfLinks != 1)
                throw new IOException("NetSwitch state files must have a single hard link.");
        }
        return new FileStream(System.IO.Path.Combine(Path, "service.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation information);

    private static void EnsureTrusted(DirectoryInfo directory)
    {
        if (!directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(Admin);
            foreach (var sid in new[] { Admin, SystemAccount })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            directory.Create(security);
        }
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("NetSwitch requires a direct path to its state directory.");
        Validate(directory.GetAccessControl());
    }

    private static void Validate(FileSystemSecurity security)
    {
        static bool Trusted(IdentityReference? sid) => SystemAccount.Equals(sid) || Admin.Equals(sid) ||
            sid?.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller
        if (!Trusted(security.GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException("Untrusted owner of the NetSwitch state directory or file.");
        const FileSystemRights writable = FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & writable) != 0 &&
                !Trusted(rule.IdentityReference))
                throw new UnauthorizedAccessException("NetSwitch state requires administrator-only write access.");
    }
}

internal sealed record Selection(Guid Ethernet, string EthernetName, Guid Phone, string PhoneName, bool UsePhone, bool Pending);

internal static class SelectionStore
{
    private static string FileName => System.IO.Path.Combine(StateDirectory.Path, "selection.json");

    internal static Selection? Load()
    {
        if (!File.Exists(FileName)) return null;
        var saved = JsonSerializer.Deserialize<Selection>(File.ReadAllBytes(FileName));
        if (saved is null || saved.Phone == Guid.Empty || saved.Ethernet == Guid.Empty || saved.Phone == saved.Ethernet)
            throw new InvalidDataException("NetSwitch could not verify the saved pairing.");
        return saved;
    }

    internal static void Save(Selection selection)
    {
        var temporary = FileName + ".new";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, selection);
            file.Flush(true);
        }
        File.Move(temporary, FileName, overwrite: true);
    }

    internal static void Clear()
    {
        File.Delete(FileName);
        File.Delete(FileName + ".new");
    }
}
