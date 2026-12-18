using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace ProtonVPN.FastPatch.Native;

internal static class SelfTests
{
    public static void Run()
    {
        RunCoreTests();
        RunFixtureTests();
        Console.WriteLine("All native FastPatch self-tests passed.");
    }

    private static void TestProgressRelay()
    {
        using var relay = new ProgressRelay();
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Environment.ProcessPath!, $"--self-test-progress-worker {relay.Name} {Environment.ProcessId}")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new IOException("Could not launch progress test worker.");
        using var output = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task receive = relay.ReceiveAsync(child.Id, output, timeout.Token);
        child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
        receive.GetAwaiter().GetResult();
        Check(child.ExitCode == 0 && output.ToString().Trim() == "FastPatch progress test",
            "FastPatch worker progress was not relayed.");

        using var unexpected = new ProgressRelay();
        using var rejectedOutput = new StringWriter();
        Task rejected = unexpected.ReceiveAsync(int.MaxValue, rejectedOutput, timeout.Token);
        using (var writer = ProgressRelay.Connect(unexpected.Name, Environment.ProcessId.ToString()))
        {
            Reject(() => rejected.GetAwaiter().GetResult(), "Unexpected progress sender PID");
            Check(rejectedOutput.ToString().Length == 0, "Unverified progress sender reached the terminal.");
            unexpected.Dispose();
            // Losing the parent terminal must not throw into the installation transaction.
            writer.WriteLine("Disconnected terminal");
            writer.WriteLine("Continue transaction");
        }

        using var wrongParent = new ProgressRelay();
        Reject(() => { using var _ = ProgressRelay.Connect(wrongParent.Name, int.MaxValue.ToString()); },
            "Unexpected progress receiver PID");

        using var rejectedParent = new ProgressRelay();
        using (TextWriter discarded = ProgressRelay.ConnectOrDiscard(rejectedParent.Name, int.MaxValue.ToString()))
            Check(ReferenceEquals(discarded, TextWriter.Null), "An unverified receiver must disable presentation, not installation.");
        using (TextWriter unavailable = ProgressRelay.ConnectOrDiscard("unavailable", Environment.ProcessId.ToString()))
            Check(ReferenceEquals(unavailable, TextWriter.Null), "A missing relay must not abort installation.");

        TaskCompletionSource stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Check(!ProgressRelay.TryDrain(stalled.Task, TimeSpan.FromMilliseconds(30)) && !stalled.Task.IsCompleted,
            "Stalled progress drain must return without waiting on the output sink.");
        stalled.TrySetResult();

        if (ProtectedPaths.Elevated())
        {
            // The creator ACE belongs to a different SID, so this client must use
            // the administrator ACE rather than the original user's FullControl.
            Console.WriteLine("Testing administrator-only progress pipe creation.");
            using var adminRelay = new ProgressRelay(new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.LocalServiceSid, null));
            using var adminOutput = new StringWriter();
            using var adminTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task adminReceive = adminRelay.ReceiveAsync(Environment.ProcessId, adminOutput, adminTimeout.Token);
            Console.WriteLine("Testing administrator-only progress pipe connection.");
            using (TextWriter adminWriter = ProgressRelay.Connect(adminRelay.Name, Environment.ProcessId.ToString()))
                adminWriter.WriteLine("Administrator ACE");
            adminReceive.GetAwaiter().GetResult();
            Check(adminOutput.ToString().Trim() == "Administrator ACE", "Administrator-only pipe access failed.");
        }
    }

    // Runs in both --self-test (unelevated) and --self-test-protected (elevated CI) so no unit tests are skipped on admin runners.
    public static void RunCoreTests()
    {
        // Verify atomic handle-based check works on real Program Files in both unelevated and elevated contexts.
        ProtectedPaths.Check(ProtectedPaths.ProgramFiles);
        TestProgressRelay();

        using var tampered = Build(tamper: true);
        Reject(() => { using var _ = new Payload(tampered); }, "Tampered archive");
        using var extra = Build(extra: true);
        Reject(() => { using var _ = new Payload(extra); }, "Undeclared file");
        using var duplicate = Build(duplicate: true);
        Reject(() => { using var _ = new Payload(duplicate); }, "Case-insensitive duplicate");
        using var unsafeArchive = Build(unsafePath: true);
        Reject(() => { using var _ = new Payload(unsafeArchive); }, "Traversal");

        foreach (string path in new[] { "../escape", "/root", "C:/file", "a:stream", "NUL.dll", "COM1.txt", "file. ", "a//b" })
            Reject(() => Paths.Relative(path), path);

        // Bounded manifest reader & decompressed-length verification
        using (var oversized = new MemoryStream(new byte[128]))
            Reject(() => _ = Payload.ReadUtf8Bounded(oversized, 64), "Oversized manifest stream");
        using (var bomStream = new MemoryStream([0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}']))
            Check(Payload.ReadUtf8Bounded(bomStream, 64) == "{}", "BOM-prefixed manifest failed to decode.");
        using (var overLength = new MemoryStream(Encoding.UTF8.GetBytes("abcdef")))
            Reject(() => _ = Hashing.StreamAndLength(overLength, 4), "Decompressed stream exceeding declared size");

        // DependencyOverlay: empty overlay leaves untouched baseline byte-identical, and optional asset sections may be omitted
        var baselineJson = new JsonObject
        {
            ["runtimeTarget"] = new JsonObject { ["name"] = ".NETCoreApp,Version=v10.0/win-x64" },
            ["targets"] = new JsonObject { [".NETCoreApp,Version=v10.0/win-x64"] = new JsonObject() },
            ["libraries"] = new JsonObject()
        }.ToJsonString();
        var emptyOverlay = new JsonObject
        {
            ["graph"] = "service",
            ["runtimeTarget"] = ".NETCoreApp,Version=v10.0/win-x64",
            ["assets"] = new JsonObject { ["runtime"] = new JsonObject() }
        };
        byte[] mergedEmpty = DependencyOverlay.Merge(baselineJson, emptyOverlay);
        Check(Encoding.UTF8.GetString(mergedEmpty) == baselineJson, "Empty dependency overlay unnecessarily mutated baseline deps.json.");

        // Normal installation, legacy rollback and abandoned journals can all list
        // the old WireGuard service. Never resurrect a tunnel without a connection.
        Check(VpnServices.RestorableServiceNames([VpnServices.Main, VpnServices.WireGuard]).SetEquals([VpnServices.Main]),
            "Service restoration must not restart a stale WireGuard tunnel.");
        Check(VpnServices.RestorableServiceNames([VpnServices.WireGuard.ToLowerInvariant()]).Count == 0,
            "WireGuard-only restoration must not restart a tunnel, regardless of casing.");
        Check(VpnServices.RestorableServiceNames([VpnServices.Main]).SetEquals([VpnServices.Main]),
            "Main service must still be restored.");

        // Service command parsing & older stopped WireGuard version compatibility
        string installRoot = @"C:\Program Files\Proton\VPN";
        Check(VpnServices.ParseServiceExecutable("wg", "\"C:\\Program Files\\Proton\\VPN\\v5.1.10\\ProtonVPN.WireGuardService.exe\" \"C:\\Program Files\\Proton\\VPN\\v5.1.10\\ServiceData\\WireGuard\\ProtonVPN.conf\" \"udp\"")
            .Equals(@"C:\Program Files\Proton\VPN\v5.1.10\ProtonVPN.WireGuardService.exe", StringComparison.OrdinalIgnoreCase),
            "Quoted service command with arguments was not parsed.");
        Check(VpnServices.ParseServiceExecutable("svc", @"C:\Program Files\Proton\VPN\v5.1.10\ProtonVPNService.exe")
            .Equals(@"C:\Program Files\Proton\VPN\v5.1.10\ProtonVPNService.exe", StringComparison.OrdinalIgnoreCase),
            "Exact unquoted service path was not parsed.");
        Reject(() => _ = VpnServices.ParseServiceExecutable("bad", "\"C:\\unterminated"), "Unterminated service quote");
        Check(VpnServices.IsStoppedSiblingWireGuardService(installRoot, @"C:\Program Files\Proton\VPN\v5.1.9\ProtonVPN.WireGuardService.exe", currentState: 1),
            "Stopped older WireGuard service under InstallRoot should be safely skipped.");
        Check(!VpnServices.IsStoppedSiblingWireGuardService(installRoot, @"C:\Program Files\Proton\VPN\v5.1.9\ProtonVPN.WireGuardService.exe", currentState: 4),
            "Running older WireGuard service must not be skipped.");
        Check(!VpnServices.IsStoppedSiblingWireGuardService(installRoot, @"C:\Temp\v5.1.9\ProtonVPN.WireGuardService.exe", currentState: 1),
            "WireGuard service outside InstallRoot must not be skipped.");
        Check(!VpnServices.IsStoppedSiblingWireGuardService(installRoot, @"C:\Program Files\Proton\VPN\v5.1.9\Evil.exe", currentState: 1),
            "Non-WireGuard executable must not be skipped.");

        // Canonical local executable path validation across UAC
        Check(NativeInstaller.NormalizeLocalCanonicalExecutablePath(@"\\?\C:\Users\test\Downloads\ProtonVPN-Custom-Patch.exe")
            .Equals(@"C:\Users\test\Downloads\ProtonVPN-Custom-Patch.exe", StringComparison.OrdinalIgnoreCase),
            "Local canonical path normalization failed.");
        Reject(() => _ = NativeInstaller.NormalizeLocalCanonicalExecutablePath(@"\\?\UNC\server\share\patch.exe"), "UNC extended path");
        Reject(() => _ = NativeInstaller.NormalizeLocalCanonicalExecutablePath(@"\\server\share\patch.exe"), "UNC path");
        Reject(() => _ = NativeInstaller.NormalizeLocalCanonicalExecutablePath(@"relative\patch.exe"), "Relative executable path");

        RunWfpAndMaintenanceSelfTests();
    }

    private static void RunFixtureTests()
    {
        string root = Path.Combine(Path.GetTempPath(), "fastpatch-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, FixtureGuard.Marker), "fixture");
            FixtureGuard.Assert(root);
            string version = Path.Combine(root, "v5.1.10");
            Directory.CreateDirectory(version);
            string same = Path.Combine(version, "Same.dll");
            string changed = Path.Combine(version, "Changed.dll");
            string created = Path.Combine(version, "UI", "New.xbf");
            File.WriteAllText(same, "same");
            File.WriteAllText(changed, "old");
            File.WriteAllText(Path.Combine(root, "ProtonVPN.Launcher.exe"), "old launcher");
            Directory.CreateDirectory(Path.Combine(version, "ServiceData"));
            string runtime = Path.Combine(version, "ServiceData", "state");
            File.WriteAllText(runtime, "private");
            File.SetLastWriteTimeUtc(same, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            DateTime timestamp = File.GetLastWriteTimeUtc(same);
            var deps = new JsonObject
            {
                ["runtimeTarget"] = new JsonObject { ["name"] = ".NETCoreApp,Version=v10.0/win-x64" },
                ["targets"] = new JsonObject { [".NETCoreApp,Version=v10.0/win-x64"] = new JsonObject
                {
                    ["Old/1.0"] = new JsonObject { ["runtime"] = new JsonObject { ["lib/net10.0/Changed.dll"] = new JsonObject(), ["Keep.dll"] = new JsonObject() } },
                    ["ProtonVPN.FastPatch.Runtime/1.0.0"] = new JsonObject { ["runtime"] = new JsonObject { ["OlderOverlay.dll"] = new JsonObject() } }
                } },
                ["libraries"] = new JsonObject()
            };
            string depsPath = Path.Combine(version, "ProtonVPN.Client.deps.json");
            File.WriteAllText(depsPath, deps.ToJsonString());
            using var archive = Build();
            using var payload = new Payload(archive);
            using (File.Open(same, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var plan = PatchEngine.Plan(payload, root);
                Check(plan.Unchanged == 1 && plan.Changed.Count == 5, "Unexpected copy plan.");
                using (File.Open(changed, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Reject(() => PatchEngine.Apply(plan, root), "Locked changed file");
                Check(File.ReadAllText(changed) == "old" && !File.Exists(created), "Failed preflight mutated fixture.");
                Reject(() => PatchEngine.Apply(plan, root, n => { if (n == 3) throw new IOException("Injected copy failure"); }), "Injected failure");
                Check(File.ReadAllText(changed) == "old" && !File.Exists(created) &&
                    File.ReadAllText(Path.Combine(root, "ProtonVPN.Launcher.exe")) == "old launcher", "Rollback incomplete.");
                Check(File.ReadAllText(depsPath) == deps.ToJsonString(), "Rollback changed dependency graph.");
                PatchEngine.Apply(PatchEngine.Plan(payload, root), root);
                Check(File.ReadAllText(changed) == "new" && File.Exists(created), "Installation incomplete.");
                Check(File.GetLastWriteTimeUtc(same) == timestamp, "Identical locked file was touched.");
                Check(File.ReadAllText(runtime) == "private", "ServiceData changed.");
                var target = JsonNode.Parse(File.ReadAllText(depsPath))!["targets"]![".NETCoreApp,Version=v10.0/win-x64"]!;
                Check(target["Old/1.0"]!["runtime"]!["lib/net10.0/Changed.dll"] == null, "Stale dependency retained.");
                Check(target["Old/1.0"]!["runtime"]!["Keep.dll"] != null &&
                    target["ProtonVPN.FastPatch.Runtime/1.0.0"]!["runtime"]!["OlderOverlay.dll"] != null &&
                    target["ProtonVPN.FastPatch.Runtime/1.0.0"]!["runtime"]!["Changed.dll"] != null, "Dependency merge lost unrelated assets.");
                Check(PatchEngine.Plan(payload, root).Changed.Count == 0, "Reapplication was not a no-op.");
                using (File.Open(changed, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    Check(PatchEngine.TryPlanPreflight(payload, root, out var preflight) && preflight is { Changed.Count: 0 },
                        "Preflight no-op check failed while target file was open with ReadWrite sharing.");
                }
            }
            Reject(() => FixtureGuard.Assert(Path.GetPathRoot(root)!), "Non-fixture root");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void RunWfpAndMaintenanceSelfTests()
    {
        Check(WindowsMaintenanceTransport.PipeReadTimeoutMs >= 25000, "Maintenance pipe read timeout must exceed server disconnect timeout.");

        Guid provider = WfpVerifier.ProtonPermanentProviderGuid;
        Guid sublayer = WfpVerifier.ProtonPermanentSublayerGuid;

        WfpFilterSummary[] fullBlock =
        [
            new(provider, sublayer, WfpVerifier.LayerAleAuthConnectV4, WfpVerifier.FwpmFilterFlagPersistent, WfpVerifier.FwpActionBlock, 0),
            new(provider, sublayer, WfpVerifier.LayerAleAuthConnectV6, WfpVerifier.FwpmFilterFlagPersistent, WfpVerifier.FwpActionBlock, 0),
            new(provider, sublayer, WfpVerifier.LayerAleAuthRecvAcceptV6, WfpVerifier.FwpmFilterFlagPersistent, WfpVerifier.FwpActionBlock, 0),
        ];

        Check(WfpVerifier.EvaluateFilters(fullBlock).IsVerified, "Expected full persistent IPv4+IPv6 block to verify.");

        // Missing IPv6 recv-accept block must fail verification
        Check(!WfpVerifier.EvaluateFilters(fullBlock[..2]).IsVerified, "Missing IPv6 recv-accept block must not verify.");

        // Non-persistent filter must fail verification
        WfpFilterSummary[] nonPersistent =
        [
            fullBlock[0] with { Flags = 0 },
            fullBlock[1],
            fullBlock[2],
        ];
        Check(!WfpVerifier.EvaluateFilters(nonPersistent).IsVerified, "Non-persistent IPv4 block must not verify.");

        Check(!WfpVerifier.EvaluateFilters([fullBlock[0] with { Flags =
            WfpVerifier.FwpmFilterFlagPersistent | WfpVerifier.FwpmFilterFlagDisabled }, fullBlock[1], fullBlock[2]]).IsVerified,
            "Disabled persistent filters must not count as protection.");

        Reject(() => WindowsMaintenanceTransport.ParseResponse(new JsonObject { ["accepted"] = true, ["killSwitchMode"] = "Off" }),
            "Missing explicit maintenance state");
        Reject(() => WindowsMaintenanceTransport.ParseResponse(new JsonObject { ["accepted"] = true, ["killSwitchMode"] = "unknown" }),
            "Unknown kill-switch mode");

        // Conditional (e.g., port 53 DnsLeakOnly) filter must NOT count as full persistent block
        WfpFilterSummary[] conditionalOnly =
        [
            fullBlock[0] with { NumFilterConditions = 1 },
            fullBlock[1],
            fullBlock[2],
        ];
        Check(!WfpVerifier.EvaluateFilters(conditionalOnly).IsVerified, "Conditional-only filter must not verify as full block.");

        // Wrong sublayer must fail verification
        WfpFilterSummary[] wrongSublayer =
        [
            fullBlock[0] with { SublayerKey = Guid.NewGuid() },
            fullBlock[1],
            fullBlock[2],
        ];
        Check(!WfpVerifier.EvaluateFilters(wrongSublayer).IsVerified, "Wrong sublayer filter must not verify.");

        // Read-only live WFP smoke probe (never mutates host WFP; when unelevated returns QuerySucceeded=false, IsVerified=false)
        WfpVerificationResult liveProbe = new WfpVerifier().VerifyProtonPersistentBlock();
        if (!liveProbe.QuerySucceeded)
        {
            Check(!liveProbe.IsVerified, "Failed WFP query must never report IsVerified=true.");
        }

        Check(WindowsMaintenanceTransport.ReadBoundedResponseAsync(new StringReader("fixture\r\n"), default)
            .GetAwaiter().GetResult() == "fixture\r", "Bounded maintenance response parsing failed.");
        Reject(() => WindowsMaintenanceTransport.ReadBoundedResponseAsync(new StringReader("incomplete"), default)
            .GetAwaiter().GetResult(), "Incomplete pipe acknowledgement");
        Reject(() => WindowsMaintenanceTransport.ReadBoundedResponseAsync(new StringReader(new string('x', 8192) + "\n"), default)
            .GetAwaiter().GetResult(), "Oversized pipe acknowledgement");

        // Coordinator: active Standard KS with verified service + live WFP succeeds and marks tunnel torn down
        var verifiedCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [1],
                handshake: new MaintenanceHandshakeResult(true, true, true, true, "Soft", true, null),
                controlOutcome: ServiceControlOutcome.Succeeded),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
        MaintenancePreparationResult verifiedPrep = verifiedCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main, VpnServices.WireGuard]);
        Check(!verifiedPrep.ShouldAbort && verifiedPrep.IsPersistentProtectionVerified && verifiedPrep.TunnelWasTornDownForMaintenance,
            "Verified active Standard KS maintenance preparation failed.");

        verifiedCoordinator.VerifyAfterStop(verifiedPrep);
        var lostProtectionCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport([], new(false, false, false, false, "", false, null),
                ServiceControlOutcome.Succeeded), new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
        Reject(() => lostProtectionCoordinator.VerifyAfterStop(verifiedPrep),
            "Persistent protection lost after service shutdown");

        // Coordinator: service claims verified OR fails, while live WFP is NOT verified -> MUST ABORT (never claim unverified protection!)
        var unverifiedCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [1],
                handshake: new MaintenanceHandshakeResult(true, true, true, true, "Soft", true, null),
                controlOutcome: ServiceControlOutcome.Succeeded),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
        MaintenancePreparationResult unverifiedPrep = unverifiedCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(unverifiedPrep.ShouldAbort && !unverifiedPrep.IsPersistentProtectionVerified,
            "Coordinator must abort when required persistent protection is not verified in live WFP.");

        // Coordinator: disarmed Standard KS -> succeeds cleanly without arming or falsely claiming active protection
        var disarmedCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [1],
                handshake: new MaintenanceHandshakeResult(true, true, false, false, "Soft", false, null),
                controlOutcome: ServiceControlOutcome.Succeeded),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
        MaintenancePreparationResult disarmedPrep = disarmedCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(!disarmedPrep.ShouldAbort && !disarmedPrep.IsPersistentProtectionVerified && !disarmedPrep.TunnelWasTornDownForMaintenance,
            "Disarmed Standard KS maintenance preparation should proceed without falsely claiming protection.");

        // A desktop acknowledgement cannot substitute for the actual service reservation.
        var claimedOff = new MaintenanceHandshakeResult(true, true, false, false, "Off", false, null);
        foreach (var confirmation in new[] { new MaintenanceHandshakeResult(true, false, false, false, "", false, "No reservation"),
            new MaintenanceHandshakeResult(true, true, true, true, "Soft", true, null) })
        {
            var mismatched = new MaintenanceCoordinator(new FakeMaintenanceTransport([1], claimedOff,
                ServiceControlOutcome.Succeeded, confirmation), new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
            Check(mismatched.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]).ShouldAbort,
                "Missing or contradictory service reservation must abort.");
        }

        // Running clients must acknowledge; service-only maintenance cannot save their reconnect intent.
        var missingClientPipe = new MaintenanceCoordinator(
            new FakeMaintenanceTransport([1], new(false, false, false, false, "", false, "Unavailable"),
                ServiceControlOutcome.Succeeded), new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
        MaintenancePreparationResult missingClientPrep = missingClientPipe.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main], 1);
        Check(missingClientPrep.ShouldAbort && missingClientPrep.CanFinishRejectedNegotiation,
            "Unavailable client endpoint must abort without attempting cancellation.");
        Check(!unverifiedPrep.CanFinishRejectedNegotiation,
            "An acknowledged maintenance request must retain the recovery path when verification fails.");
        foreach (int[] sessions in new int[][] { [2], [1, 2] })
        {
            var otherSession = new MaintenanceCoordinator(
                new FakeMaintenanceTransport(sessions, new(true, true, true, true, "Soft", true, null),
                    ServiceControlOutcome.Succeeded), new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
            Check(otherSession.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main], 1).ShouldAbort,
                "Cross-session client maintenance must be rejected.");
        }

        // Coordinator: service-only endpoint when no client is running.
        var spoofFallbackCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [],
                handshake: new MaintenanceHandshakeResult(false, false, false, false, "", false, "Client pipe unavailable"),
                controlOutcome: ServiceControlOutcome.Succeeded),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
        MaintenancePreparationResult spoofFallbackPrep = spoofFallbackCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(!spoofFallbackPrep.ShouldAbort && !spoofFallbackPrep.UsedClientPipe && spoofFallbackPrep.UsedServiceControl && spoofFallbackPrep.IsPersistentProtectionVerified,
            "Service-only maintenance must be available without a running client.");
        var spoofedEndpoint = new MaintenanceCoordinator(
            new FakeMaintenanceTransport([1], new(true, false, false, false, "", false, "Unexpected server identity"),
                ServiceControlOutcome.Succeeded), new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
        Check(spoofedEndpoint.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]).ShouldAbort,
            "Rejected endpoint identity must abort rather than fall back.");

        // Even a successful service acknowledgement requires independent WFP verification.
        foreach (var probe in new[] { WfpVerifier.EvaluateFilters([]),
            WfpVerifier.EvaluateFilters([]) with { QuerySucceeded = false } })
        {
            var missingProtection = new MaintenanceCoordinator(
                new FakeMaintenanceTransport([], new(false, false, false, false, "", false, null),
                    ServiceControlOutcome.Succeeded), new FakeWfpVerifier(probe));
            Check(missingProtection.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]).ShouldAbort,
                "SCM delivery without verified protection must abort.");
        }

        var disappearedService = new MaintenanceCoordinator(
            new FakeMaintenanceTransport([], new(false, false, false, false, "", false, null),
                ServiceControlOutcome.ServiceNotRunning), new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
        Check(disappearedService.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]).ShouldAbort,
            "Service disappearing during maintenance must not be treated as disarmed.");

        var disappearedProtectedService = new MaintenanceCoordinator(
            new FakeMaintenanceTransport([], new(false, false, false, false, "", false, null),
                ServiceControlOutcome.ServiceNotRunning), new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
        Check(disappearedProtectedService.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]).ShouldAbort,
            "Existing persistent rules do not prove that a disappearing service is safely reserved.");

        // Coordinator: unexpected service request failure must abort fail-closed
        var failedControlCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [],
                handshake: new MaintenanceHandshakeResult(false, false, false, false, "", false, null),
                controlOutcome: ServiceControlOutcome.Failed),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
        MaintenancePreparationResult failedControlPrep = failedControlCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(failedControlPrep.ShouldAbort && !failedControlPrep.CanFinishRejectedNegotiation,
            "An ambiguous service request failure must retain the recovery path.");

        // Coordinator: legacy client/service (no pipe + ERROR_INVALID_SERVICE_CONTROL) -> warns and does not falsely claim protection
        var legacyUnprotectedCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [],
                handshake: new MaintenanceHandshakeResult(false, false, false, false, "", false, "not found"),
                controlOutcome: ServiceControlOutcome.UnsupportedByLegacyService),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
        MaintenancePreparationResult legacyUnprotectedPrep = legacyUnprotectedCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(legacyUnprotectedPrep.ShouldAbort && legacyUnprotectedPrep.CanFinishRejectedNegotiation &&
            legacyUnprotectedPrep.IsLegacyInstallation && !legacyUnprotectedPrep.IsPersistentProtectionVerified,
            "Unavailable maintenance protocol without verified persistent filters must abort.");

        // Coordinator: legacy client/service with live Advanced WFP filters -> truthfully verifies existing persistent filters
        var legacyAdvancedCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [],
                handshake: new MaintenanceHandshakeResult(false, false, false, false, "", false, "not found"),
                controlOutcome: ServiceControlOutcome.UnsupportedByLegacyService),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
        MaintenancePreparationResult legacyAdvancedPrep = legacyAdvancedCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(legacyAdvancedPrep.ShouldAbort && legacyAdvancedPrep.IsLegacyInstallation && !legacyAdvancedPrep.IsPersistentProtectionVerified,
            "Missing maintenance endpoint cannot establish a safe live upgrade even with persistent filters.");
    }

    private sealed class FakeWfpVerifier(WfpVerificationResult result) : IWfpVerifier
    {
        public WfpVerificationResult VerifyProtonPersistentBlock() => result;
    }

    private sealed class FakeMaintenanceTransport(
        int[] sessions,
        MaintenanceHandshakeResult handshake,
        ServiceControlOutcome controlOutcome, MaintenanceHandshakeResult? serviceConfirmation = null) : IMaintenanceTransport
    {
        public int[] GetRunningClientSessionIds(string versionRoot) => sessions;
        public MaintenanceHandshakeResult TryRequestClientMaintenanceShutdown(string versionRoot, int sessionId, string reason) => handshake;
        public bool WaitForClientExit(string versionRoot, TimeSpan timeout) => true;
        public ServiceControlOutcome SendServiceMaintenanceControl() => controlOutcome;
        public MaintenanceHandshakeResult ConfirmServiceMaintenance() => serviceConfirmation ?? handshake;
        public void WaitAfterServiceControl(TimeSpan delay) { }
    }

    private static MemoryStream Build(bool tamper = false, bool extra = false, bool duplicate = false, bool unsafePath = false)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var files = new JsonArray();
            void Add(string path, string scope, string text)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                files.Add((JsonNode)new JsonObject { ["path"] = path, ["scope"] = scope, ["size"] = bytes.Length,
                    ["sha256"] = Hashing.Bytes(bytes) });
                using var output = zip.CreateEntry(path).Open();
                output.Write(tamper && path == "Changed.dll" ? Encoding.UTF8.GetBytes("bad") : bytes);
            }
            Add("Same.dll", "version", "same");
            Add("Changed.dll", "version", "new");
            Add("UI/New.xbf", "version", "resource");
            Add("ProtonVPN.Launcher.exe", "installRoot", "new launcher");
            var manifest = new JsonObject
            {
                ["schemaVersion"] = 2, ["completeRuntimeCoverage"] = true, ["targetVersion"] = "5.1.10",
                ["buildMode"] = "both", ["sourceCommit"] = new string('a', 40), ["launcherIncluded"] = true,
                ["files"] = files, ["dependencyManifestOverlays"] = new JsonArray(new JsonObject
                {
                    ["graph"] = "client", ["runtimeTarget"] = ".NETCoreApp,Version=v10.0/win-x64",
                    ["assets"] = new JsonObject { ["runtime"] = new JsonObject { ["Changed.dll"] = new JsonObject() },
                        ["native"] = new JsonObject(), ["resources"] = new JsonObject() }
                })
            };
            if (extra) zip.CreateEntry("unexpected.txt");
            if (duplicate) zip.CreateEntry("same.DLL");
            if (unsafePath) zip.CreateEntry("../escape");
            using var output = zip.CreateEntry("patch-manifest.json").Open();
            output.Write(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        }
        stream.Position = 0;
        return stream;
    }
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException($"Expected rejection: {reason}");
    }
}
