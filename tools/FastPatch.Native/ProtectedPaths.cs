using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ProtonVPN.FastPatch.Native;

internal static class ProtectedPaths
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);
    private const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    public static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public static string InstallRoot => Path.Combine(ProgramFiles, "Proton", "VPN");
    public static bool Elevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
    private static bool Trusted(IdentityReference sid) => sid.Equals(Administrators) || sid.Equals(System) || sid.Equals(TrustedInstaller);

    public static void Check(string path) => CheckAccess(path, privateOnly: false, ancestorOnly: false);
    public static void CheckPrivate(string path) => CheckAccess(path, privateOnly: true, ancestorOnly: false);

    private static void CheckAccess(string path, bool privateOnly, bool ancestorOnly)
    {
        Paths.CheckAncestors(path);
        bool directory = Directory.Exists(path);
        if (!directory && !File.Exists(path)) throw new FileNotFoundException("Required protected path is absent.", path);
        FileSystemSecurity security = directory
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (!Trusted(security.GetOwner(typeof(SecurityIdentifier))!))
            throw new UnauthorizedAccessException($"Untrusted owner of {path}.");
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (raw.DiscretionaryAcl is null) throw new UnauthorizedAccessException($"Missing DACL on {path}.");
        foreach (GenericAce ace in raw.DiscretionaryAcl)
        {
            bool inheritOnly = (ace.AceFlags & AceFlags.InheritOnly) != 0;
            if (inheritOnly && ancestorOnly) continue;
            if (ace is not CommonAce common || common.IsCallback)
                throw new UnauthorizedAccessException($"Unsupported access rule on {path}.");
            if (common.AceQualifier != AceQualifier.AccessAllowed) continue;
            // A future child must not inherit an untrusted write grant. CREATOR
            // OWNER is safe here because children are created by an admin token.
            if (inheritOnly && !privateOnly && common.SecurityIdentifier.Equals(CreatorOwner)) continue;
            const uint genericWriteOrAll = 0x50000000;
            uint rights = privateOnly ? uint.MaxValue : ancestorOnly
                ? (uint)(FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x10000000u
                : (uint)WriteRights | genericWriteOrAll;
            if (!Trusted(common.SecurityIdentifier) && (((uint)common.AccessMask & rights) != 0))
                throw new UnauthorizedAccessException($"Non-administrative write permission on {path}. Native installation requires a protected installation directory.");
        }
        if (!directory) CheckSingleLink(path);
    }

    public static void CheckTreePath(string root, string path)
    {
        string full = Path.GetFullPath(path);
        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !full.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Protected path escapes root.");
        for (string? current = full; current != null && (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
             current.Equals(root, StringComparison.OrdinalIgnoreCase)); current = Path.GetDirectoryName(current))
        {
            // File.GetAttributes distinguishes access denied from nonexistent paths.
            try { _ = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            Check(current);
        }
    }

    public static void CheckTree(string root, bool skipServiceData = true)
    {
        Check(root);
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (skipServiceData && Path.GetFileName(entry).Equals("ServiceData", StringComparison.OrdinalIgnoreCase)) continue;
            Check(entry);
            if (Directory.Exists(entry)) CheckTree(entry, skipServiceData: false);
        }
    }

    public static void CheckInstall(string root)
    {
        if (!root.Equals(InstallRoot, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("Unexpected installation root.");
        for (string? parent = Path.GetDirectoryName(ProgramFiles); parent != null; parent = Path.GetDirectoryName(parent))
            CheckAccess(parent, privateOnly: false, ancestorOnly: true);
        Check(ProgramFiles);
        Check(Path.Combine(ProgramFiles, "Proton"));
        Check(root);
    }

    public static void CreatePrivateDirectory(string path)
    {
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException($"Protected directory already exists: {path}");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(Administrators);
        foreach (var sid in new[] { Administrators, System })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        CheckPrivate(path);
    }

    public static void CheckSingleLink(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (info.NumberOfLinks != 1) throw new IOException($"Hard-linked file rejected: {path}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
}
