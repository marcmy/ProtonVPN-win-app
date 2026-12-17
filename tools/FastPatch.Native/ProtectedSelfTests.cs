using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;

namespace ProtonVPN.FastPatch.Native;

internal static class ProtectedSelfTests
{
    public static void Run()
    {
        if (!ProtectedPaths.Elevated()) throw new UnauthorizedAccessException("Protected self-tests require elevation.");
        SelfTests.RunCoreTests();
        ProtectedPaths.Check(ProtectedPaths.ProgramFiles);
        string fixture = Path.Combine(ProtectedPaths.ProgramFiles, ".FastPatchTest-" + Guid.NewGuid().ToString("N"));
        ProtectedPaths.CreatePrivateDirectory(fixture);
        try
        {
            string root = Path.Combine(fixture, "install");
            string state = Path.Combine(fixture, "state");
            ProtectedPaths.CreatePrivateDirectory(root);
            ProtectedPaths.CreatePrivateDirectory(state);
            string version = Path.Combine(root, "v5.1.10");
            Directory.CreateDirectory(version);
            string existing = Path.Combine(version, "Changed.dll");
            string newFile = Path.Combine(version, "new", "New.dll");
            // Model a real Program Files installation: users can read version
            // files but never modify them, while the rollback directory is private.
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var versionInfo = new DirectoryInfo(version);
            var versionAcl = versionInfo.GetAccessControl();
            versionAcl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            versionInfo.SetAccessControl(versionAcl);
            File.WriteAllText(existing, "old");
            var existingInfo = new FileInfo(existing);
            var explicitAcl = existingInfo.GetAccessControl();
            explicitAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
            existingInfo.SetAccessControl(explicitAcl);
            string initialAcl = ReadAcl(existing);
            ProtectedPaths.CheckTree(root);
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes("new");
            byte[] added = System.Text.Encoding.UTF8.GetBytes("added");
            var plan = new CopyPlan([
                new("v5.1.10/Changed.dll", existing, Hashing.Bytes(bytes), () => new MemoryStream(bytes), true),
                new("v5.1.10/new/New.dll", newFile, Hashing.Bytes(added), () => new MemoryStream(added), false)
            ], 0);

            // A worker can disappear before the maintenance acknowledgement is recorded.
            // The journal must already retain restart intent without claiming any file mutation.
            var negotiating = NativeTransaction.Begin(root, state, "5.1.10",
                [VpnServices.Main, VpnServices.WireGuard], true, negotiating: true);
            var negotiationRecovery = NativeTransaction.Open(root, state) ?? throw new IOException("Missing pre-maintenance journal.");
            Check(negotiationRecovery.IsNegotiating && negotiationRecovery.ClientWasRunning &&
                !negotiationRecovery.NeedsFileRollback && !negotiationRecovery.RequiresPersistentProtection,
                "Maintenance restart intent was not durable before shutdown.");
            negotiationRecovery.RecordMaintenance([VpnServices.Main], true);
            negotiationRecovery = NativeTransaction.Open(root, state) ?? throw new IOException("Missing maintenance journal.");
            Check(!negotiationRecovery.IsNegotiating && !negotiationRecovery.NeedsFileRollback &&
                negotiationRecovery.RequiresPersistentProtection && negotiationRecovery.RunningServices.SequenceEqual([VpnServices.Main]),
                "Maintenance acknowledgement or protection requirement was not durable.");
            negotiationRecovery.Finish();
            Check(File.ReadAllText(existing) == "old" && !File.Exists(newFile), "Negotiation recovery modified destination files.");

            // Handle-based Check succeeds on exclusively locked files while Prepare rejects with lock diagnostics.
            using (File.Open(existing, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ProtectedPaths.Check(existing);
                var lockedTx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
                Reject(() => lockedTx.Prepare(plan), "Locked destination during Prepare");
                lockedTx.Rollback();
                lockedTx.Finish();
            }

            // Private directory check must reject unprotected inheritance even when only Admins/SYSTEM are present.
            string inheritedPrivate = Path.Combine(state, "inherited-child");
            Directory.CreateDirectory(inheritedPrivate);
            ProtectedPaths.CheckPrivate(inheritedPrivate);
            Reject(() => ProtectedPaths.CheckPrivateDirectory(inheritedPrivate), "Unprotected private directory inheritance");
            Directory.Delete(inheritedPrivate);

            var tx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
            tx.Prepare(plan);
            Reject(() => tx.Apply(plan, n => { if (n == 2) throw new IOException("Injected interruption"); }), "Injected interruption");
            // Simulate a new process reading persisted state rather than in-memory state.
            var recovery = NativeTransaction.Open(root, state) ?? throw new IOException("Missing durable journal.");
            if (recovery.Committed) throw new IOException("Premature commit.");
            // Rollback must refuse to delete a new file if unexpected content replaced it.
            File.WriteAllText(newFile, "unexpected");
            Reject(() => recovery.Rollback(), "Unexpected content on new file during rollback");
            File.WriteAllBytes(newFile, added);
            recovery.Rollback();
            recovery.Finish();
            Check(File.ReadAllText(existing) == "old" && !Directory.Exists(Path.GetDirectoryName(newFile)), "Recovery did not restore original files.");
            Check(ReadAcl(existing) == initialAcl, "Rollback lost original file ACL.");

            // Protected DACL (D:P) and explicit Deny-before-Allow ACE preservation across commit and rollback.
            string protectedDeny = Path.Combine(version, "ProtectedDeny.dll");
            File.WriteAllText(protectedDeny, "deny-old");
            var pdInfo = new FileInfo(protectedDeny);
            var pdAcl = new FileSecurity();
            pdAcl.SetAccessRuleProtection(true, false);
            pdAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null),
                FileSystemRights.Write, AccessControlType.Deny));
            pdAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            pdAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            pdAcl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            pdInfo.SetAccessControl(pdAcl);
            string initialPdAcl = ReadAcl(protectedDeny);
            ProtectedPaths.Check(protectedDeny);
            byte[] pdNew = System.Text.Encoding.UTF8.GetBytes("deny-new");
            var pdPlan = new CopyPlan([
                new("v5.1.10/ProtectedDeny.dll", protectedDeny, Hashing.Bytes(pdNew), () => new MemoryStream(pdNew), true)
            ], 0);
            tx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
            tx.Prepare(pdPlan);
            Reject(() => tx.Apply(pdPlan, _ => throw new IOException("Force rollback of protected deny file")), "Protected deny rollback");
            recovery = NativeTransaction.Open(root, state) ?? throw new IOException("Missing journal for protected deny rollback.");
            recovery.Rollback();
            recovery.Finish();
            Check(File.ReadAllText(protectedDeny) == "deny-old" && ReadAcl(protectedDeny) == initialPdAcl &&
                new FileInfo(protectedDeny).GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected,
                "Rollback lost protected DACL or Deny ACE ordering.");
            tx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
            tx.Prepare(pdPlan);
            tx.Apply(pdPlan);
            tx.Finish();
            Check(File.ReadAllText(protectedDeny) == "deny-new" && ReadAcl(protectedDeny) == initialPdAcl &&
                new FileInfo(protectedDeny).GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected,
                "Commit lost protected DACL or Deny ACE ordering.");
            File.Delete(protectedDeny);

            tx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
            tx.Prepare(plan);
            string id = Path.GetFileName(fixture)[".FastPatchTest-".Length..];
            using (var worker = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Environment.ProcessPath!, "--self-test-crash-worker " + id) { UseShellExecute = false })
                ?? throw new IOException("Unable to start crash worker."))
            {
                if (!worker.WaitForExit(30000)) { worker.Kill(); throw new IOException("Crash worker timed out."); }
                Check(worker.ExitCode == 42, "Crash worker did not exit at the injection point.");
            }
            recovery = NativeTransaction.Open(root, state) ?? throw new IOException("Interrupted worker lost journal.");
            Check(!recovery.Committed && File.ReadAllText(existing) == "new" && File.Exists(newFile), "Crash worker did not apply files.");
            Check(ReadAcl(existing) == initialAcl && UserReadable(newFile, users), "Interrupted replacement lost readable ACL.");
            recovery.Rollback();
            recovery.Finish();
            Check(File.ReadAllText(existing) == "old" && !File.Exists(newFile), "Recovery after process exit failed.");
            Check(ReadAcl(existing) == initialAcl, "Crash recovery lost original file ACL.");
            tx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
            tx.Prepare(plan);
            tx.Apply(plan);
            recovery = NativeTransaction.Open(root, state) ?? throw new IOException("Missing committed journal.");
            Check(recovery.Committed && File.ReadAllText(existing) == "new" && File.ReadAllText(newFile) == "added", "Committed transaction invalid.");
            recovery.Finish();
            Check(ReadAcl(existing) == initialAcl, "Committed replacement lost original file ACL.");
            Check(UserReadable(newFile, users), "New file did not inherit user-readable ACL.");

            // Simulate a stale inherited allow ACE which Windows will not
            // recreate from the current parent. Preserve it explicitly.
            string stale = Path.Combine(version, "StaleAcl.dll");
            File.WriteAllText(stale, "test");
            var staleAcl = new RawSecurityDescriptor(ReadAcl(stale));
            var trustedInstaller = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
            staleAcl.DiscretionaryAcl!.InsertAce(staleAcl.DiscretionaryAcl.Count,
                new CommonAce(AceFlags.Inherited, AceQualifier.AccessAllowed,
                    (int)FileSystemRights.FullControl, trustedInstaller, false, null));
            NativeTransaction.RestoreAcl(stale, staleAcl.GetSddlForm(AccessControlSections.Access));
            Check(new FileInfo(stale).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(trustedInstaller) &&
                    rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl),
                "Stale inherited TrustedInstaller grant was lost.");
            ProtectedPaths.Check(stale);

            // Hard links must be rejected.
            string hardLink = Path.Combine(version, "link.dll");
            if (!CreateHardLinkW(hardLink, existing, IntPtr.Zero)) throw new IOException("Unable to create hardlink test fixture.");
            Reject(() => ProtectedPaths.Check(existing), "Hard link");
            File.Delete(hardLink);

            // Reparse points (file symlink, dangling symlink, directory symlink) must be rejected without following.
            string fileSymLink = Path.Combine(version, "symlink.dll");
            if (!CreateSymbolicLinkW(fileSymLink, existing, 0)) throw new IOException("Unable to create file symlink fixture.");
            try
            {
                Reject(() => ProtectedPaths.Check(fileSymLink), "File symlink");
                Reject(() => ProtectedPaths.CheckTree(version), "Tree containing file symlink");
            }
            finally { File.Delete(fileSymLink); }

            string danglingLink = Path.Combine(version, "dangling.dll");
            if (!CreateSymbolicLinkW(danglingLink, Path.Combine(version, "does-not-exist.dll"), 0))
                throw new IOException("Unable to create dangling symlink fixture.");
            try
            {
                Check(ProtectedPaths.ExistsRaw(danglingLink), "ExistsRaw failed to detect dangling symlink.");
                Reject(() => ProtectedPaths.Check(danglingLink), "Dangling file symlink");
            }
            finally { File.Delete(danglingLink); }

            string dirSymLink = Path.Combine(version, "dirlink");
            if (!CreateSymbolicLinkW(dirSymLink, version, 1)) throw new IOException("Unable to create directory symlink fixture.");
            try
            {
                Reject(() => ProtectedPaths.Check(dirSymLink), "Directory symlink");
                Reject(() => ProtectedPaths.CheckTree(version), "Tree containing directory symlink");
            }
            finally { Directory.Delete(dirSymLink); }

            string untrusted = Path.Combine(version, "untrusted");
            Directory.CreateDirectory(untrusted);
            var info = new DirectoryInfo(untrusted);
            var acl = info.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Modify, AccessControlType.Allow));
            info.SetAccessControl(acl);
            Reject(() => ProtectedPaths.Check(untrusted), "Non-admin writable directory");
            // Restore the private ACL before cleanup.
            acl.RemoveAccessRuleSpecific(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Modify, AccessControlType.Allow));
            info.SetAccessControl(acl);
            ProtectedPaths.Check(untrusted);
            Console.WriteLine(RestartManager.Describe(existing));
            Console.WriteLine("All protected native transaction tests passed.");
        }
        finally
        {
            // Only this privately owned fixture is removed.
            ProtectedPaths.CheckPrivateDirectory(fixture);
            Directory.Delete(fixture, recursive: true);
        }
    }

    public static void CrashWorker(string id)
    {
        if (!ProtectedPaths.Elevated() || !Guid.TryParseExact(id, "N", out _))
            throw new UnauthorizedAccessException("Invalid protected crash-test fixture.");
        string fixture = Path.Combine(ProtectedPaths.ProgramFiles, ".FastPatchTest-" + id);
        ProtectedPaths.CheckPrivateDirectory(fixture);
        string root = Path.Combine(fixture, "install"), state = Path.Combine(fixture, "state");
        ProtectedPaths.CheckPrivateDirectory(root);
        ProtectedPaths.CheckPrivateDirectory(state);
        string version = Path.Combine(root, "v5.1.10");
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes("new"), added = System.Text.Encoding.UTF8.GetBytes("added");
        var plan = new CopyPlan([
            new("v5.1.10/Changed.dll", Path.Combine(version, "Changed.dll"), Hashing.Bytes(bytes), () => new MemoryStream(bytes), true),
            new("v5.1.10/new/New.dll", Path.Combine(version, "new", "New.dll"), Hashing.Bytes(added), () => new MemoryStream(added), false)
        ], 0);
        var pending = NativeTransaction.Open(root, state) ?? throw new IOException("Missing crash-test journal.");
        pending.Apply(plan, n => { if (n == 2) Environment.Exit(42); });
        throw new IOException("Crash worker did not terminate.");
    }

    private static string ReadAcl(string path) => new FileInfo(path).GetAccessControl(AccessControlSections.Access)
        .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    private static bool UserReadable(string path, SecurityIdentifier users) => new FileInfo(path)
        .GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
        .Any(rule => rule.IdentityReference.Equals(users) && rule.AccessControlType == AccessControlType.Allow &&
            (rule.FileSystemRights & FileSystemRights.ReadData) != 0);

    private static void Check(bool condition, string text) { if (!condition) throw new IOException(text); }
    private static void Reject(Action action, string name)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        throw new IOException($"Expected rejection: {name}");
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string file, string existing, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateSymbolicLinkW(string symlinkFileName, string targetFileName, uint flags);
}
