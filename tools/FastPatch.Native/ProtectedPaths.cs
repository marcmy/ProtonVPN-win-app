using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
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

    private const uint ReadControlAndAttributes = 0x00020080u; // READ_CONTROL | FILE_READ_ATTRIBUTES
    private const uint FileShareAll = 0x00000007u; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    private const uint OpenExisting = 3u;
    private const uint FileFlagOpenReparsePoint = 0x00200000u;
    private const uint FileFlagBackupSemantics = 0x02000000u;
    private const uint FileAttributeDirectory = 0x00000010u;
    private const uint FileAttributeReparsePoint = 0x00000400u;
    private const uint SeFileObject = 1u;
    private const uint OwnerSecurityInformation = 0x00000001u;
    private const uint DaclSecurityInformation = 0x00000004u;

    public static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public static string InstallRoot => Path.Combine(ProgramFiles, "Proton", "VPN");
    public static bool Elevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
    private static bool Trusted(IdentityReference sid) => sid.Equals(Administrators) || sid.Equals(System) || sid.Equals(TrustedInstaller);

    public static void Check(string path) => CheckAccess(path, privateOnly: false, ancestorOnly: false, requireProtectedDacl: false, requireDirectory: false);
    public static void CheckPrivate(string path) => CheckAccess(path, privateOnly: true, ancestorOnly: false, requireProtectedDacl: false, requireDirectory: false);
    public static void CheckPrivateDirectory(string path) => CheckAccess(path, privateOnly: true, ancestorOnly: false, requireProtectedDacl: true, requireDirectory: true);

    public static bool ExistsRaw(string path) => GetFileAttributesW(Path.GetFullPath(path)) != uint.MaxValue;

    private static void CheckAccess(string path, bool privateOnly, bool ancestorOnly, bool requireProtectedDacl, bool requireDirectory)
    {
        string full = Path.GetFullPath(path);
        Paths.CheckAncestors(full);
        using var handle = OpenProtectedHandle(full);
        CheckHandle(handle, full, privateOnly, ancestorOnly, requireProtectedDacl, requireDirectory);
    }

    private static SafeFileHandle OpenProtectedHandle(string fullPath)
    {
        var handle = CreateFileW(
            fullPath,
            ReadControlAndAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 2 or 3)
                throw new FileNotFoundException("Required protected path is absent.", fullPath);
            throw new Win32Exception(error, $"Open protected path {fullPath}");
        }
        return handle;
    }

    internal static void CheckHandle(
        SafeFileHandle handle,
        string path,
        bool privateOnly,
        bool ancestorOnly,
        bool requireProtectedDacl = false,
        bool requireDirectory = false)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Query protected path {path}");
        if ((info.Attributes & FileAttributeReparsePoint) != 0)
            throw new IOException($"Reparse point rejected: {path}");
        bool directory = (info.Attributes & FileAttributeDirectory) != 0;
        if (requireDirectory && !directory)
            throw new IOException($"Expected protected directory: {path}");
        if (!directory && info.NumberOfLinks != 1)
            throw new IOException($"Hard-linked file rejected: {path}");

        RawSecurityDescriptor raw = ReadSecurityDescriptor(handle, OwnerSecurityInformation | DaclSecurityInformation, path);
        if (raw.Owner is null || !Trusted(raw.Owner))
            throw new UnauthorizedAccessException($"Untrusted owner of {path}.");
        if (raw.DiscretionaryAcl is null)
            throw new UnauthorizedAccessException($"Missing DACL on {path}.");
        if (requireProtectedDacl && (raw.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
            throw new UnauthorizedAccessException($"Private path inheritance is not protected: {path}");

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
            const uint genericWriteOrAll = 0x53000000u; // GENERIC_WRITE | GENERIC_ALL | MAXIMUM_ALLOWED | ACCESS_SYSTEM_SECURITY
            uint rights = privateOnly ? uint.MaxValue : ancestorOnly
                ? (uint)(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                         FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x10000000u
                : (uint)WriteRights | genericWriteOrAll;
            if (!Trusted(common.SecurityIdentifier) && (((uint)common.AccessMask & rights) != 0))
                throw new UnauthorizedAccessException($"Non-administrative write permission on {path}. Native installation requires a protected installation directory.");
        }
    }

    internal static string ReadDaclSddl(SafeFileHandle handle, string path)
    {
        RawSecurityDescriptor raw = ReadSecurityDescriptor(handle, DaclSecurityInformation, path);
        return raw.GetSddlForm(AccessControlSections.Access);
    }

    private static RawSecurityDescriptor ReadSecurityDescriptor(SafeFileHandle handle, uint securityInfo, string path)
    {
        IntPtr sdPtr = IntPtr.Zero;
        uint status = GetSecurityInfo(handle, SeFileObject, securityInfo, out _, out _, out _, out _, out sdPtr);
        if (status != 0 || sdPtr == IntPtr.Zero)
            throw new Win32Exception(checked((int)status), $"Read security descriptor for {path}");
        try
        {
            uint length = GetSecurityDescriptorLength(sdPtr);
            if (length == 0 || length > 1024 * 1024)
                throw new IOException($"Invalid security descriptor length for {path}.");
            byte[] bytes = new byte[length];
            Marshal.Copy(sdPtr, bytes, 0, bytes.Length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        finally
        {
            _ = LocalFree(sdPtr);
        }
    }

    public static void CheckTreePath(string root, string path)
    {
        string full = Path.GetFullPath(path);
        string rootFull = Path.GetFullPath(root);
        string prefix = Path.TrimEndingDirectorySeparator(rootFull) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !full.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Protected path escapes root.");
        for (string? current = full; current != null && (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
             current.Equals(rootFull, StringComparison.OrdinalIgnoreCase)); current = Path.GetDirectoryName(current))
        {
            // File.GetAttributes distinguishes access denied from nonexistent paths and detects dangling reparse points.
            try { _ = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            Check(current);
        }
    }

    public static void CheckTree(string root, bool skipServiceData = true)
    {
        Check(root);
        CheckTreeChildren(root, skipServiceData);
    }

    private static void CheckTreeChildren(string root, bool skipServiceData)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (skipServiceData && Path.GetFileName(entry).Equals("ServiceData", StringComparison.OrdinalIgnoreCase)) continue;
            Check(entry);
            if (Directory.Exists(entry)) CheckTreeChildren(entry, skipServiceData: false);
        }
    }

    public static void CheckPrivateTree(string root)
    {
        CheckPrivateDirectory(root);
        CheckPrivateTreeChildren(root);
    }

    private static void CheckPrivateTreeChildren(string root)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
        {
            CheckPrivate(entry);
            if (Directory.Exists(entry)) CheckPrivateTreeChildren(entry);
        }
    }

    public static void CheckInstall(string root)
    {
        if (!root.Equals(InstallRoot, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("Unexpected installation root.");
        for (string? parent = Path.GetDirectoryName(ProgramFiles); parent != null; parent = Path.GetDirectoryName(parent))
            CheckAccess(parent, privateOnly: false, ancestorOnly: true, requireProtectedDacl: false, requireDirectory: true);
        Check(ProgramFiles);
        Check(Path.Combine(ProgramFiles, "Proton"));
        Check(root);
    }

    public static void CreatePrivateDirectory(string path)
    {
        if (ExistsRaw(path)) throw new IOException($"Protected directory already exists: {path}");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(Administrators);
        foreach (var sid in new[] { Administrators, System })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        CheckPrivateDirectory(path);
    }

    public static void CheckSingleLink(string path)
    {
        using var handle = OpenProtectedHandle(Path.GetFullPath(path));
        CheckSingleLink(handle, path);
    }

    public static void CheckSingleLink(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Query file link count for {path}");
        if ((info.Attributes & FileAttributeReparsePoint) != 0)
            throw new IOException($"Reparse point rejected: {path}");
        if ((info.Attributes & FileAttributeDirectory) != 0)
            throw new IOException($"Expected regular file: {path}");
        if (info.NumberOfLinks != 1)
            throw new IOException($"Hard-linked file rejected: {path}");
    }

    public static string GetFinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        while (true)
        {
            uint result = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (result == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Resolve canonical executable path");
            if (result < buffer.Capacity)
                return buffer.ToString(0, (int)result);
            buffer.EnsureCapacity(checked((int)result + 1));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileAttributesW(string fileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint cchFilePath, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(
        SafeFileHandle handle,
        uint objectType,
        uint securityInfo,
        out IntPtr sidOwner,
        out IntPtr sidGroup,
        out IntPtr dacl,
        out IntPtr sacl,
        out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr securityDescriptor);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
