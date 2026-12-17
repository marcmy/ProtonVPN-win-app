using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace ProtonVPN.FastPatch.Native;

internal sealed record MaintenanceHandshakeResult(
    bool PipeAvailable,
    bool Accepted,
    bool WasConnectionActive,
    bool WasKillSwitchArmed,
    string KillSwitchMode,
    bool IsPersistentProtectionVerified,
    string? Error);

internal sealed record MaintenancePreparationResult(
    bool ShouldAbort,
    string? AbortReason,
    bool UsedClientPipe,
    bool UsedServiceControl,
    bool IsLegacyInstallation,
    bool TunnelWasTornDownForMaintenance,
    bool IsPersistentProtectionVerified,
    string StatusSummary)
{
    // An unavailable endpoint or a pre-negotiation rejection did not deliver a
    // maintenance request. Do not attempt cancellation on an absent legacy endpoint.
    public bool CanFinishRejectedNegotiation => ShouldAbort && !UsedClientPipe && !UsedServiceControl;
}

internal interface IMaintenanceTransport
{
    int[] GetRunningClientSessionIds(string versionRoot);
    MaintenanceHandshakeResult TryRequestClientMaintenanceShutdown(string versionRoot, int sessionId, string reason);
    bool WaitForClientExit(string versionRoot, TimeSpan timeout);
    ServiceControlOutcome SendServiceMaintenanceControl();
    MaintenanceHandshakeResult ConfirmServiceMaintenance();
    void WaitAfterServiceControl(TimeSpan delay);
}

internal sealed class WindowsMaintenanceTransport(VpnServices services) : IMaintenanceTransport
{
    private const int PipeConnectTimeoutMs = 5000;
    internal const int PipeReadTimeoutMs = 25000;

    public int[] GetRunningClientSessionIds(string versionRoot) =>
        VpnProcesses.GetRunningClientSessionIds(versionRoot);

    public bool WaitForClientExit(string versionRoot, TimeSpan timeout) =>
        VpnProcesses.WaitForClientExit(versionRoot, timeout);

    public ServiceControlOutcome SendServiceMaintenanceControl() =>
        services.SendMaintenanceShutdownControl();

    public MaintenanceHandshakeResult ConfirmServiceMaintenance() => services.ConfirmMaintenanceReservation();

    public void WaitAfterServiceControl(TimeSpan delay) =>
        Thread.Sleep(delay);

    public MaintenanceHandshakeResult TryRequestClientMaintenanceShutdown(string versionRoot, int sessionId, string reason)
    {
        return RequestPipe($"ProtonVPN-Maintenance-v1-Session-{sessionId}",
            Path.Combine(versionRoot, "ProtonVPN.Client.exe"), sessionId, "prepare-maintenance-shutdown", reason);
    }

    internal static MaintenanceHandshakeResult RequestPipe(string pipeName, string expectedImage, int sessionId, string command, string reason, uint? expectedServerPid = null)
    {
        bool connected = false;
        try
        {
            // TokenImpersonationLevel.Identification prevents the unelevated client from impersonating this elevated worker.
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);

            client.Connect(PipeConnectTimeoutMs);
            connected = true;

            // Bind the pipe endpoint to the authentic ProtonVPN.Client.exe binary in the target
            // installation directory so a same-user process cannot squat the pipe and spoof responses.
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint serverPid) ||
                (expectedServerPid.HasValue && serverPid != expectedServerPid.Value) ||
                !VpnProcesses.TryVerifyProcessIdentity(serverPid, expectedImage, sessionId))
            {
                Console.Error.WriteLine($"Warning: Ignoring maintenance pipe '{pipeName}' owned by an unexpected process (PID {serverPid}).");
                return new MaintenanceHandshakeResult(
                    PipeAvailable: true,
                    Accepted: false,
                    WasConnectionActive: false,
                    WasKillSwitchArmed: false,
                    KillSwitchMode: string.Empty,
                    IsPersistentProtectionVerified: false,
                    Error: $"Rejected maintenance pipe '{pipeName}' owned by unexpected PID {serverPid}.");
            }

            var payload = new JsonObject
            {
                ["command"] = command,
                ["reason"] = reason,
            };

            using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true);
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
            using var cts = new CancellationTokenSource(PipeReadTimeoutMs);

            writer.WriteLineAsync(payload.ToJsonString().AsMemory(), cts.Token).GetAwaiter().GetResult();
            writer.FlushAsync(cts.Token).GetAwaiter().GetResult();
            string line = ReadBoundedResponseAsync(reader, cts.Token).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(line))
            {
                return new MaintenanceHandshakeResult(
                    PipeAvailable: true,
                    Accepted: false,
                    WasConnectionActive: false,
                    WasKillSwitchArmed: false,
                    KillSwitchMode: string.Empty,
                    IsPersistentProtectionVerified: false,
                    Error: "Client closed maintenance pipe without replying.");
            }

            JsonObject? response = JsonNode.Parse(line)?.AsObject();
            if (response is null)
            {
                return new MaintenanceHandshakeResult(
                    PipeAvailable: true,
                    Accepted: false,
                    WasConnectionActive: false,
                    WasKillSwitchArmed: false,
                    KillSwitchMode: string.Empty,
                    IsPersistentProtectionVerified: false,
                    Error: "Client returned invalid JSON on maintenance pipe.");
            }

            return ParseResponse(response);
        }
        catch (TimeoutException) when (!connected)
        {
            return new MaintenanceHandshakeResult(
                PipeAvailable: false,
                Accepted: false,
                WasConnectionActive: false,
                WasKillSwitchArmed: false,
                KillSwitchMode: string.Empty,
                IsPersistentProtectionVerified: false,
                Error: $"Maintenance pipe '{pipeName}' was not found (legacy client or pipe unavailable).");
        }
        catch (FileNotFoundException) when (!connected)
        {
            return new MaintenanceHandshakeResult(
                PipeAvailable: false,
                Accepted: false,
                WasConnectionActive: false,
                WasKillSwitchArmed: false,
                KillSwitchMode: string.Empty,
                IsPersistentProtectionVerified: false,
                Error: $"Maintenance pipe '{pipeName}' does not exist.");
        }
        catch (Exception ex)
        {
            return new MaintenanceHandshakeResult(
                PipeAvailable: true,
                Accepted: false,
                WasConnectionActive: false,
                WasKillSwitchArmed: false,
                KillSwitchMode: string.Empty,
                IsPersistentProtectionVerified: false,
                Error: ex.Message);
        }
    }

    internal static async Task<string> ReadBoundedResponseAsync(TextReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[8192];
        for (int length = 0; length < buffer.Length; length++)
        {
            if (await reader.ReadAsync(buffer.AsMemory(length, 1), cancellationToken).ConfigureAwait(false) != 1)
                throw new IOException("Incomplete maintenance response.");
            if (buffer[length] == '\n')
                return new string(buffer, 0, length);
        }
        throw new IOException("Maintenance response exceeds the size limit.");
    }

    internal static MaintenanceHandshakeResult ParseResponse(JsonObject response)
    {
        bool RequiredBool(string name) =>
            response[name] is JsonValue value && value.TryGetValue<bool>(out bool result)
                ? result : throw new InvalidDataException($"Maintenance response missing boolean '{name}'.");
        bool accepted = RequiredBool("accepted");
        if (!accepted)
            return new(true, false, false, false, string.Empty, false, response["error"]?.GetValue<string>());
        string mode = response["killSwitchMode"]?.GetValue<string>() ?? string.Empty;
        if (!IsKnownMode(mode))
            throw new InvalidDataException("Unknown maintenance kill-switch mode.");
        return new(true, true, RequiredBool("wasConnectionActive"), RequiredBool("wasKillSwitchArmed"),
            mode, RequiredBool("isPersistentProtectionVerified"), response["error"]?.GetValue<string>());
    }

    internal static bool IsKnownMode(string mode) =>
        mode.Equals("Off", StringComparison.OrdinalIgnoreCase) ||
        mode.Equals("Soft", StringComparison.OrdinalIgnoreCase) ||
        mode.Equals("Hard", StringComparison.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}

internal sealed class MaintenanceCoordinator(IMaintenanceTransport transport, IWfpVerifier wfpVerifier)
{
    public MaintenancePreparationResult PrepareBeforeStop(string versionRoot, IReadOnlyList<string> runningServices, int? installerSessionId = null)
    {
        int[] sessions = transport.GetRunningClientSessionIds(versionRoot);
        // The parent can only restart a client under its original Windows login.
        // Never close another login's client, or negotiate with only one of several sessions.
        if (sessions.Length > 1 || (installerSessionId.HasValue && sessions.Any(id => id != installerSessionId.Value)))
            return new(true, "Proton VPN is running in another Windows session. Close that session's client intentionally before retrying.",
                false, false, false, false, false, "Unsupported cross-session maintenance.");
        bool mainServiceRunning = runningServices.Any(s => s.Equals(VpnServices.Main, StringComparison.OrdinalIgnoreCase));

        if (sessions.Length > 0)
        {
            MaintenanceHandshakeResult? matched = null;
            foreach (int sessionId in sessions)
            {
                MaintenanceHandshakeResult attempt = transport.TryRequestClientMaintenanceShutdown(versionRoot, sessionId, "fastpatch");
                if (attempt.PipeAvailable)
                {
                    matched = attempt;
                    break;
                }
            }

            if (matched is not null)
            {
                if (!matched.Accepted || !WindowsMaintenanceTransport.IsKnownMode(matched.KillSwitchMode))
                {
                    return new MaintenancePreparationResult(
                        ShouldAbort: true,
                        AbortReason: $"Client rejected maintenance shutdown preparation: {matched.Error ?? "unknown error"}",
                        UsedClientPipe: true,
                        UsedServiceControl: false,
                        IsLegacyInstallation: false,
                        TunnelWasTornDownForMaintenance: false,
                        IsPersistentProtectionVerified: false,
                        StatusSummary: "Maintenance shutdown rejected by client.");
                }

                if (!transport.WaitForClientExit(versionRoot, TimeSpan.FromSeconds(10)))
                    return new(true, "Client did not exit after maintenance acknowledgement.", true, false, false,
                        matched.WasConnectionActive, false, "Maintenance client exit was not confirmed.");
                // The desktop client is unelevated; its claims cannot authorize an
                // elevated live update without confirmation from the registered service.
                MaintenanceHandshakeResult confirmed = transport.ConfirmServiceMaintenance();
                if (!MatchesServiceReservation(matched, confirmed))
                    return new(true, "Client maintenance acknowledgement does not match an authenticated service reservation.",
                        true, false, false, matched.WasConnectionActive, false, "Service reservation could not be confirmed.");
                matched = confirmed;
                WfpVerificationResult wfp = wfpVerifier.VerifyProtonPersistentBlock();
                if (!wfp.QuerySucceeded)
                    return new(true, "Unable to query live firewall protection.", true, false, false,
                        matched.WasConnectionActive, false, "WFP query failed.");
                bool protectionRequired = IsProtectionRequired(matched);

                if (protectionRequired && (!matched.IsPersistentProtectionVerified || !wfp.IsVerified))
                {
                    return new MaintenancePreparationResult(
                        ShouldAbort: true,
                        AbortReason: $"Aborting patch: Kill Switch mode '{matched.KillSwitchMode}' required verified persistent WFP protection, " +
                                     $"but verification failed (ServiceReported={matched.IsPersistentProtectionVerified}, LiveWfpVerified={wfp.IsVerified}, Detail={wfp.FailureReason ?? "none"}).",
                        UsedClientPipe: true,
                        UsedServiceControl: false,
                        IsLegacyInstallation: false,
                        TunnelWasTornDownForMaintenance: matched.WasConnectionActive,
                        IsPersistentProtectionVerified: false,
                        StatusSummary: "Required persistent Kill Switch protection could not be verified.");
                }

                bool verified = matched.IsPersistentProtectionVerified && wfp.IsVerified;
                string summary = verified
                    ? $"Maintenance shutdown complete. Verified live persistent WFP block filters (IPv4 + IPv6, Mode={matched.KillSwitchMode}, ActiveConnection={matched.WasConnectionActive})."
                    : $"Maintenance shutdown complete. No active kill switch protection was required (Mode={matched.KillSwitchMode}, ActiveConnection={matched.WasConnectionActive}, Armed={matched.WasKillSwitchArmed}).";

                return new MaintenancePreparationResult(
                    ShouldAbort: false,
                    AbortReason: null,
                    UsedClientPipe: true,
                    UsedServiceControl: false,
                    IsLegacyInstallation: false,
                    TunnelWasTornDownForMaintenance: matched.WasConnectionActive,
                    IsPersistentProtectionVerified: verified,
                    StatusSummary: summary);
            }
        }

        // A running client must save its own connection intent before teardown.
        // A service-only request cannot perform that step, even with verified WFP rules.
        if (sessions.Length > 0)
            return new(true, "The running Proton VPN client did not provide a maintenance acknowledgement. Open or restart the compatible client and retry; for a legacy upgrade, disconnect, exit the client, and stop the VPN service before retrying.",
                false, false, false, false, false, "Running client maintenance endpoint unavailable.");

        if (mainServiceRunning)
        {
            ServiceControlOutcome controlOutcome = transport.SendServiceMaintenanceControl();
            if (controlOutcome == ServiceControlOutcome.Succeeded)
            {
                transport.WaitAfterServiceControl(TimeSpan.FromMilliseconds(500));
                WfpVerificationResult wfp = wfpVerifier.VerifyProtonPersistentBlock();
                // An authenticated service acknowledgement is not a substitute for independent WFP verification.
                if (!wfp.QuerySucceeded || !wfp.IsVerified)
                    return new(true, "Cannot establish protection through service-only maintenance. Open Proton VPN and retry with its maintenance-capable client. " +
                        (wfp.FailureReason ?? "Persistent filters not verified."),
                        false, true, false, false, false, "Service-only maintenance protection could not be verified.");

                string summary = "Service maintenance acknowledged; live persistent WFP block filters verified (IPv4 + IPv6).";

                return new MaintenancePreparationResult(
                    ShouldAbort: false,
                    AbortReason: null,
                    UsedClientPipe: false,
                    UsedServiceControl: true,
                    IsLegacyInstallation: false,
                    TunnelWasTornDownForMaintenance: true,
                    IsPersistentProtectionVerified: wfp.IsVerified,
                    StatusSummary: summary);
            }

            if (controlOutcome == ServiceControlOutcome.UnsupportedByLegacyService)
            {
                WfpVerificationResult legacyWfp = wfpVerifier.VerifyProtonPersistentBlock();
                if (!legacyWfp.QuerySucceeded || !legacyWfp.IsVerified)
                    return new(true, "Maintenance protocol unavailable and persistent protection could not be verified. " +
                        "For a first upgrade, deliberately disconnect and exit Proton VPN, then stop its service or use the legacy installer if you accept the interruption.",
                        false, false, true, false, false, "Unverified legacy or unavailable maintenance endpoint.");
                // A missing endpoint does not establish that the service is legacy or quiescent.
                // Even existing WFP filters can disappear if another client changes settings.
                string summary = "Maintenance endpoint unavailable despite existing persistent filters. " +
                    "Disconnect and exit Proton VPN, then stop its service before retrying.";

                return new MaintenancePreparationResult(
                    ShouldAbort: true,
                    AbortReason: summary,
                    UsedClientPipe: false,
                    UsedServiceControl: false,
                    IsLegacyInstallation: true,
                    TunnelWasTornDownForMaintenance: false,
                    IsPersistentProtectionVerified: false,
                    StatusSummary: summary);
            }

            if (controlOutcome == ServiceControlOutcome.Failed)
            {
                return new MaintenancePreparationResult(
                    ShouldAbort: true,
                    AbortReason: "Aborting patch: ProtonVPN Service maintenance shutdown control command failed unexpectedly.",
                    UsedClientPipe: false,
                    UsedServiceControl: true,
                    IsLegacyInstallation: false,
                    TunnelWasTornDownForMaintenance: false,
                    IsPersistentProtectionVerified: false,
                    StatusSummary: "Service maintenance shutdown command failed.");
            }
        }

        WfpVerificationResult fallbackWfp = wfpVerifier.VerifyProtonPersistentBlock();
        // A service disappearing during negotiation is not an intentional disconnect.
        if (mainServiceRunning || sessions.Length > 0 || runningServices.Count > 0 || !fallbackWfp.QuerySucceeded)
            return new(true, "VPN state changed or could not be established during maintenance. Open Proton VPN and retry.",
                false, false, false, false, false, "Unverified VPN maintenance state.");
        return new MaintenancePreparationResult(
            ShouldAbort: false,
            AbortReason: null,
            UsedClientPipe: false,
            UsedServiceControl: false,
            IsLegacyInstallation: sessions.Length > 0,
            TunnelWasTornDownForMaintenance: false,
            IsPersistentProtectionVerified: fallbackWfp.IsVerified,
            StatusSummary: fallbackWfp.IsVerified
                ? "Verified existing live persistent WFP block filters before patching."
                : "No persistent Kill Switch WFP block filters verified before patching.");
    }

    // Verify again once the process and service have actually stopped: a shutdown path
    // could remove a filter after an otherwise successful maintenance acknowledgement.
    internal void VerifyAfterStop(MaintenancePreparationResult preparation)
    {
        if (!preparation.IsPersistentProtectionVerified)
            return; // Explicitly disarmed/Off or legacy compatibility path, never claimed protected.
        VerifyRequiredProtection();
    }

    internal void VerifyRequiredProtection()
    {
        WfpVerificationResult result = wfpVerifier.VerifyProtonPersistentBlock();
        if (!result.QuerySucceeded || !result.IsVerified)
            throw new IOException("Persistent kill-switch protection was lost during service shutdown. Refusing to modify patch files. " +
                (result.FailureReason ?? "WFP verification failed."));
    }

    internal static bool MatchesServiceReservation(MaintenanceHandshakeResult client, MaintenanceHandshakeResult service) =>
        client.PipeAvailable && client.Accepted && service.PipeAvailable && service.Accepted &&
        WindowsMaintenanceTransport.IsKnownMode(service.KillSwitchMode) &&
        string.Equals(client.KillSwitchMode, service.KillSwitchMode, StringComparison.OrdinalIgnoreCase) &&
        client.WasConnectionActive == service.WasConnectionActive &&
        client.WasKillSwitchArmed == service.WasKillSwitchArmed &&
        client.IsPersistentProtectionVerified == service.IsPersistentProtectionVerified;

    private static bool IsProtectionRequired(MaintenanceHandshakeResult handshake)
    {
        if (handshake.KillSwitchMode.Equals("Hard", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return handshake.KillSwitchMode.Equals("Soft", StringComparison.OrdinalIgnoreCase) &&
               (handshake.WasConnectionActive || handshake.WasKillSwitchArmed);
    }
}
