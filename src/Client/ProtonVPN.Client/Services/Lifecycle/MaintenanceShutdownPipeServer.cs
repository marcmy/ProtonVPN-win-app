/*
 * Copyright (c) 2026 Proton AG
 *
 * This file is part of ProtonVPN.
 *
 * ProtonVPN is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * ProtonVPN is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with ProtonVPN.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProtonVPN.Client.Common.Messages;
using ProtonVPN.Client.Contracts.Services.Lifecycle;
using ProtonVPN.Client.EventMessaging.Contracts;
using ProtonVPN.Client.Handlers.Bases;
using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Common.Core.Extensions;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.AppLogs;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;

namespace ProtonVPN.Client.Services.Lifecycle;

public sealed class MaintenanceShutdownPipeServer : IHandler,
    IEventMessageReceiver<ApplicationStoppedMessage>,
    IDisposable
{
    public const string COMMAND_PREPARE_MAINTENANCE_SHUTDOWN = "prepare-maintenance-shutdown";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger _logger;
    private readonly IConnectionManager _connectionManager;
    private readonly IAppExitInvoker _appExitInvoker;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();

    public MaintenanceShutdownPipeServer(
        ILogger logger,
        IConnectionManager connectionManager,
        IAppExitInvoker appExitInvoker)
        : this(logger, connectionManager, appExitInvoker, GetPipeNameForSession(Process.GetCurrentProcess().SessionId))
    {
    }

    public MaintenanceShutdownPipeServer(
        ILogger logger,
        IConnectionManager connectionManager,
        IAppExitInvoker appExitInvoker,
        string pipeName)
    {
        _logger = logger;
        _connectionManager = connectionManager;
        _appExitInvoker = appExitInvoker;
        _pipeName = pipeName;

        Task.Run(() => ListenLoopAsync(_cts.Token)).FireAndForget();
    }

    public static string GetPipeNameForSession(int sessionId)
    {
        return $"ProtonVPN-Maintenance-v1-Session-{sessionId}";
    }

    public void Receive(ApplicationStoppedMessage message)
    {
        Stop();
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }

    private void Stop()
    {
        try
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                PipeSecurity security = CreateAdminOnlyPipeSecurity();
                using NamedPipeServerStream server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 4096,
                    outBufferSize: 4096,
                    security);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                bool shouldExit = await HandleClientConnectionAsync(server, cancellationToken).ConfigureAwait(false);
                if (shouldExit)
                {
                    await Task.Delay(150, CancellationToken.None).ConfigureAwait(false);
                    _ = Task.Run(() => _appExitInvoker.MaintenanceExitAsync());
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // A single client's request deadline is not the listener's shutdown token.
                _logger.Warn<AppLog>("Maintenance pipe request timed out; accepting new requests.");
            }
            catch (Exception ex)
            {
                _logger.Warn<AppLog>($"Maintenance shutdown pipe listener error on '{_pipeName}': {ex.Message}");
                try
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> HandleClientConnectionAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        using StreamReader reader = new(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        // Responses are written directly to the pipe with cancellation, so disposing
        // a buffered writer cannot attempt a second, synchronous flush on failure.

        using CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(TimeSpan.FromSeconds(20));

        string line = await ReadBoundedRequestAsync(reader, requestCts.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
        {
            await WriteResponseAsync(server, new MaintenancePipeResponse
            {
                Accepted = false,
                Error = "Empty maintenance request.",
            }, requestCts.Token).ConfigureAwait(false);
            return false;
        }

        MaintenancePipeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<MaintenancePipeRequest>(line, _jsonOptions);
        }
        catch (JsonException ex)
        {
            await WriteResponseAsync(server, new MaintenancePipeResponse
            {
                Accepted = false,
                Error = $"Malformed maintenance request: {ex.Message}",
            }, requestCts.Token).ConfigureAwait(false);
            return false;
        }

        if (request is null || !string.Equals(request.Command, COMMAND_PREPARE_MAINTENANCE_SHUTDOWN, StringComparison.OrdinalIgnoreCase))
        {
            await WriteResponseAsync(server, new MaintenancePipeResponse
            {
                Accepted = false,
                Error = $"Unsupported maintenance command '{request?.Command}'.",
            }, requestCts.Token).ConfigureAwait(false);
            return false;
        }

        string reason = string.IsNullOrWhiteSpace(request.Reason) ? "fastpatch" : request.Reason;
        _logger.Info<AppStopLog>($"Received maintenance shutdown pipe request (Reason: '{reason}').");

        MaintenanceShutdownResponseIpcEntity? serviceResponse =
            await _connectionManager.PrepareMaintenanceShutdownAsync(reason, requestCts.Token).ConfigureAwait(false);

        if (serviceResponse is null)
        {
            await WriteResponseAsync(server, new MaintenancePipeResponse
            {
                Accepted = false,
                Error = "VPN service did not confirm maintenance shutdown.",
            }, requestCts.Token).ConfigureAwait(false);
            return false;
        }

        MaintenancePipeResponse pipeResponse = new()
        {
            Accepted = true,
            WasConnectionActive = serviceResponse.WasConnectionActive,
            WasKillSwitchArmed = serviceResponse.WasKillSwitchArmed,
            KillSwitchMode = serviceResponse.KillSwitchMode.ToString(),
            IsPersistentProtectionVerified = serviceResponse.IsPersistentProtectionVerified,
        };

        // Once the service has accepted maintenance, the client must exit even if the
        // installer dies before reading the acknowledgement. Its durable reconnect state
        // is already saved. Recovery can release the service reservation and restart us.
        // WaitForPipeDrain is synchronous and has no cancellation or timeout.
        try
        {
            await WriteResponseAsync(server, pipeResponse, requestCts.Token).ConfigureAwait(false);
            // Allow the worker to consume the response before closing the server end.
            // EOF is the normal acknowledgement; timeout is harmless after preparation.
            using CancellationTokenSource drainDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            _ = await reader.ReadAsync(new char[1].AsMemory(), drainDeadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn<AppLog>($"Maintenance was accepted but acknowledgement delivery failed: {ex.Message}");
        }
        return true;
    }

    private static async Task<string> ReadBoundedRequestAsync(TextReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[2048];
        for (int length = 0; length < buffer.Length; length++)
        {
            if (await reader.ReadAsync(buffer.AsMemory(length, 1), cancellationToken).ConfigureAwait(false) != 1)
                throw new IOException("Incomplete maintenance request.");
            if (buffer[length] == '\n')
                return new string(buffer, 0, length);
        }
        throw new IOException("Maintenance request exceeds the size limit.");
    }

    private static async Task WriteResponseAsync(Stream pipe, MaintenancePipeResponse response, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, _jsonOptions) + "\n");
        await pipe.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static PipeSecurity CreateAdminOnlyPipeSecurity()
    {
        PipeSecurity security = new();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        return security;
    }

    private sealed class MaintenancePipeRequest
    {
        public string? Command { get; set; }
        public string? Reason { get; set; }
    }

    private sealed class MaintenancePipeResponse
    {
        public bool Accepted { get; set; }
        public bool WasConnectionActive { get; set; }
        public bool WasKillSwitchArmed { get; set; }
        public string? KillSwitchMode { get; set; }
        public bool IsPersistentProtectionVerified { get; set; }
        public string? Error { get; set; }
    }
}
