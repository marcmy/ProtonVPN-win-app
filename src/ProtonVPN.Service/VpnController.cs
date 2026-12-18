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
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ProtonVPN.Common.Core.Helpers;
using ProtonVPN.Common.Core.LocalAgent;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.Common.Legacy.Threading;
using ProtonVPN.Common.Legacy.Vpn;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.ConnectLogs;
using ProtonVPN.Logging.Contracts.Events.DisconnectLogs;
using ProtonVPN.ProcessCommunication.Contracts.Controllers;
using ProtonVPN.ProcessCommunication.Contracts.Entities.LocalAgent;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Settings;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.Service.ControllerRetries;
using ProtonVPN.Service.ProcessCommunication;
using ProtonVPN.Service.ServerHealth;
using ProtonVPN.Service.Settings;
using ProtonVPN.Service.SplitTunneling;
using ProtonVPN.Service.StateMachine;
using ProtonVPN.Service.Vpn;
using ProtonVPN.Vpn.Connection;
using ProtonVPN.Vpn.LocalAgent;
using ProtonVPN.Vpn.PortMapping;

namespace ProtonVPN.Service;

public class VpnController : IVpnController
{
    private readonly ILogger _logger;
    private readonly IServiceSettings _serviceSettings;
    private readonly ITaskQueue _taskQueue;
    private readonly IPortMappingProtocolClient _portMappingProtocolClient;
    private readonly IClientControllerSender _appControllerCaller;
    private readonly IEntityMapper _entityMapper;
    private readonly ILocalAgentTlsCredentialsCache _localAgentTlsCredentialsCache;
    private readonly IControllerRetryManager _controllerRetryManager;
    private readonly IServerHealthProbeService _serverHealthProbeService;
    private readonly IVpnConnectionStateMachine _stateMachine;
    private readonly ITunnelOrchestrator _tunnelOrchestrator;
    private readonly ILocalAgent _localAgent;
    private readonly ILocalAgentEventReceiver _localAgentEventReceiver;
    private readonly IFolderAppMonitor _folderAppMonitor;
    private readonly IMaintenanceShutdownCoordinator _maintenanceShutdownCoordinator;

    public VpnController(
        ILogger logger,
        IServiceSettings serviceSettings,
        ITaskQueue taskQueue,
        IPortMappingProtocolClient portMappingProtocolClient,
        IClientControllerSender appControllerCaller,
        IEntityMapper entityMapper,
        ILocalAgentTlsCredentialsCache localAgentTlsCredentialsCache,
        IControllerRetryManager controllerRetryManager,
        IVpnConnectionStateMachine stateMachine,
        ITunnelOrchestrator tunnelOrchestrator,
        ILocalAgent localAgent,
        ILocalAgentEventReceiver localAgentEventReceiver,
        IServerHealthProbeService serverHealthProbeService,
        IFolderAppMonitor folderAppMonitor,
        IMaintenanceShutdownCoordinator maintenanceShutdownCoordinator)
    {
        _logger = logger;
        _serviceSettings = serviceSettings;
        _taskQueue = taskQueue;
        _portMappingProtocolClient = portMappingProtocolClient;
        _appControllerCaller = appControllerCaller;
        _entityMapper = entityMapper;
        _localAgentTlsCredentialsCache = localAgentTlsCredentialsCache;
        _controllerRetryManager = controllerRetryManager;
        _stateMachine = stateMachine;
        _tunnelOrchestrator = tunnelOrchestrator;
        _localAgent = localAgent;
        _localAgentEventReceiver = localAgentEventReceiver;
        _serverHealthProbeService = serverHealthProbeService;
        _folderAppMonitor = folderAppMonitor;
        _maintenanceShutdownCoordinator = maintenanceShutdownCoordinator;
    }

    private IDisposable BeginConnectionOperation(CancellationToken cancelToken)
    {
        cancelToken.ThrowIfCancellationRequested();
        return _maintenanceShutdownCoordinator.TryBeginOperation() ??
            throw new InvalidOperationException("VPN service is preparing or awaiting maintenance shutdown.");
    }

    public async Task Connect(ConnectionRequestIpcEntity connectionRequest, CancellationToken cancelToken)
    {
        using IDisposable operation = BeginConnectionOperation(cancelToken);
        Ensure.NotNull(connectionRequest, nameof(connectionRequest));
        _controllerRetryManager.EnforceRetryId(connectionRequest);

        _logger.Info<ConnectLog>("Connect requested");

        if (_stateMachine.LastError == VpnError.BaseFilteringEngineServiceNotRunning || cancelToken.IsCancellationRequested)
        {
            return;
        }

        _serviceSettings.Apply(connectionRequest.Settings);

        VpnConfig config = _entityMapper.Map<VpnConfigIpcEntity, VpnConfig>(connectionRequest.Config);
        config.OpenVpnAdapter = _serviceSettings.OpenVpnAdapter;
        IReadOnlyList<VpnHost> endpoints = _entityMapper.Map<VpnServerIpcEntity, VpnHost>(connectionRequest.Servers);
        VpnCredentials credentials = _entityMapper.Map<VpnCredentialsIpcEntity, VpnCredentials>(connectionRequest.Credentials);
        if (string.IsNullOrEmpty(credentials.ClientCertPem) &&
            string.IsNullOrEmpty(credentials.Username) &&
            string.IsNullOrEmpty(credentials.Password))
        {
            _logger.Error<ConnectLog>("Connection credentials are missing, aborting connection.");
            return;
        }

        if (string.IsNullOrEmpty(credentials.ClientCertPem))
        {
            await _localAgentTlsCredentialsCache.ClearAsync(cancelToken);
        }
        else
        {
            await _localAgentTlsCredentialsCache.SetAsync(new LocalAgentTlsCredentials(
                new ConnectionCertificate(credentials.ClientCertPem, credentials.ClientCertificateExpirationDateUtc),
                credentials.ClientKeyPair), cancelToken);
        }

        cancelToken.ThrowIfCancellationRequested();
        _stateMachine.Connect(endpoints, config, credentials, connectionRequest.RetryId);
    }

    public async Task Disconnect(DisconnectionRequestIpcEntity disconnectionRequest, CancellationToken cancelToken)
    {
        using IDisposable operation = BeginConnectionOperation(cancelToken);
        Ensure.NotNull(disconnectionRequest, nameof(disconnectionRequest));
        _controllerRetryManager.EnforceRetryId(disconnectionRequest);

        _logger.Info<DisconnectLog>($"Disconnect requested (Error: {disconnectionRequest.ErrorType}, Intent: {disconnectionRequest.Intent})");
        _serviceSettings.Apply(disconnectionRequest.Settings);

        VpnError error = _entityMapper.Map<VpnErrorTypeIpcEntity, VpnError>(disconnectionRequest.ErrorType);
        DisconnectionIntent intent = _entityMapper.Map<DisconnectionIntentIpcEntity, DisconnectionIntent>(disconnectionRequest.Intent);

        _stateMachine.Disconnect(error, intent);
    }

    public async Task<MaintenanceShutdownResponseIpcEntity> PrepareMaintenanceShutdown(
        MaintenanceShutdownRequestIpcEntity request,
        CancellationToken cancelToken)
    {
        Ensure.NotNull(request, nameof(request));

        _logger.Info<DisconnectLog>($"Maintenance shutdown requested (Reason: '{request.Reason}')");
        MaintenanceShutdownResult result = await _maintenanceShutdownCoordinator.PrepareAsync(
            token => _stateMachine.PrepareMaintenanceShutdownAsync(request.Reason, token), cancelToken);

        return new MaintenanceShutdownResponseIpcEntity
        {
            WasConnectionActive = result.WasConnectionActive,
            WasKillSwitchArmed = result.WasKillSwitchArmed,
            KillSwitchMode = (KillSwitchModeIpcEntity)result.KillSwitchMode,
            IsPersistentProtectionVerified = result.IsPersistentProtectionVerified,
            LastVpnProtocol = _entityMapper.Map<VpnProtocol, VpnProtocolIpcEntity>(result.LastVpnProtocol),
            LastEndpointIp = result.LastEndpointIp,
            LastLabel = result.LastLabel,
        };
    }

    public async Task UpdateLocalAgentTlsCredentialsAsync(LocalAgentTlsCredentialsIpcEntity credentialsIpcEntity, CancellationToken cancelToken)
    {
        using IDisposable operation = BeginConnectionOperation(cancelToken);
        LocalAgentTlsCredentials? credentials = _entityMapper.Map<LocalAgentTlsCredentialsIpcEntity, LocalAgentTlsCredentials>(credentialsIpcEntity);
        if (string.IsNullOrEmpty(credentials?.ConnectionCertificate?.Pem))
        {
            _logger.Error<ConnectLog>("Connection certificate is missing, aborting credentials update.");
            return;
        }

        await _localAgentTlsCredentialsCache.SetAsync(credentials, cancelToken);
    }

    public Task<NetworkTrafficIpcEntity> GetNetworkTraffic(CancellationToken cancelToken)
    {
        return Task.FromResult(_entityMapper.Map<NetworkTraffic, NetworkTrafficIpcEntity>(_tunnelOrchestrator.NetworkTraffic));
    }

    public Task<FolderScanStatusIpcEntity> GetFolderScanStatus(CancellationToken cancelToken) =>
        Task.FromResult(_folderAppMonitor.Status);

    public Task<FolderScanStatusIpcEntity> PrepareFolderRule(FolderScanRequestIpcEntity request, CancellationToken cancelToken)
    {
        Ensure.NotNull(request, nameof(request));
        return _folderAppMonitor.PrepareRuleAsync(request.FolderPath, cancelToken);
    }

    public Task<ServerHealthProbeResultIpcEntity> ProbeServerHealth(
        ServerHealthProbeRequestIpcEntity request,
        CancellationToken cancelToken)
    {
        Ensure.NotNull(request, nameof(request));
        return _serverHealthProbeService.ProbeAsync(request.Address, cancelToken, request.QuickFirstResponse);
    }

    public async Task ApplySettings(MainSettingsIpcEntity settings, CancellationToken cancelToken)
    {
        using IDisposable operation = BeginConnectionOperation(cancelToken);
        Ensure.NotNull(settings, nameof(settings));
        _serviceSettings.Apply(settings);
    }

    public async Task RepeatState(CancellationToken cancelToken)
    {
        _taskQueue.Enqueue(async () =>
        {
            await _appControllerCaller.SendCurrentVpnStateAsync();
        });
    }

    public async Task RepeatPortForwardingState(CancellationToken cancelToken)
    {
        _portMappingProtocolClient.RepeatState();
    }

    public async Task RequestNetShieldStats(CancellationToken cancelToken)
    {
        _localAgent.RequestNetShieldStats();
    }

    public async Task RequestConnectionDetails(CancellationToken cancelToken)
    {
        await _localAgentEventReceiver.RequestConnectionDetailsAsync(cancelToken);
    }
}
