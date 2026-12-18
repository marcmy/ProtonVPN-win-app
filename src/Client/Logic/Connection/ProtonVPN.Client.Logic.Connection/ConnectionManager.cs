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

using System.Data;
using ProtonVPN.Client.EventMessaging.Contracts;
using ProtonVPN.Client.Logic.Auth.Contracts;
using ProtonVPN.Client.Logic.Auth.Contracts.Messages;
using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Enums;
using ProtonVPN.Client.Logic.Connection.Contracts.GuestHole;
using ProtonVPN.Client.Logic.Connection.Contracts.Messages;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Features;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations.FreeServers;
using ProtonVPN.Client.Logic.Connection.Contracts.RequestCreators;
using ProtonVPN.Client.Logic.Connection.Contracts.SerializableEntities.Intents;
using ProtonVPN.Client.Logic.Connection.Extensions;
using ProtonVPN.Client.Logic.Connection.GuestHole;
using ProtonVPN.Client.Logic.Connection.Statistics;
using ProtonVPN.Client.Logic.Profiles.Contracts.Models;
using ProtonVPN.Client.Logic.Servers.Contracts;
using ProtonVPN.Client.Logic.Servers.Contracts.Models;
using ProtonVPN.Client.Logic.Services.Contracts;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Client.Settings.Contracts.Messages;
using ProtonVPN.Common.Core.Extensions;
using ProtonVPN.Common.Legacy.Abstract;
using ProtonVPN.Crypto.Contracts;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.AppLogs;
using ProtonVPN.Logging.Contracts.Events.ConnectionLogs;
using ProtonVPN.Logging.Contracts.Events.ConnectLogs;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Crypto;
using ProtonVPN.ProcessCommunication.Contracts.Entities.LocalAgent;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.StatisticalEvents.Contracts.Dimensions;
using ConnectionDetails = ProtonVPN.Client.Logic.Connection.Contracts.Models.ConnectionDetails;
using DisconnectionIntent = ProtonVPN.Common.Core.Networking.DisconnectionIntent;
using IpAddressInfo = ProtonVPN.Common.Core.Vpn.IpAddressInfo;
using VpnProtocol = ProtonVPN.Common.Core.Networking.VpnProtocol;

namespace ProtonVPN.Client.Logic.Connection;

public class ConnectionManager : IInternalConnectionManager, IGuestHoleConnector,
    IEventMessageReceiver<ConnectionDetailsIpcEntity>,
    IEventMessageReceiver<ConnectionCertificateUpdatedMessage>,
    IEventMessageReceiver<GuestHoleStatusChangedMessage>,
    IEventMessageReceiver<SettingChangedMessage>
{
    private readonly TimeSpan _reconnectInterval = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger;
    private readonly ISettings _settings;
    private readonly IVpnServiceCaller _vpnServiceCaller;
    private readonly IEventMessageSender _eventMessageSender;
    private readonly IEntityMapper _entityMapper;
    private readonly IConnectionRequestCreator _connectionRequestCreator;
    private readonly IReconnectionRequestCreator _reconnectionRequestCreator;
    private readonly IDisconnectionRequestCreator _disconnectionRequestCreator;
    private readonly IServersLoader _serversLoader;
    private readonly IFavoriteServersStorage _favoriteServersStorage;
    private readonly IGuestHoleServersFileStorage _guestHoleServersFileStorage;
    private readonly IGuestHoleConnectionRequestCreator _guestHoleConnectionRequestCreator;
    private readonly IGuestHoleDisconnectionRequestCreator _guestHoleDisconnectionRequestCreator;
    private readonly IConnectionStatisticalEventsManager _statisticalEventManager;
    private readonly IConnectionKeyManager _connectionKeyManager;
    private readonly IServersUpdater _serversUpdater;
    private readonly IMaintenanceReconnectStorage? _maintenanceReconnectStorage;
    private readonly IInterruptedConnectionStorage? _interruptedConnectionStorage;
    private readonly object _interruptedConnectionLock = new();
    private bool _suppressInterruptedConnection;
    private string? _lastInterruptedConnectionFingerprint;
    private InterruptedConnectionAttempt? _pendingInterruptedConnection;
    private readonly SemaphoreSlim _connectionDispatch = new(1, 1);

    private sealed class InterruptedConnectionAttempt(IConnectionIntent intent)
    {
        public IConnectionIntent Intent { get; } = intent;
        public Guid RequestId { get; set; }
    }

    private DateTime _minReconnectionDateUtc = DateTime.MinValue;

    private bool _isNetworkBlocked;
    private bool _isConnectionStatusHandled;
    private bool _isGuestHoleActive;
    private bool _wasNetworkBlockedBeforeGuestHole;
    private volatile bool _isMaintenanceShutdownInProgress;
    private readonly object _maintenanceOperationLock = new();
    private int _activeConnectionOperations;

    private VpnStateIpcEntity? _cachedMessage;
    private IpAddressInfo? _cachedServerIpAddress;

    private VpnStatusIpcEntity? _currentStatus = VpnStatusIpcEntity.Disconnected;
    private VpnErrorTypeIpcEntity? _currentError = VpnErrorTypeIpcEntity.None;

    private IConnectionIntent? _lastBroadcastConnectionIntent;

    public ConnectionStatus ConnectionStatus { get; private set; }
    public IConnectionIntent? CurrentConnectionIntent { get; private set; }
    public ConnectionDetails? CurrentConnectionDetails { get; private set; }

    public bool IsDisconnected => ConnectionStatus == ConnectionStatus.Disconnected;
    public bool IsConnecting => ConnectionStatus == ConnectionStatus.Connecting;
    public bool IsConnected => ConnectionStatus == ConnectionStatus.Connected;
    public bool IsConnectAllowed => !IsMaintenanceShutdownInProgress &&
        _currentError != VpnErrorTypeIpcEntity.BaseFilteringEngineServiceNotRunning;
    public bool IsNetworkBlocked => _isNetworkBlocked;
    public bool IsTwoFactorError => !IsDisconnected && _currentError.IsTwoFactorError();
    public bool IsMobileHotspotError => _currentError == VpnErrorTypeIpcEntity.InterfaceHasForwardingEnabled;
    public bool IsMaintenanceShutdownInProgress => _isMaintenanceShutdownInProgress;

    public ConnectionManager(
        ILogger logger,
        ISettings settings,
        IVpnServiceCaller vpnServiceCaller,
        IEventMessageSender eventMessageSender,
        IEntityMapper entityMapper,
        IConnectionRequestCreator connectionRequestCreator,
        IReconnectionRequestCreator reconnectionRequestCreator,
        IDisconnectionRequestCreator disconnectionRequestCreator,
        IServersLoader serversLoader,
        IFavoriteServersStorage favoriteServersStorage,
        IGuestHoleServersFileStorage guestHoleServersFileStorage,
        IGuestHoleConnectionRequestCreator guestHoleConnectionRequestCreator,
        IGuestHoleDisconnectionRequestCreator guestHoleDisconnectionRequestCreator,
        IConnectionStatisticalEventsManager statisticalEventManager,
        IConnectionKeyManager connectionKeyManager,
        IServersUpdater serversUpdater,
        IMaintenanceReconnectStorage? maintenanceReconnectStorage = null,
        IInterruptedConnectionStorage? interruptedConnectionStorage = null)
    {
        _logger = logger;
        _settings = settings;
        _vpnServiceCaller = vpnServiceCaller;
        _eventMessageSender = eventMessageSender;
        _entityMapper = entityMapper;
        _connectionRequestCreator = connectionRequestCreator;
        _reconnectionRequestCreator = reconnectionRequestCreator;
        _disconnectionRequestCreator = disconnectionRequestCreator;
        _serversLoader = serversLoader;
        _favoriteServersStorage = favoriteServersStorage;
        _guestHoleServersFileStorage = guestHoleServersFileStorage;
        _guestHoleConnectionRequestCreator = guestHoleConnectionRequestCreator;
        _guestHoleDisconnectionRequestCreator = guestHoleDisconnectionRequestCreator;
        _statisticalEventManager = statisticalEventManager;
        _connectionKeyManager = connectionKeyManager;
        _serversUpdater = serversUpdater;
        _maintenanceReconnectStorage = maintenanceReconnectStorage;
        _interruptedConnectionStorage = interruptedConnectionStorage;
    }

    // Keep ordinary operations' existing concurrency semantics, but do not allow
    // maintenance to begin while one is in flight (including async request creation).
    private ConnectionOperation? TryBeginConnectionOperation()
    {
        lock (_maintenanceOperationLock)
        {
            if (_isMaintenanceShutdownInProgress)
            {
                _logger.Warn<ConnectLog>("Connection operation ignored during maintenance shutdown.");
                return null;
            }

            _activeConnectionOperations++;
            return new ConnectionOperation(this);
        }
    }

    private sealed class ConnectionOperation(ConnectionManager owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._maintenanceOperationLock)
            {
                owner._activeConnectionOperations--;
            }
        }
    }

    private bool TryBeginMaintenance()
    {
        lock (_maintenanceOperationLock)
        {
            if (_isMaintenanceShutdownInProgress || _activeConnectionOperations != 0 || _isGuestHoleActive)
                return false;

            _isMaintenanceShutdownInProgress = true;
            return true;
        }
    }

    private void EndFailedMaintenance()
    {
        lock (_maintenanceOperationLock)
        {
            _isMaintenanceShutdownInProgress = false;
        }
    }

    public Task ConnectAsync(
        VpnTriggerDimension connectionTrigger,
        IConnectionIntent? connectionIntent = null)
    {
        return ConnectAsync(connectionTrigger, connectionIntent, reconnectPreference: null);
    }

    public async Task ConnectAsync(
        VpnTriggerDimension connectionTrigger,
        IConnectionIntent? connectionIntent,
        ConnectionReconnectPreference? reconnectPreference)
    {
        using ConnectionOperation? operation = TryBeginConnectionOperation();
        if (operation is null)
            return;

        if (reconnectPreference is null)
        {
            _maintenanceReconnectStorage?.Clear();
        }

        if (_isGuestHoleActive)
        {
            await DisconnectFromGuestHoleAsync(DisconnectionIntent.Unexpected, VpnError.NoneKeepEnabledKillSwitch);
        }

        _statisticalEventManager.SetConnectionAttempt(connectionTrigger, ConnectionStatus);

        connectionIntent ??= _settings.VpnPlan.IsPaid ? ConnectionIntent.Default : ConnectionIntent.FreeDefault;
        connectionIntent = ChangeConnectionIntent(connectionIntent, CreateNewIntentIfUserPlanIsFree);

        InterruptedConnectionAttempt attempt = BeginInterruptedConnectionAttempt(connectionIntent);

        _logger.Info<ConnectTriggerLog>($"[CONNECTION_PROCESS] Connection attempt to: {connectionIntent}. Triggered by {connectionTrigger}.", stackTraceDepth: 2);

        await _serversUpdater.UpdateOverdueLoadsAsync();

        ConnectionRequestIpcEntity request = reconnectPreference is null
            ? await _connectionRequestCreator.CreateAsync(connectionIntent)
            : await _connectionRequestCreator.CreateAsync(connectionIntent, reconnectPreference);

        await SendRequestIfValidAsync(request, attempt);
    }

    public async Task ConnectToGuestHoleAsync()
    {
        using ConnectionOperation? operation = TryBeginConnectionOperation();
        if (operation is null)
            throw new GuestHoleException("Maintenance shutdown is in progress.");

        IOrderedEnumerable<GuestHoleServerContract> servers = (await _guestHoleServersFileStorage.GetAsync()).OrderBy(_ => Random.Shared.Next());
        if (!servers.Any())
        {
            throw new GuestHoleException("No guest hole servers provided.");
        }

        _wasNetworkBlockedBeforeGuestHole = _isNetworkBlocked;
        CurrentConnectionIntent = null;

        ConnectionRequestIpcEntity request = await _guestHoleConnectionRequestCreator.CreateAsync(servers);

        _logger.Info<ConnectTriggerLog>("Guest hole connection requested.");
        await _vpnServiceCaller.ConnectAsync(request);
    }

    public Task DisconnectFromGuestHoleAsync()
    {
        DisconnectionIntent intent = _wasNetworkBlockedBeforeGuestHole
            ? DisconnectionIntent.Unexpected
            : DisconnectionIntent.UserRequested;
        VpnError error = _wasNetworkBlockedBeforeGuestHole
            ? VpnError.NoneKeepEnabledKillSwitch
            : VpnError.None;

        return DisconnectFromGuestHoleAsync(intent, error);
    }

    private async Task DisconnectFromGuestHoleAsync(DisconnectionIntent intent, VpnError error)
    {
        using ConnectionOperation? operation = TryBeginConnectionOperation();
        if (operation is null)
            return;

        CurrentConnectionIntent = null;

        DisconnectionRequestIpcEntity request = _guestHoleDisconnectionRequestCreator.Create(error, intent);

        await _vpnServiceCaller.DisconnectAsync(request);
    }

    private IConnectionIntent CreateNewIntentIfUserPlanIsFree(IConnectionIntent connectionIntent)
    {
        if (_settings.VpnPlan.IsPaid)
        {
            return connectionIntent;
        }

        ILocationIntent locationIntent = connectionIntent.Location.IsForPaidUsersOnly
            ? FreeServerLocationIntent.Default
            : connectionIntent.Location;

        IFeatureIntent? featureIntent = connectionIntent.Feature is null || connectionIntent.Feature.IsForPaidUsersOnly
            ? null
            : connectionIntent.Feature;

        return new ConnectionIntent(locationIntent, featureIntent);
    }

    private async Task<bool> SendRequestIfValidAsync(ConnectionRequestIpcEntity request, InterruptedConnectionAttempt attempt)
    {
        await _connectionDispatch.WaitAsync();
        try
        {
            VpnError error = request.GetVpnError();
            Task dispatch;
            lock (_interruptedConnectionLock)
            {
                // A more recent connect/reconnect/disconnect supersedes work that was still being prepared.
                if (!ReferenceEquals(_pendingInterruptedConnection, attempt) ||
                    !ReferenceEquals(CurrentConnectionIntent, attempt.Intent) || _suppressInterruptedConnection)
                    return false;

                if (error == VpnError.None)
                {
                    if (request.RetryId == Guid.Empty)
                        request.RetryId = Guid.NewGuid();
                    attempt.RequestId = request.RetryId;
                    dispatch = _vpnServiceCaller.ConnectAsync(request);
                }
                else
                {
                    _logger.Error<ConnectionErrorLog>($"Failed to connect due to '{error}' error detected.");
                    _statisticalEventManager.SetDisconnectionAttempt(VpnTriggerDimension.Auto, ConnectionStatus);
                    CurrentConnectionIntent = null;
                    _pendingInterruptedConnection = null;
                    dispatch = _vpnServiceCaller.DisconnectAsync(_disconnectionRequestCreator.Create(error, DisconnectionIntent.Unexpected));
                }
            }

            await dispatch;
            if (error != VpnError.None)
                _eventMessageSender.Send(new ConnectionErrorMessage { VpnError = error });
            return error == VpnError.None;
        }
        finally
        {
            _connectionDispatch.Release();
        }
    }

    /// <returns>True if reconnecting. False if not.</returns>
    public async Task<bool> ReconnectIfNotRecentlyReconnectedAsync()
    {
        if (DateTime.UtcNow > _minReconnectionDateUtc)
        {
            return await ReconnectAsync(VpnTriggerDimension.Auto);
        }

        return false;
    }

    /// <summary>Reconnects if the most recent action was a Connect and not a Disconnect.</summary>
    /// <returns>True if reconnecting. False if not.</returns>
    public async Task<bool> ReconnectAsync(VpnTriggerDimension reconnectionTrigger)
    {
        using ConnectionOperation? operation = TryBeginConnectionOperation();
        if (operation is null)
            return false;

        // If there is no internet connection or the attempt to reach the guest hole servers fails,
        // we should not trigger reconnection logic, since all guest hole servers have already been tried.
        if (_isGuestHoleActive)
        {
            return false;
        }

        _minReconnectionDateUtc = DateTime.UtcNow + _reconnectInterval;

        IConnectionIntent? connectionIntent = CurrentConnectionIntent;
        if (connectionIntent is null)
        {
            await DisconnectAsync(VpnTriggerDimension.Auto, DisconnectionIntent.Unexpected);
            return false;
        }

        _statisticalEventManager.SetReconnectionAttempt(reconnectionTrigger, ConnectionStatus);

        connectionIntent = ChangeConnectionIntent(connectionIntent, CreateNewIntentIfUserPlanIsFree);

        InterruptedConnectionAttempt attempt = BeginInterruptedConnectionAttempt(connectionIntent);

        _logger.Info<ConnectTriggerLog>($"[CONNECTION_PROCESS] Reconnection attempt to: {connectionIntent}. Triggered by {reconnectionTrigger}.", stackTraceDepth: 1);

        await _serversUpdater.UpdateOverdueLoadsAsync();

        ConnectionRequestIpcEntity request = await _reconnectionRequestCreator.CreateAsync(connectionIntent);

        return await SendRequestIfValidAsync(request, attempt);
    }

    public Task DisconnectAsync(VpnTriggerDimension disconnectionTrigger)
    {
        return DisconnectAsync(disconnectionTrigger, DisconnectionIntent.UserRequested, VpnError.None);
    }

    public async Task DisconnectAsync(
        VpnTriggerDimension disconnectionTrigger,
        DisconnectionIntent disconnectionIntent,
        VpnError vpnError = VpnError.None)
    {
        using ConnectionOperation? operation = TryBeginConnectionOperation();
        if (operation is null)
            return;

        if (disconnectionIntent == DisconnectionIntent.UserRequested)
        {
            _maintenanceReconnectStorage?.Clear();
            ForgetInterruptedConnection();
        }

        _statisticalEventManager.SetDisconnectionAttempt(disconnectionTrigger, ConnectionStatus);

        _logger.Info<ConnectTriggerLog>(
            $"[CONNECTION_PROCESS] Disconnection attempt (Intent: {disconnectionIntent}, Error: {vpnError}). Triggered by {disconnectionTrigger}.",
            stackTraceDepth: 2);

        lock (_interruptedConnectionLock)
        {
            CurrentConnectionIntent = null;
            _pendingInterruptedConnection = null;
        }

        DisconnectionRequestIpcEntity request = _disconnectionRequestCreator.Create(vpnError, disconnectionIntent);
        await _connectionDispatch.WaitAsync();
        try
        {
            await _vpnServiceCaller.DisconnectAsync(request);
        }
        finally
        {
            _connectionDispatch.Release();
        }
    }

    public async Task<MaintenanceShutdownResponseIpcEntity?> PrepareMaintenanceShutdownAsync(
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (!TryBeginMaintenance())
        {
            _logger.Warn<ConnectLog>("Maintenance deferred because a connection operation is in progress.");
            return null;
        }

        bool wasActive = !IsDisconnected && !_isGuestHoleActive;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (wasActive)
            {
                // Status can arrive before the cached intent has been reconstructed on startup.
                // Never silently discard a live connection's restart intent.
                IConnectionIntent intent = CurrentConnectionIntent ?? CurrentConnectionDetails?.OriginalConnectionIntent ??
                    (_settings.VpnPlan.IsPaid ? ConnectionIntent.Default : ConnectionIntent.FreeDefault);
                ConnectionDetails? details = CurrentConnectionDetails;
                MaintenanceReconnectState state = new()
                {
                    ProfileId = intent is IConnectionProfile profile ? profile.Id : null,
                    ConnectionIntent = _entityMapper.Map<IConnectionIntent, SerializableConnectionIntent>(intent),
                    Preference = details is null
                        ? null
                        : new ConnectionReconnectPreference
                        {
                            PreferredServerId = details.ServerId,
                            PreferredPhysicalServerId = details.PhysicalServerId,
                            PreferredEntryIp = details.EntryIpAddress,
                            PreferredLabel = details.PhysicalServer.Label,
                            PreferredProtocol = details.Protocol,
                        },
                    CreatedAtUtc = DateTime.UtcNow,
                    WasKillSwitchArmed = _isNetworkBlocked || _settings.IsKillSwitchEnabled,
                };
                if (_maintenanceReconnectStorage is null || state.ConnectionIntent is null)
                    throw new InvalidOperationException("Maintenance reconnect state could not be prepared.");

                // A save failure must abort before calling the service to disconnect.
                _maintenanceReconnectStorage.Save(state);
            }
            else
            {
                _maintenanceReconnectStorage?.Clear();
            }

            cancellationToken.ThrowIfCancellationRequested();
            Result<MaintenanceShutdownResponseIpcEntity> response = await _vpnServiceCaller.PrepareMaintenanceShutdownAsync(
                new MaintenanceShutdownRequestIpcEntity { Reason = reason },
                cancellationToken);

            if (response.Success && response.Value is not null)
            {
                return response.Value;
            }

            EndFailedMaintenance();
            return null;
        }
        catch (Exception ex)
        {
            EndFailedMaintenance();
            _logger.Error<ConnectLog>("Failed to prepare maintenance shutdown with VPN service.", ex);
            return null;
        }
    }

    public async Task HandleAsync(VpnStateIpcEntity message)
    {
        _cachedMessage = message;

        IConnectionIntent connectionIntent = CurrentConnectionIntent ?? ConnectionIntent.Default;
        bool isToForceStatusUpdate = _isNetworkBlocked != message.NetworkBlocked || !_isConnectionStatusHandled;

        _isConnectionStatusHandled = true;
        _isNetworkBlocked = message.NetworkBlocked;

        if (_isGuestHoleActive)
        {
            CurrentConnectionDetails = null;
        }
        else
        {
            if (message.Status is VpnStatusIpcEntity.Pinging or VpnStatusIpcEntity.Connected)
            {
                VpnProtocol vpnProtocol = _entityMapper.Map<VpnProtocolIpcEntity, VpnProtocol>(message.VpnProtocol);
                Server? server = GetCurrentServer(message, vpnProtocol);
                PhysicalServer? physicalServer = server?.Servers.FirstOrDefault(FilterPhysicalServerByVpnState(message, vpnProtocol));

                if (server is not null && physicalServer is not null)
                {
                    _favoriteServersStorage.SetCurrentServerId(server.Id);

                    if (CurrentConnectionDetails is null || !CurrentConnectionDetails.OriginalConnectionIntent.IsSameAs(connectionIntent))
                    {
                        CurrentConnectionDetails = new ConnectionDetails(
                            connectionIntent,
                            server,
                            physicalServer,
                            vpnProtocol,
                            message.EndpointPort);
                    }
                    else
                    {
                        CurrentConnectionDetails.UpdateServer(server, physicalServer, vpnProtocol, message.EndpointPort);
                    }

                    if (_cachedServerIpAddress is not null)
                    {
                        CurrentConnectionDetails.UpdateServerIpAddress(_cachedServerIpAddress.Value);
                        _cachedServerIpAddress = null;
                    }
                }
                else if (server is null)
                {
                    _logger.Error<AppLog>($"The status changed to Connected but the associated Server is null. Error: '{message.Error}' " +
                                            $"NetworkBlocked: '{message.NetworkBlocked}' " +
                                            $"Status: '{message.Status}' EntryIp: '{message.EndpointIp}' Label: '{message.Label}' " +
                                            $"NetworkAdapterType: '{message.OpenVpnAdapterType}' VpnProtocol: '{message.VpnProtocol}'");

                    // VPNWIN-2105 - Either (1) Reconnect without last server, or (2) Delete this comment
                    await ReconnectAsync(VpnTriggerDimension.Auto);
                }
                else // Tier is too low for the connected server
                {
                    await ReconnectIfNotRecentlyReconnectedAsync();
                }
            }
            else if (message.Status == VpnStatusIpcEntity.Disconnected)
            {
                CurrentConnectionDetails = null;
                _favoriteServersStorage.SetCurrentServerId(null);
            }
        }

        if (!_isGuestHoleActive && !IsMaintenanceShutdownInProgress)
        {
            RememberInterruptedConnection(message);
        }

        if (message.Status != VpnStatusIpcEntity.ActionRequired ||
            message.Error.IsTwoFactorError())
        {
            SetConnectionStatus(message.Status, message.Error, isToForceStatusUpdate);
        }
    }

    private InterruptedConnectionAttempt BeginInterruptedConnectionAttempt(IConnectionIntent intent)
    {
        lock (_interruptedConnectionLock)
        {
            CurrentConnectionIntent = intent;
            _suppressInterruptedConnection = false;
            // Do not replace the confirmed record with an intent that is still being prepared.
            return _pendingInterruptedConnection = new(intent);
        }
    }

    public void ForgetInterruptedConnection()
    {
        lock (_interruptedConnectionLock)
        {
            _suppressInterruptedConnection = true;
            _pendingInterruptedConnection = null;
            _lastInterruptedConnectionFingerprint = null;
            _interruptedConnectionStorage?.Clear();
        }
    }

    private void RememberInterruptedConnection(VpnStateIpcEntity message)
    {
        lock (_interruptedConnectionLock)
        {
            if (_suppressInterruptedConnection || _interruptedConnectionStorage is null)
                return;

            if (!_settings.IsResumeInterruptedConnectionEnabled ||
                _pendingInterruptedConnection is not { } attempt ||
                attempt.RequestId == Guid.Empty || message.ConnectionRequestId != attempt.RequestId ||
                message.Status != VpnStatusIpcEntity.Connected ||
                !ReferenceEquals(CurrentConnectionIntent, attempt.Intent) ||
                CurrentConnectionDetails is not { } details ||
                !FilterPhysicalServerByVpnState(message, details.Protocol)(details.PhysicalServer))
                return;

            // Only the service-confirmed request can publish a snapshot. Keep the ID
            // for subsequent status updates, including service-internal reconnects.
            IConnectionIntent intent = attempt.Intent;

            try
            {
                MaintenanceReconnectState state = new()
                {
                    ProfileId = intent is IConnectionProfile profile ? profile.Id : null,
                    ConnectionIntent = _entityMapper.Map<IConnectionIntent, SerializableConnectionIntent>(intent),
                    Preference = new ConnectionReconnectPreference
                    {
                        PreferredServerId = details.ServerId,
                        PreferredPhysicalServerId = details.PhysicalServerId,
                        PreferredEntryIp = details.EntryIpAddress,
                        PreferredLabel = details.PhysicalServer.Label,
                        PreferredProtocol = details.Protocol,
                    },
                };
                if (state.ConnectionIntent is null) return;
                string fingerprint = _settings.UserId + ":" + System.Text.Json.JsonSerializer.Serialize(state);
                if (fingerprint == _lastInterruptedConnectionFingerprint) return;
                _interruptedConnectionStorage.Save(state);
                _lastInterruptedConnectionFingerprint = fingerprint;
            }
            catch (Exception ex)
            {
                _logger.Warn<ConnectLog>("Could not remember the active connection for interrupted startup recovery.", ex);
            }
        }
    }

    private Server? GetCurrentServer(VpnStateIpcEntity state, VpnProtocol vpnProtocol)
    {
        return _serversLoader.GetServers().FirstOrDefault(s => s.Servers.Any(FilterPhysicalServerByVpnState(state, vpnProtocol)));
    }

    private Func<PhysicalServer, bool> FilterPhysicalServerByVpnState(VpnStateIpcEntity state, VpnProtocol vpnProtocol)
    {
        return physicalServer => physicalServer.Label == state.Label
            && (physicalServer.EntryIp == state.EndpointIp ||
                (physicalServer.RelayIpByProtocol is not null &&
                 physicalServer.RelayIpByProtocol.ContainsKey(vpnProtocol) &&
                 physicalServer.RelayIpByProtocol[vpnProtocol] == state.EndpointIp));
    }

    private void SetConnectionStatus(
        VpnStatusIpcEntity status,
        VpnErrorTypeIpcEntity error,
        bool forceSendStatusUpdate = false)
    {
        if (_currentStatus == status && _currentError == error && !forceSendStatusUpdate)
        {
            return;
        }

        ConnectionStatus previousConnectionStatus = ConnectionStatus;
        VpnStatusIpcEntity? previousStatus = _currentStatus;
        VpnErrorTypeIpcEntity? previousError = _currentError;
        IConnectionIntent? previousBroadcastConnectionIntent = _lastBroadcastConnectionIntent;

        _currentStatus = status;
        _currentError = error;

        CurrentConnectionDetails?.UpdateStatus(status);

        ConnectionStatus = MapConnectionStatus(status, error);

        bool hasConnectionStatusChanged = forceSendStatusUpdate || previousConnectionStatus != ConnectionStatus;
        bool hasInnerStatusOrErrorChanged = forceSendStatusUpdate || previousStatus != status || previousError != error;
        bool hasConnectionIntentChanged = forceSendStatusUpdate ||
            !(CurrentConnectionIntent?.IsSameAs(previousBroadcastConnectionIntent) ?? previousBroadcastConnectionIntent is null);

        _lastBroadcastConnectionIntent = CurrentConnectionIntent;

        _eventMessageSender.Send(new ConnectionStatusChangedMessage(
            ConnectionStatus,
            hasConnectionStatusChanged,
            hasInnerStatusOrErrorChanged,
            hasConnectionIntentChanged));

        _logger.Info<ConnectTriggerLog>($"[CONNECTION_PROCESS] Status updated to {ConnectionStatus}" +
            $"{(_isGuestHoleActive ? " (Guest hole)" : string.Empty)}." +
            $"{(IsConnected ? $" Connected to server {CurrentConnectionDetails?.ServerName}" : string.Empty)}");

        _statisticalEventManager.OnVpnStateChanged(status, error, CurrentConnectionDetails);
    }

    private ConnectionStatus MapConnectionStatus(VpnStatusIpcEntity status, VpnErrorTypeIpcEntity error)
    {
        return status == VpnStatusIpcEntity.ActionRequired && error.IsTwoFactorError()
            ? ConnectionStatus.Connecting
            : _entityMapper.Map<VpnStatusIpcEntity, ConnectionStatus>(status);
    }

    public void Receive(SettingChangedMessage message)
    {
        if (message.PropertyName != nameof(ISettings.IsResumeInterruptedConnectionEnabled))
            return;

        lock (_interruptedConnectionLock)
        {
            if (!_settings.IsResumeInterruptedConnectionEnabled)
            {
                _lastInterruptedConnectionFingerprint = null;
                _interruptedConnectionStorage?.Clear();
            }
            else if (_cachedMessage is { Status: VpnStatusIpcEntity.Connected } cached && !_isGuestHoleActive &&
                !IsMaintenanceShutdownInProgress)
            {
                RememberInterruptedConnection(cached);
            }
        }
    }

    public void Receive(ConnectionDetailsIpcEntity message)
    {
        IpAddressInfo serverIpAddress = _entityMapper.Map<VpnServerAddressIpcEntity, IpAddressInfo>(message.ServerIpAddress);
        _cachedServerIpAddress = serverIpAddress;

        CurrentConnectionDetails?.UpdateServerIpAddress(serverIpAddress);

        _eventMessageSender.Send(new ConnectionDetailsChangedMessage
        {
            ClientCountryCode = message.ClientCountryIsoCode,
            ClientIpAddress = message.ClientIpAddress,
            ServerIpAddress = serverIpAddress,
        });
    }

    public void Receive(ConnectionCertificateUpdatedMessage message)
    {
        AsymmetricKeyPair? clientKeyPair = _connectionKeyManager.GetKeyPairOrNull();

        if (message.Certificate is not null && clientKeyPair is not null)
        {
            _vpnServiceCaller.UpdateLocalAgentTlsCredentialsAsync(new LocalAgentTlsCredentialsIpcEntity()
            {
                ConnectionCertificate = new ConnectionCertificateIpcEntity()
                {
                    Pem = message.Certificate.Value.Pem,
                    ExpirationDateUtc = message.Certificate.Value.ExpirationUtcDate.UtcDateTime,
                },
                ClientKeyPair = _entityMapper.Map<AsymmetricKeyPair, AsymmetricKeyPairIpcEntity>(clientKeyPair),
            }).FireAndForget();
        }
    }

    public async Task InitializeAsync(IConnectionIntent? connectionIntent)
    {
        using ConnectionOperation? operation = TryBeginConnectionOperation();
        if (operation is null)
            return;

        CurrentConnectionIntent = connectionIntent;

        if (_cachedMessage is not null)
        {
            await HandleAsync(_cachedMessage);
        }

        await _vpnServiceCaller.RequestConnectionDetailsAsync();
    }

    public void Receive(GuestHoleStatusChangedMessage message)
    {
        bool wasActive = _isGuestHoleActive;
        _isGuestHoleActive = message.IsActive;

        if (wasActive && !message.IsActive &&
            _cachedMessage is { Status: VpnStatusIpcEntity.Pinging or VpnStatusIpcEntity.Connected } cachedMessage)
        {
            HandleAsync(cachedMessage).FireAndForget();
        }
    }

    private IConnectionIntent ChangeConnectionIntent(IConnectionIntent connectionIntent, Func<IConnectionIntent, IConnectionIntent> changeIntentFunc)
    {
        IConnectionIntent newConnectionIntent = changeIntentFunc(connectionIntent);
        if (newConnectionIntent != connectionIntent)
        {
            _logger.Info<ConnectTriggerLog>($"[CONNECTION_PROCESS] The connection intent is changing from " +
                                            $"{connectionIntent} to {newConnectionIntent}.");
        }

        return newConnectionIntent;
    }
}
