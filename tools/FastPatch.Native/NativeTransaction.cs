using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace ProtonVPN.FastPatch.Native;

// Durable, administrator-owned write-ahead journal. No destination is modified
// until all rollback bytes and the complete journal have been flushed.
internal sealed class NativeTransaction
{
    private readonly string root, stateRoot, journalPath;
    private JsonObject journal;
    public string Version => Payload.Required(journal, "version");
    public bool ClientWasRunning => journal["client"]!.GetValue<bool>();
    public bool Committed => Payload.Required(journal, "phase") == "committed";
    public bool IsNegotiating => Payload.Required(journal, "phase") == "negotiating";
    public bool NeedsFileRollback => Payload.Required(journal, "phase") == "applying";
    public bool RequiresPersistentProtection => journal["protectedMaintenance"]?.GetValue<bool>() == true;
    public string[] RunningServices => journal["services"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    private string Snapshot => Paths.Under(stateRoot, "backup-" + Payload.Required(journal, "id"));

    private NativeTransaction(string root, string stateRoot, JsonObject journal)
    {
        this.root = root;
        this.stateRoot = stateRoot;
        journalPath = Paths.Under(stateRoot, "pending.json");
        this.journal = journal;
        Validate();
    }

    public static NativeTransaction? Open(string root, string stateRoot)
    {
        ProtectedPaths.CheckPrivateDirectory(stateRoot);
        string file = Paths.Under(stateRoot, "pending.json");
        if (!ProtectedPaths.ExistsRaw(file)) return null;
        ProtectedPaths.CheckPrivate(file);
        return new(root, stateRoot, JsonNode.Parse(File.ReadAllText(file))!.AsObject());
    }

    public static NativeTransaction Begin(string root, string stateRoot, string version, string[] services, bool client, bool negotiating = false)
    {
        if (Open(root, stateRoot) != null) throw new IOException("A pending native transaction must be recovered first.");
        var value = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("N"), ["version"] = version, ["phase"] = negotiating ? "negotiating" : "preparing",
            ["protectedMaintenance"] = false,
            ["client"] = client, ["services"] = new JsonArray(services.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["entries"] = new JsonArray(), ["directories"] = new JsonArray()
        };
        var tx = new NativeTransaction(root, stateRoot, value);
        ProtectedPaths.CreatePrivateDirectory(tx.Snapshot);
        tx.Save();
        return tx;
    }

    public void RecordMaintenance(string[] services, bool verified)
    {
        if (!IsNegotiating) throw new InvalidOperationException("Maintenance negotiation is not pending.");
        journal["services"] = new JsonArray(services.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        journal["protectedMaintenance"] = verified;
        journal["phase"] = "preparing";
        Save();
    }

    private void Validate()
    {
        if (!Guid.TryParseExact(Payload.Required(journal, "id"), "N", out _) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Version, @"^\d+\.\d+\.\d+(\.\d+)?$") ||
            Payload.Required(journal, "phase") is not ("negotiating" or "preparing" or "applying" or "committed"))
            throw new InvalidDataException("Invalid native recovery journal.");
        if (IsNegotiating && (journal["entries"]!.AsArray().Count != 0 || journal["directories"]!.AsArray().Count != 0))
            throw new InvalidDataException("Negotiation journal must not contain file changes.");
        if (journal["protectedMaintenance"] is not null)
            _ = RequiresPersistentProtection;
        if (RunningServices.Any(s => s != VpnServices.Main && s != VpnServices.WireGuard))
            throw new InvalidDataException("Invalid service in journal.");
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in journal["entries"]!.AsArray())
        {
            var entry = node!.AsObject();
            string relative = Paths.Relative(Payload.Required(entry, "path"));
            if (!unique.Add(relative) || !Allowed(relative, false)) throw new InvalidDataException("Invalid recovery path.");
            _ = ReadHash(entry, "new");
            if (entry["old"] != null)
            {
                _ = ReadHash(entry, "old");
                if (entry["oldAcl"] is not JsonValue acl || !acl.TryGetValue<string>(out var sddl))
                    throw new InvalidDataException("Recovery journal lacks original file permissions.");
                _ = new RawSecurityDescriptor(sddl);
            }
        }
        foreach (var node in journal["directories"]!.AsArray())
            if (!Allowed(Paths.Relative(node!.GetValue<string>()), true))
                throw new InvalidDataException("Invalid recovery directory.");
    }
    private bool Allowed(string relative, bool directory)
    {
        if (!directory && relative.Equals("ProtonVPN.Launcher.exe", StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = "v" + Version + "/";
        if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        string tail = relative[prefix.Length..];
        return !tail.Split('/')[0].Equals("ServiceData", StringComparison.OrdinalIgnoreCase)
            && !tail.Split('/')[0].Equals("Tools", StringComparison.OrdinalIgnoreCase);
    }
    private static string ReadHash(JsonObject entry, string key)
    {
        string hash = Payload.Required(entry, key);
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid journal hash.");
        return hash;
    }

    private void Save()
    {
        Validate();
        ProtectedPaths.CheckPrivateDirectory(stateRoot);
        string temp = Paths.Under(stateRoot, "journal-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteBytes(temp, Encoding.UTF8.GetBytes(journal.ToJsonString()));
            if (ProtectedPaths.ExistsRaw(journalPath)) ProtectedPaths.CheckPrivate(journalPath);
            MoveDurable(temp, journalPath);
            ProtectedPaths.CheckPrivate(journalPath);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static void MoveDurable(string source, string destination)
    {
        if (!MoveFileExW(source, destination, 0x1 | 0x8))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Publish recovery journal");
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existing, string destination, uint flags);

    private static void WriteBytes(string path, byte[] data)
    {
        using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data);
        file.Flush(true);
    }

    public void Prepare(CopyPlan plan)
    {
        if (Payload.Required(journal, "phase") != "preparing") throw new InvalidOperationException("Transaction already prepared.");
        var entries = new JsonArray();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Changed)
        {
            if (!Allowed(item.Relative, false)) throw new IOException($"Invalid transaction path: {item.Relative}");
            ProtectedPaths.CheckTreePath(root, item.Destination);
            if (item.Existed != File.Exists(item.Destination)) throw new IOException("Destination existence changed during planning.");
            string? old = null, oldAcl = null;
            if (item.Existed)
            {
                SafeFileHandle handle = OpenDestinationExclusive(item.Destination, item.Relative);
                FileStream? input = null;
                try
                {
                    ProtectedPaths.CheckHandle(handle, item.Destination, privateOnly: false, ancestorOnly: false);
                    oldAcl = ProtectedPaths.ReadDaclSddl(handle, item.Destination);
                    string snapshot = Paths.Under(Snapshot, item.Relative);
                    EnsurePrivateDirectoryTree(Snapshot, Path.GetDirectoryName(snapshot)!);
                    input = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 65536, isAsync: false);
                    using (var output = File.Open(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        input.CopyTo(output);
                        output.Flush(true);
                    }
                    ProtectedPaths.CheckPrivate(snapshot);
                    old = Hashing.File(snapshot);
                    input.Position = 0;
                    if (!Hashing.Equal(old, Hashing.Stream(input))) throw new IOException("Snapshot verification failed.");
                }
                finally
                {
                    if (input != null) input.Dispose();
                    else handle.Dispose();
                }
            }
            for (string? parent = Path.GetDirectoryName(item.Destination); parent != null && !Directory.Exists(parent); parent = Path.GetDirectoryName(parent))
                dirs.Add(Path.GetRelativePath(root, parent).Replace('\\', '/'));
            string temporary = StagingPath(item.Destination);
            if (ProtectedPaths.ExistsRaw(temporary))
                throw new IOException("Unexpected transaction staging path.");
            entries.Add((JsonNode)new JsonObject { ["path"] = item.Relative, ["old"] = old, ["oldAcl"] = oldAcl, ["new"] = item.Hash });
        }
        journal["entries"] = entries;
        journal["directories"] = new JsonArray(dirs.OrderBy(x => x.Length).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        journal["phase"] = "applying";
        Save();
    }

    public void Apply(CopyPlan plan, Action<int>? after = null)
    {
        if (Payload.Required(journal, "phase") != "applying") throw new InvalidOperationException("Journal not prepared.");
        int count = 0;
        var entries = journal["entries"]!.AsArray();
        if (entries.Count != plan.Changed.Count) throw new InvalidDataException("Plan differs from journal.");
        foreach (var item in plan.Changed)
        {
            var entry = entries[count]!.AsObject();
            if (Payload.Required(entry, "path") != item.Relative || !Hashing.Equal(ReadHash(entry, "new"), item.Hash))
                throw new InvalidDataException("Plan differs from journal.");
            string? old = entry["old"]?.GetValue<string>();
            string? oldAcl = entry["oldAcl"]?.GetValue<string>();
            AssertCurrent(item.Destination, old);
            if (oldAcl != null && !EquivalentAcl(ReadAcl(item.Destination), oldAcl))
                throw new IOException("Destination permissions changed unexpectedly.");
            using var input = item.Open();
            Replace(item.Destination, input, item.Hash, old != null, oldAcl);
            count++;
            after?.Invoke(count);
            if (count % 25 == 0 || count == entries.Count) Console.WriteLine($"Installed {count}/{entries.Count} changed files.");
        }
        journal["phase"] = "committed";
        Save();
    }

    private void AssertCurrent(string destination, string? hash)
    {
        ProtectedPaths.CheckTreePath(root, destination);
        if (hash == null ? File.Exists(destination) : !File.Exists(destination) || !Hashing.Equal(Hashing.File(destination), hash))
            throw new IOException($"Destination changed unexpectedly: {destination}");
    }
    private static string ReadAcl(string path) => new FileInfo(path)
        .GetAccessControl(AccessControlSections.Access)
        .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    // Windows can recompute inherited ACEs on a new file. Compare the
    // access rules, not the textual SDDL or the inherited bit of an ACE.
    // Preserve DACL protection and deny ordering; only all-allow DACLs
    // may be compared without regard to order.
    private static bool EquivalentAcl(string actual, string expected)
    {
        var a = new RawSecurityDescriptor(actual);
        var b = new RawSecurityDescriptor(expected);
        if ((a.ControlFlags & ControlFlags.DiscretionaryAclProtected) !=
            (b.ControlFlags & ControlFlags.DiscretionaryAclProtected)) return false;
        if (a.DiscretionaryAcl is null || b.DiscretionaryAcl is null) return false;
        string[] Keys(RawAcl acl) => acl.Cast<GenericAce>().Select(AceKey).ToArray();
        var x = Keys(a.DiscretionaryAcl);
        var y = Keys(b.DiscretionaryAcl);
        if (AllAllow(a.DiscretionaryAcl) && AllAllow(b.DiscretionaryAcl))
            return x.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(y.OrderBy(k => k, StringComparer.Ordinal));
        return x.SequenceEqual(y);
    }

    private static string AceKey(GenericAce ace)
    {
        byte[] data = new byte[ace.BinaryLength];
        ace.GetBinaryForm(data, 0);
        data[1] &= unchecked((byte)~(byte)AceFlags.Inherited);
        return Convert.ToHexString(data);
    }

    private static bool AllAllow(RawAcl acl) => acl.Cast<GenericAce>().All(ace =>
        ace is CommonAce common && common.AceQualifier == AceQualifier.AccessAllowed && !common.IsCallback);

    internal static void RestoreAcl(string path, string sddl)
    {
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
        var info = new FileInfo(path);
        info.SetAccessControl(security);
        string actual = ReadAcl(path);
        if (EquivalentAcl(actual, sddl)) return;
        // A previously inherited allow ACE can be absent after inheritance is
        // recalculated (e.g. after an administrative ACL reset). Restore only
        // missing inherited allow rules as explicit rules, never discard or
        // override an unexpected rule or reorder a DACL with deny ACEs.
        var want = new RawSecurityDescriptor(sddl);
        var have = new RawSecurityDescriptor(actual);
        if (want.DiscretionaryAcl is null || have.DiscretionaryAcl is null ||
            !AllAllow(want.DiscretionaryAcl) || !AllAllow(have.DiscretionaryAcl) ||
            (want.ControlFlags & ControlFlags.DiscretionaryAclProtected) !=
            (have.ControlFlags & ControlFlags.DiscretionaryAclProtected))
            throw new IOException($"File permissions did not round-trip: {path}");
        var missing = want.DiscretionaryAcl.Cast<GenericAce>().ToList();
        foreach (GenericAce ace in have.DiscretionaryAcl)
        {
            int index = missing.FindIndex(x => AceKey(x) == AceKey(ace));
            if (index < 0) throw new IOException($"Unexpected file permission: {path}");
            missing.RemoveAt(index);
        }
        var repaired = info.GetAccessControl(AccessControlSections.Access);
        foreach (GenericAce ace in missing)
        {
            if (ace is not CommonAce common || (ace.AceFlags & AceFlags.Inherited) == 0 ||
                (ace.AceFlags & ~AceFlags.Inherited) != AceFlags.None)
                throw new IOException($"Cannot restore inherited file permission: {path}");
            repaired.AddAccessRule(new FileSystemAccessRule(common.SecurityIdentifier,
                (FileSystemRights)common.AccessMask, AccessControlType.Allow));
        }
        info.SetAccessControl(repaired);
        if (!EquivalentAcl(ReadAcl(path), sddl))
            throw new IOException($"File permissions did not round-trip: {path}");
    }

    private static SafeFileHandle OpenDestinationExclusive(string destination, string relative)
    {
        const uint genericReadWriteAndReadControl = 0xC0020000u; // GENERIC_READ | GENERIC_WRITE | READ_CONTROL
        const uint openExisting = 3u;
        const uint fileFlagOpenReparsePoint = 0x00200000u;
        var handle = CreateFileW(destination, genericReadWriteAndReadControl, 0u, IntPtr.Zero, openExisting, fileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 32 or 33)
                throw new IOException($"Locked destination: {relative}. {RestartManager.Describe(destination)}", new Win32Exception(error));
            throw new Win32Exception(error, $"Open destination {relative}");
        }
        return handle;
    }

    private static void EnsurePrivateDirectoryTree(string privateRoot, string directory)
    {
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateRoot));
        string dirFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (dirFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            ProtectedPaths.CheckPrivateDirectory(rootFull);
            return;
        }
        string prefix = rootFull + Path.DirectorySeparatorChar;
        if (!dirFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Snapshot directory escapes private root.");
        ProtectedPaths.CheckPrivateDirectory(rootFull);
        string current = rootFull;
        foreach (string segment in dirFull[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current))
                Directory.CreateDirectory(current);
            ProtectedPaths.CheckPrivate(current);
        }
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

    private string StagingPath(string destination) => Path.Combine(Path.GetDirectoryName(destination)!,
        ".fp-" + Payload.Required(journal, "id")[..16] + "-" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(destination.ToUpperInvariant())))[..24]);

    private void RemoveStaging(string destination)
    {
        string temporary = StagingPath(destination);
        if (!File.Exists(temporary)) return;
        ProtectedPaths.CheckTreePath(root, temporary);
        File.Delete(temporary);
    }

    private void Replace(string destination, Stream source, string hash, bool existed, string? oldAcl)
    {
        ProtectedPaths.CheckTreePath(root, destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        ProtectedPaths.CheckTreePath(root, Path.GetDirectoryName(destination)!);
        // Stage alongside the destination so new files inherit the installation
        // directory's ACL, not the private backup directory's ACL. Existing files
        // receive their journaled ACL before publication.
        string temporary = StagingPath(destination);
        bool created = false;
        try
        {
            using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                source.CopyTo(output);
                output.Flush(true);
            }
            ProtectedPaths.Check(temporary);
            if (oldAcl != null) RestoreAcl(temporary, oldAcl);
            ProtectedPaths.Check(temporary);
            string expectedAcl = ReadAcl(temporary);
            if (!Hashing.Equal(Hashing.File(temporary), hash)) throw new IOException("Replacement hash mismatch.");
            if (!MoveFileExW(temporary, destination, (existed ? 0x1u : 0u) | 0x8u))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Publish {destination}");
            ProtectedPaths.Check(destination);
            if (!EquivalentAcl(ReadAcl(destination), expectedAcl)) throw new IOException("Installed file permissions mismatch.");
            if (!Hashing.Equal(Hashing.File(destination), hash)) throw new IOException("Installed hash mismatch.");
        }
        finally { if (created) RemoveStaging(destination); }
    }

    public void Rollback()
    {
        if (Committed) throw new InvalidOperationException("Committed transaction cannot be rolled back implicitly.");
        ProtectedPaths.CheckPrivateDirectory(Snapshot);
        foreach (var node in journal["entries"]!.AsArray().Reverse())
        {
            var entry = node!.AsObject();
            string relative = Payload.Required(entry, "path");
            string destination = Paths.Under(root, relative);
            ProtectedPaths.CheckTreePath(root, destination);
            RemoveStaging(destination);
            string? old = entry["old"]?.GetValue<string>();
            string? oldAcl = entry["oldAcl"]?.GetValue<string>();
            if (old == null)
            {
                // The destination was absent when journaled. Because publication is atomic,
                // any existing file here must match the journaled replacement hash.
                if (File.Exists(destination))
                {
                    if (!Hashing.Equal(Hashing.File(destination), ReadHash(entry, "new")))
                        throw new IOException($"Unexpected content during recovery: {relative}");
                    File.Delete(destination);
                }
                continue;
            }
            if (File.Exists(destination) && Hashing.Equal(Hashing.File(destination), old))
            {
                if (!EquivalentAcl(ReadAcl(destination), oldAcl!)) RestoreAcl(destination, oldAcl!);
                ProtectedPaths.Check(destination);
                continue;
            }
            if (File.Exists(destination) && !Hashing.Equal(Hashing.File(destination), ReadHash(entry, "new")))
                throw new IOException($"Unexpected content during recovery: {relative}");
            string snapshot = Paths.Under(Snapshot, relative);
            ProtectedPaths.CheckTreePath(Snapshot, snapshot);
            ProtectedPaths.CheckPrivate(snapshot);
            if (!Hashing.Equal(Hashing.File(snapshot), old)) throw new IOException($"Rollback hash mismatch: {relative}");
            using var input = File.Open(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read);
            Replace(destination, input, old, File.Exists(destination), oldAcl);
        }
        foreach (var node in journal["directories"]!.AsArray().Reverse())
        {
            string path = Paths.Under(root, node!.GetValue<string>());
            ProtectedPaths.CheckTreePath(root, path);
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        // Keep the durable journal until service restoration succeeds.
        journal["phase"] = "preparing";
        journal["entries"] = new JsonArray();
        journal["directories"] = new JsonArray();
        Save();
        Console.WriteLine("Native rollback verified.");
    }

    public void Finish()
    {
        ProtectedPaths.CheckPrivate(journalPath);
        ProtectedPaths.CheckPrivateDirectory(Snapshot);
        // Retain the completed journal with its snapshot, so a backup can be
        // inspected independently of the mutable installed manifest.
        string receipt = Paths.Under(Snapshot, "transaction-receipt.json");
        string receiptTemp = Paths.Under(Snapshot, "receipt-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteBytes(receiptTemp, Encoding.UTF8.GetBytes(journal.ToJsonString()));
            MoveDurable(receiptTemp, receipt);
            ProtectedPaths.CheckPrivate(receipt);
        }
        finally { if (File.Exists(receiptTemp)) File.Delete(receiptTemp); }
        File.Delete(journalPath);
        Console.WriteLine($"Verified rollback files retained in {Snapshot}");
    }
}
