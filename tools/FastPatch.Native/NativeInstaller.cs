using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace ProtonVPN.FastPatch.Native;

internal static class NativeInstaller
{

    private const string MutexName = @"Global\ProtonVPNCustomPatchInstaller";
    internal static bool ProgressOutputStalled { get; private set; }

    public static int Run(bool worker, bool interactive = false)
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
            // Pin the executable without write/delete sharing and elevate via its canonical local volume path
            // so a symlink/junction ancestor cannot be retargeted across the UAC boundary.
            using var pin = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            ProtectedPaths.CheckSingleLink(pin.SafeFileHandle, executable);
            string canonicalExecutable = NormalizeLocalCanonicalExecutablePath(ProtectedPaths.GetFinalPath(pin.SafeFileHandle));
            Paths.CheckAncestors(canonicalExecutable);
            using var relay = ProgressRelay.TryCreate();
            // With no relay, the same elevated worker runs silently and keeps its protected log.
            string workerArg = $"--install-worker-relay {relay?.Name ?? "unavailable"} {Environment.ProcessId}";
            using var process = Process.Start(new ProcessStartInfo(canonicalExecutable, workerArg)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = ProtectedPaths.ProgramFiles,
                WindowStyle = ProcessWindowStyle.Hidden
            }) ?? throw new IOException("Could not start elevated installer.");
            using var relayDeadline = new CancellationTokenSource();
            Task receive = relay is null ? Task.CompletedTask :
                Task.Run(() => relay.ReceiveAsync(process.Id, Console.Out, relayDeadline.Token));
            process.WaitForExit();
            int code = process.ExitCode;
            relayDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            bool incomplete = relay is null || !ProgressRelay.TryDrain(receive, TimeSpan.FromSeconds(3));
            if (!receive.IsCompleted)
            {
                // A blocked writer may hold the Console writer lock indefinitely.
                // Do not let that output sink delay restarting the original-session client.
                ProgressOutputStalled = true;
                Console.SetOut(TextWriter.Null);
                Console.SetError(TextWriter.Null);
            }
            if (code is 10 or 11)
            {
                string versionRoot = Path.Combine(ProtectedPaths.InstallRoot, "v" + payload.Version);
                string client = Path.Combine(versionRoot, "ProtonVPN.Client.exe");
                int currentSessionId = Process.GetCurrentProcess().SessionId;
                try
                {
                    ProtectedPaths.Check(client);
                    if (!VpnProcesses.IsClientRunning(versionRoot, currentSessionId))
                    {
                        using var restarted = Process.Start(new ProcessStartInfo(client) { UseShellExecute = false,
                            WorkingDirectory = versionRoot }) ?? throw new IOException("Client process did not start.");
                        // Distinguish an immediately crashing UI from successful patching.
                        if (restarted.WaitForExit(5000) && !VpnProcesses.IsClientRunning(versionRoot, currentSessionId))
                            throw new IOException($"Client exited with code {restarted.ExitCode}.");
                    }
                    if (!VpnProcesses.IsClientRunning(versionRoot, currentSessionId))
                        throw new IOException("No running client found after restart.");
                    Console.WriteLine("Proton VPN client restarted under the original user account.");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Could not restart the unelevated client: {ex.Message}");
                    return code == 10 ? 2 : 1;
                }
                if (incomplete && !ProgressOutputStalled)
                    Console.Error.WriteLine("Live progress unavailable or incomplete; consult the protected installation log if needed.");
                if (code == 11)
                    Console.Error.WriteLine(@"Installation failed and was rolled back. Inspect the log in C:\Program Files\.ProtonVPNNativeFastPatch (Administrator access required).");
                return code == 10 ? 0 : 1;
            }
            if (incomplete && !ProgressOutputStalled)
                Console.Error.WriteLine("Live progress unavailable or incomplete; consult the protected installation log if needed.");
            if (code != 0)
                Console.Error.WriteLine($@"Elevated installer exited with code {code}. Inspect the log in C:\Program Files\.ProtonVPNNativeFastPatch (Administrator access required).");
            return code;
        }
        int result = InstallElevated(payload);
        if (worker && interactive && result is not (0 or 10) && !Console.IsInputRedirected)
        {
            Console.WriteLine("Press Enter to close this elevated window.");
            _ = Console.ReadLine();
        }
        if (!worker && result is 10 or 11)
        {
            Console.WriteLine("Restart Proton VPN from your normal desktop session.");
            return result == 10 ? 0 : 1;
        }
        return result;
    }

    internal static string NormalizeLocalCanonicalExecutablePath(string rawFinalPath)
    {
        if (string.IsNullOrWhiteSpace(rawFinalPath))
            throw new IOException("Could not resolve canonical installer executable path.");
        string normalized = rawFinalPath.Trim();
        if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Refusing to elevate FastPatch from a network (UNC) path. Copy the installer to a local drive first.");
        if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal))
            normalized = normalized[4..];
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Refusing to elevate FastPatch from a network or device path. Copy the installer to a local drive first.");
        if (normalized.Length < 3 || !char.IsAsciiLetter(normalized[0]) || normalized[1] != ':' || normalized[2] != '\\')
            throw new UnauthorizedAccessException($"Installer executable must reside on a local drive: {rawFinalPath}");
        return Path.GetFullPath(normalized);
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
            ProtectedPaths.CheckPrivateDirectory(state);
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
            if (!Directory.Exists(oldVersion))
            {
                throw new IOException(
                    $"Pending recovery journal targets v{prior.Version}, which is no longer installed. " +
                    $@"Inspect {Path.Combine(state, "pending.json")} before retrying.");
            }
            ProtectedPaths.CheckTree(oldVersion);
            VpnServices recoveryServices;
            try
            {
                recoveryServices = new VpnServices(oldVersion);
            }
            catch (IOException ex) when (!prior.Version.Equals(payload.Version, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    $"Pending recovery journal targets v{prior.Version}, but Proton VPN services now point elsewhere ({ex.Message}). " +
                    $@"Refusing to overwrite a newer installation; inspect {Path.Combine(state, "pending.json")}.", ex);
            }
            using (recoveryServices)
            {
                string[] servicesToRestore = prior.RunningServices;
                if (prior.IsNegotiating)
                {
                    // Maintenance may have disconnected the tunnel before its acknowledgement
                    // was journaled. No files were changed; never restart a stopped tunnel helper.
                    servicesToRestore = servicesToRestore.Where(name => name != VpnServices.WireGuard).ToArray();
                }
                else if (prior.NeedsFileRollback)
                {
                    string[] recoveryRunning = recoveryServices.Running();
                    var recoveryCoordinator = new MaintenanceCoordinator(new WindowsMaintenanceTransport(recoveryServices), new WfpVerifier());
                    MaintenancePreparationResult? recoveryMaintenance = null;
                    if (recoveryRunning.Length > 0 || VpnProcesses.IsClientRunning(oldVersion))
                    {
                        recoveryMaintenance = recoveryCoordinator.PrepareBeforeStop(oldVersion, recoveryRunning, Process.GetCurrentProcess().SessionId);
                        Console.WriteLine(recoveryMaintenance.StatusSummary);
                        if (recoveryMaintenance.ShouldAbort)
                        {
                            Console.Error.WriteLine(recoveryMaintenance.AbortReason ?? "Maintenance shutdown verification failed during recovery.");
                            return 1;
                        }
                        if (recoveryMaintenance.TunnelWasTornDownForMaintenance)
                        {
                            servicesToRestore = servicesToRestore
                                .Where(name => !name.Equals(VpnServices.WireGuard, StringComparison.OrdinalIgnoreCase))
                                .ToArray();
                        }
                    }
                    _ = VpnProcesses.Stop(root, prior.Version, stopWatchdog: false, skipGracefulClientClose: true);
                    recoveryServices.Stop();
                    _ = VpnProcesses.Stop(root, prior.Version, stopWatchdog: true, skipGracefulClientClose: true);
                    if (recoveryMaintenance is not null)
                        recoveryCoordinator.VerifyAfterStop(recoveryMaintenance);
                    if (prior.RequiresPersistentProtection)
                        recoveryCoordinator.VerifyRequiredProtection();
                    prior.Rollback();
                }
                if (!prior.Committed && !prior.NeedsFileRollback)
                    recoveryServices.CancelMaintenanceReservation();
                recoveryServices.Restore(servicesToRestore);
                restartClient = prior.ClientWasRunning && prior.Version == payload.Version;
                prior.Finish();
            }
        }

        string versionRoot = Paths.Under(root, "v" + payload.Version);
        ProtectedPaths.CheckTree(versionRoot);
        if (payload.LauncherIncluded)
        {
            string launcher = Paths.Under(root, "ProtonVPN.Launcher.exe");
            if (File.Exists(launcher)) ProtectedPaths.Check(launcher);
            else Paths.CheckAncestors(launcher);
        }
        using var services = new VpnServices(versionRoot);

        // Preflight check before disrupting an active VPN connection: detect incompatible dependency
        // manifests or an already-applied (no-op) installation without tearing down the tunnel.
        if (PatchEngine.TryPlanPreflight(payload, root, out var preflight) && preflight is { Changed.Count: 0 })
        {
            Console.WriteLine($"Proton VPN v{payload.Version} is already up to date ({preflight.Unchanged} byte-identical files); no changes required.");
            return restartClient ? 10 : 0;
        }

        int installerSessionId = Process.GetCurrentProcess().SessionId;
        int[] clientSessions = VpnProcesses.GetRunningClientSessionIds(versionRoot);
        if (clientSessions.Any(id => id != installerSessionId))
            throw new IOException("Proton VPN is running in another Windows session; refusing to interrupt that session.");
        restartClient |= clientSessions.Length > 0;
        var running = services.Running();

        // Record restart intent before the first action that may disconnect or close the client.
        var tx = NativeTransaction.Begin(root, state, payload.Version, running, restartClient, negotiating: true);
        var maintenanceCoordinator = new MaintenanceCoordinator(new WindowsMaintenanceTransport(services), new WfpVerifier());
        try
        {
            MaintenancePreparationResult maintenance = maintenanceCoordinator.PrepareBeforeStop(versionRoot, running, installerSessionId);
            Console.WriteLine(maintenance.StatusSummary);
            if (maintenance.CanFinishRejectedNegotiation)
            {
                // No request reached a maintenance endpoint and no files were touched.
                // A legacy client/service is expected to lack the cancellation endpoint.
                Console.Error.WriteLine(maintenance.AbortReason ?? "Maintenance shutdown verification failed.");
                tx.Finish();
                return restartClient && clientSessions.Length == 0 ? 11 : 1;
            }
            if (maintenance.ShouldAbort)
                throw new IOException(maintenance.AbortReason ?? "Maintenance shutdown verification failed.");

            if (maintenance.TunnelWasTornDownForMaintenance)
            {
                // Avoid restarting an orphaned WireGuard tunnel service before the client reconnects cleanly.
                running = running
                    .Where(name => !name.Equals(VpnServices.WireGuard, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
            tx.RecordMaintenance(running, maintenance.IsPersistentProtectionVerified);
            _ = VpnProcesses.Stop(root, payload.Version, stopWatchdog: false, skipGracefulClientClose: true);
            services.Stop();
            _ = VpnProcesses.Stop(root, payload.Version, stopWatchdog: true, skipGracefulClientClose: true);
            maintenanceCoordinator.VerifyAfterStop(maintenance);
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
                if (pending.NeedsFileRollback)
                {
                    _ = VpnProcesses.Stop(root, payload.Version, stopWatchdog: false, skipGracefulClientClose: true);
                    services.Stop();
                    _ = VpnProcesses.Stop(root, payload.Version, stopWatchdog: true, skipGracefulClientClose: true);
                    pending.Rollback();
                }
                // If maintenance was rejected or interrupted before file preparation,
                // leave any surviving connection alone and restore only the main service if needed.
                if (!pending.Committed && !pending.NeedsFileRollback)
                    services.CancelMaintenanceReservation();
                services.Restore(pending.IsNegotiating
                    ? pending.RunningServices.Where(name => name != VpnServices.WireGuard)
                    : pending.RunningServices);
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
                ProtectedPaths.CheckPrivateTree(folder);
                Directory.Delete(folder, recursive: true);
            }
            foreach (string log in Directory.GetFiles(state, "install-*.log")
                .OrderByDescending(File.GetCreationTimeUtc).Skip(20))
            {
                ProtectedPaths.CheckPrivate(log);
                File.Delete(log);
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
