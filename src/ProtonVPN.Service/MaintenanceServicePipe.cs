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

using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.AppServiceLogs;
using ProtonVPN.Service.StateMachine;

namespace ProtonVPN.Service;

// SCM custom controls are not administrator-only on a default Windows service DACL.
// Keep maintenance and cancellation on a separate, local administrator-only endpoint.
internal sealed class MaintenanceServicePipe
{
    internal const string PipeName = "ProtonVPN-Maintenance-Service-v2";

    public MaintenanceServicePipe(IMaintenanceShutdownCoordinator coordinator, IVpnConnectionStateMachine stateMachine,
        ILogger logger, CancellationToken stopping)
    {
        _ = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using NamedPipeServerStream pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut,
                        1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, CreateSecurity());
                    await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                    using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    deadline.CancelAfter(TimeSpan.FromSeconds(20));
                    using StreamReader reader = new(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                    // Use direct cancellable writes rather than a buffered writer with synchronous disposal.
                    JsonObject response;
                    try
                    {
                        // Bounded input, even for an administrator client.
                        char[] buffer = new char[2048];
                        int length = 0;
                        while (length < buffer.Length)
                        {
                            if (await reader.ReadAsync(buffer.AsMemory(length, 1), deadline.Token).ConfigureAwait(false) != 1)
                                throw new IOException("Incomplete maintenance request.");
                            if (buffer[length] == '\n') break;
                            length++;
                        }
                        if (length == buffer.Length) throw new IOException("Maintenance request too large.");
                        JsonObject request = JsonNode.Parse(new string(buffer, 0, length))!.AsObject();
                        string? command = request["command"]?.GetValue<string>();
                        if (command == "cancel-maintenance")
                        {
                            coordinator.CancelMaintenance();
                            response = new JsonObject { ["accepted"] = true, ["wasConnectionActive"] = false,
                                ["wasKillSwitchArmed"] = false, ["killSwitchMode"] = "Off",
                                ["isPersistentProtectionVerified"] = false };
                        }
                        else if (command is "prepare-maintenance-shutdown" or "confirm-maintenance")
                        {
                            MaintenanceShutdownResult result = command == "confirm-maintenance"
                                ? coordinator.GetPreparedResult() ?? throw new InvalidOperationException("No completed maintenance reservation.")
                                : await coordinator.PrepareAsync(
                                    token => stateMachine.PrepareMaintenanceShutdownAsync("service-pipe", token), deadline.Token).ConfigureAwait(false);
                            response = new JsonObject { ["accepted"] = true,
                                ["wasConnectionActive"] = result.WasConnectionActive,
                                ["wasKillSwitchArmed"] = result.WasKillSwitchArmed,
                                ["killSwitchMode"] = result.KillSwitchMode.ToString(),
                                ["isPersistentProtectionVerified"] = result.IsPersistentProtectionVerified };
                        }
                        else throw new InvalidDataException("Unsupported maintenance command.");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        response = new JsonObject { ["accepted"] = false, ["error"] = ex.Message };
                    }

                    byte[] bytes = Encoding.UTF8.GetBytes(response.ToJsonString() + "\n");
                    await pipe.WriteAsync(bytes.AsMemory(), deadline.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
                    // Give the peer a bounded opportunity to read before disconnecting.
                    using CancellationTokenSource drain = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    drain.CancelAfter(TimeSpan.FromSeconds(2));
                    try { _ = await reader.ReadAsync(new char[1].AsMemory(), drain.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.Error<AppServiceStopFailedLog>("Maintenance service pipe request failed.", ex);
                    try { await Task.Delay(250, stopping).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }
        });
    }

    internal static PipeSecurity CreateSecurity()
    {
        PipeSecurity security = new();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
