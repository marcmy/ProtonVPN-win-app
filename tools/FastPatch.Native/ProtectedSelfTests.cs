using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;

namespace ProtonVPN.FastPatch.Native;

internal static class ProtectedSelfTests
{
    public static void Run()
    {
        if (!ProtectedPaths.Elevated()) throw new UnauthorizedAccessException("Protected self-tests require elevation.");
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
            File.WriteAllText(existing, "old");
            ProtectedPaths.CheckTree(root);
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes("new");
            byte[] added = System.Text.Encoding.UTF8.GetBytes("added");
            var plan = new CopyPlan([
                new("v5.1.10/Changed.dll", existing, Hashing.Bytes(bytes), () => new MemoryStream(bytes), true),
                new("v5.1.10/new/New.dll", newFile, Hashing.Bytes(added), () => new MemoryStream(added), false)
            ], 0);
            var tx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
            tx.Prepare(plan);
            Reject(() => tx.Apply(plan, n => { if (n == 2) throw new IOException("Injected interruption"); }), "Injected interruption");
            // Simulate a new process reading persisted state rather than in-memory state.
            var recovery = NativeTransaction.Open(root, state) ?? throw new IOException("Missing durable journal.");
            if (recovery.Committed) throw new IOException("Premature commit.");
            recovery.Rollback();
            recovery.Finish();
            Check(File.ReadAllText(existing) == "old" && !Directory.Exists(Path.GetDirectoryName(newFile)), "Recovery did not restore original files.");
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
            recovery.Rollback();
            recovery.Finish();
            Check(File.ReadAllText(existing) == "old" && !File.Exists(newFile), "Recovery after process exit failed.");
            tx = NativeTransaction.Begin(root, state, "5.1.10", [], false);
            tx.Prepare(plan);
            tx.Apply(plan);
            recovery = NativeTransaction.Open(root, state) ?? throw new IOException("Missing committed journal.");
            Check(recovery.Committed && File.ReadAllText(existing) == "new" && File.ReadAllText(newFile) == "added", "Committed transaction invalid.");
            recovery.Finish();

            string hardLink = Path.Combine(version, "link.dll");
            if (!CreateHardLinkW(hardLink, existing, IntPtr.Zero)) throw new IOException("Unable to create hardlink test fixture.");
            Reject(() => ProtectedPaths.Check(existing), "Hard link");
            File.Delete(hardLink);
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
            ProtectedPaths.Check(fixture);
            Directory.Delete(fixture, recursive: true);
        }
    }
    public static void CrashWorker(string id)
    {
        if (!ProtectedPaths.Elevated() || !Guid.TryParseExact(id, "N", out _))
            throw new UnauthorizedAccessException("Invalid protected crash-test fixture.");
        string fixture = Path.Combine(ProtectedPaths.ProgramFiles, ".FastPatchTest-" + id);
        ProtectedPaths.CheckPrivate(fixture);
        string root = Path.Combine(fixture, "install"), state = Path.Combine(fixture, "state");
        ProtectedPaths.CheckPrivate(root);
        ProtectedPaths.CheckPrivate(state);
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
}
