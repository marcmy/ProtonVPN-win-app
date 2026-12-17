using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace ProtonVPN.FastPatch.Native;

internal static class NativeInstaller
{
    private const string WorkerArgument = "--install-worker";
    private const string MutexName = @"Global\ProtonVPNCustomPatchInstaller";
    public static int Run(bool worker)
    {
        // Only an embedded payload can reach the elevation boundary.
        using Stream archive = Assembly.GetExecutingAssembly().GetManifestResourceStream("FastPatch.payload.zip")
            ?? throw new InvalidOperationException("Live installation requires a self-contained installer with an embedded payload.");
        using var payload = new Payload(archive);
        if (!ProtectedPaths.Elevated())
        {
            if (worker) throw new UnauthorizedAccessException("The installer worker requires elevation.");
            // Fail early without a UAC prompt for unsupported installation ACLs.
            ProtectedPaths.CheckInstall(ProtectedPaths.InstallRoot);
            Console.WriteLine($"Validated {payload.Files.Count} files for Proton VPN {payload.Version}.");
            string executable = Environment.ProcessPath ?? throw new IOException("Cannot identify the installer executable.");
            // Keep the executable open without write/delete sharing while elevation runs.
            using var pin = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var process = Process.Start(new ProcessStartInfo(executable, WorkerArgument)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = ProtectedPaths.ProgramFiles
            }) ?? throw new IOException("Could not start elevated installer.");
            process.WaitForExit();
            int code = process.ExitCode;
            if (code is 10 or 11)
            {
                string versionRoot = Path.Combine(ProtectedPaths.InstallRoot, "v" + payload.Version);
                string client = Path.Combine(versionRoot, "ProtonVPN.Client.exe");
                try
                {
                    if (!VpnProcesses.IsClientRunning(versionRoot))
                    {
                        using var restarted = Process.Start(new ProcessStartInfo(client) { UseShellExecute = false,
                            WorkingDirectory = versionRoot }) ?? throw new IOException("Client process did not start.");
                        // Distinguish an immediately crashing UI from successful patching.
                        if (restarted.WaitForExit(5000) && !VpnProcesses.IsClientRunning(versionRoot))
                            throw new IOException($"Client exited with code {restarted.ExitCode}.");
                    }
                    if (!VpnProcesses.IsClientRunning(versionRoot))
                        throw new IOException("No running client found after restart.");
                    Console.WriteLine("Proton VPN client restarted under the original user account.");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Could not restart the unelevated client: {ex.Message}");
                    return code == 10 ? 2 : 1;
                }
                return code == 10 ? 0 : 1;
            }
            return code;
        }
        int result = InstallElevated(payload);
        if (!worker && result is 10 or 11)
        {
            Console.WriteLine("Restart Proton VPN from your normal desktop session.");
            return result == 10 ? 0 : 1;
        }
        return result;
    }

    private static int InstallElevated(Payload payload)
    {
        string root = ProtectedPaths.InstallRoot;
        // This rejects non-admin-writable installations rather than changing their permissions.
        ProtectedPaths.CheckInstall(root);
        string state = Path.Combine(ProtectedPaths.ProgramFiles, ".ProtonVPNNativeFastPatch");
        using var mutex = new Mutex(false, MutexName);
        bool owns = false;
        try
        {
            try { owns = mutex.WaitOne(0); } catch (AbandonedMutexException) { owns = true; }
            if (!owns) throw new IOException("Another Proton VPN patch installation is already active.");
            if (!Directory.Exists(state)) ProtectedPaths.CreatePrivateDirectory(state);
            ProtectedPaths.CheckPrivate(state);
            string logPath = Paths.Under(state, "install-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".log");
            using var logFile = new StreamWriter(File.Open(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            var oldOut = Console.Out;
            var oldError = Console.Error;
            try
            {
                Console.SetOut(new Tee(oldOut, logFile));
                Console.SetError(new Tee(oldError, logFile));
                Console.WriteLine($"Native FastPatch log: {logPath}");
                return RunTransaction(payload, root, state);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Native installation stopped: {ex.Message}");
                return 1;
            }
            finally { Console.SetOut(oldOut); Console.SetError(oldError); }
        }
        finally { if (owns) mutex.ReleaseMutex(); }
    }

    private static int RunTransaction(Payload payload, string root, string state)
    {
        // Recover an interrupted transaction before installing anything else.
        var prior = NativeTransaction.Open(root, state);
        bool restartClient = false;
        if (prior != null)
        {
            Console.WriteLine($"Recovering pending transaction for {prior.Version}...");
            string oldVersion = Paths.Under(root, "v" + prior.Version);
            ProtectedPaths.CheckTree(oldVersion);
            using var recoveryServices = new VpnServices(oldVersion);
            if (!prior.Committed)
            {
                _ = VpnProcesses.Stop(root, prior.Version, false);
                recoveryServices.Stop();
                _ = VpnProcesses.Stop(root, prior.Version, true);
                prior.Rollback();
            }
            recoveryServices.Restore(prior.RunningServices);
            restartClient = prior.ClientWasRunning && prior.Version == payload.Version;
            prior.Finish();
        }

        string versionRoot = Paths.Under(root, "v" + payload.Version);
        ProtectedPaths.CheckTree(versionRoot);
        string launcher = Paths.Under(root, "ProtonVPN.Launcher.exe");
        ProtectedPaths.Check(launcher);
        using var services = new VpnServices(versionRoot);
        restartClient |= VpnProcesses.IsClientRunning(versionRoot);
        var running = services.Running();

        var maintenanceCoordinator = new MaintenanceCoordinator(new WindowsMaintenanceTransport(services), new WfpVerifier());
        MaintenancePreparationResult maintenance = maintenanceCoordinator.PrepareBeforeStop(versionRoot, running);
        Console.WriteLine(maintenance.StatusSummary);
        if (maintenance.ShouldAbort)
        {
            Console.Error.WriteLine(maintenance.AbortReason ?? "Maintenance shutdown verification failed.");
            return 1;
        }

        if (maintenance.TunnelWasTornDownForMaintenance)
        {
            // Avoid restarting an orphaned WireGuard tunnel service before the client reconnects cleanly.
            running = running
                .Where(name => !name.Equals(VpnServices.WireGuard, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        var tx = NativeTransaction.Begin(root, state, payload.Version, running, restartClient);
        try
        {
            _ = VpnProcesses.Stop(root, payload.Version, false);
            services.Stop();
            _ = VpnProcesses.Stop(root, payload.Version, true);
            var plan = PatchEngine.Plan(payload, root);
            Console.WriteLine($"Plan: {plan.Changed.Count} changed/new; {plan.Unchanged} byte-identical.");
            tx.Prepare(plan);
            tx.Apply(plan);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Installation failed: {ex.Message}");
            try
            {
                // Reload the durable state instead of trusting an in-memory commit flag.
                var pending = NativeTransaction.Open(root, state) ?? throw new IOException("Recovery journal is missing.");
                if (!pending.Committed)
                {
                    _ = VpnProcesses.Stop(root, payload.Version, false);
                    services.Stop();
                    _ = VpnProcesses.Stop(root, payload.Version, true);
                    pending.Rollback();
                }
                services.Restore(pending.RunningServices);
                pending.Finish();
            }
            catch (Exception recovery)
            {
                Console.Error.WriteLine($"Automatic recovery failed: {recovery.Message}. The protected journal and backups were retained. Do not start VPN manually.");
                return 1;
            }
            return restartClient ? 11 : 1;
        }
        // A restart failure leaves the committed journal available for retry.
        services.Restore(tx.RunningServices);
        tx.Finish();
        PruneBackups(state);
        Console.WriteLine("Native Proton VPN FastPatch installed successfully.");
        return restartClient ? 10 : 0;
    }

    private static void PruneBackups(string state)
    {
        try
        {
            foreach (string folder in Directory.GetDirectories(state, "backup-*")
                .Where(p => Guid.TryParseExact(Path.GetFileName(p)[7..], "N", out _))
                .OrderByDescending(Directory.GetCreationTimeUtc).Skip(3))
            {
                ProtectedPaths.CheckTree(folder, skipServiceData: false);
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"Backup retention warning: {ex.Message}"); }
    }

    private sealed class Tee(TextWriter first, TextWriter second) : TextWriter
    {
        public override Encoding Encoding => first.Encoding;
        public override void Write(char value) { first.Write(value); second.Write(value); }
        public override void Write(string? value) { first.Write(value); second.Write(value); }
        public override void WriteLine(string? value) { first.WriteLine(value); second.WriteLine(value); }
        public override void Flush() { first.Flush(); second.Flush(); }
    }
}
