using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace ProtonVPN.FastPatch.Native;

internal static class SelfTests
{
    public static void Run()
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
            }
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
            Reject(() => FixtureGuard.Assert(Path.GetPathRoot(root)!), "Non-fixture root");
            RunWfpAndMaintenanceSelfTests();
            Console.WriteLine("All native FastPatch self-tests passed.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void RunWfpAndMaintenanceSelfTests()
    {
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

        // Coordinator: legacy client/service (no pipe + ERROR_INVALID_SERVICE_CONTROL) -> warns and does not falsely claim protection
        var legacyUnprotectedCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [1],
                handshake: new MaintenanceHandshakeResult(false, false, false, false, "", false, "not found"),
                controlOutcome: ServiceControlOutcome.UnsupportedByLegacyService),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters([])));
        MaintenancePreparationResult legacyUnprotectedPrep = legacyUnprotectedCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(!legacyUnprotectedPrep.ShouldAbort && legacyUnprotectedPrep.IsLegacyInstallation && !legacyUnprotectedPrep.IsPersistentProtectionVerified,
            "Legacy upgrade without WFP filters must be flagged legacy and unverified.");

        // Coordinator: legacy client/service with live Advanced WFP filters -> truthfully verifies existing persistent filters
        var legacyAdvancedCoordinator = new MaintenanceCoordinator(
            new FakeMaintenanceTransport(
                sessions: [1],
                handshake: new MaintenanceHandshakeResult(false, false, false, false, "", false, "not found"),
                controlOutcome: ServiceControlOutcome.UnsupportedByLegacyService),
            new FakeWfpVerifier(WfpVerifier.EvaluateFilters(fullBlock)));
        MaintenancePreparationResult legacyAdvancedPrep = legacyAdvancedCoordinator.PrepareBeforeStop(@"C:\Fixture\v5.1.10", [VpnServices.Main]);
        Check(!legacyAdvancedPrep.ShouldAbort && legacyAdvancedPrep.IsLegacyInstallation && legacyAdvancedPrep.IsPersistentProtectionVerified,
            "Legacy upgrade with live persistent WFP filters should truthfully verify them.");
    }

    private sealed class FakeWfpVerifier(WfpVerificationResult result) : IWfpVerifier
    {
        public WfpVerificationResult VerifyProtonPersistentBlock() => result;
    }

    private sealed class FakeMaintenanceTransport(
        int[] sessions,
        MaintenanceHandshakeResult handshake,
        ServiceControlOutcome controlOutcome) : IMaintenanceTransport
    {
        public int[] GetRunningClientSessionIds(string versionRoot) => sessions;
        public MaintenanceHandshakeResult TryRequestClientMaintenanceShutdown(int sessionId, string reason) => handshake;
        public bool WaitForClientExit(string versionRoot, TimeSpan timeout) => true;
        public ServiceControlOutcome SendServiceMaintenanceControl() => controlOutcome;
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