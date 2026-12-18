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

using NSubstitute;
using ProtonVPN.Client.EventMessaging.Contracts;
using ProtonVPN.Client.Logic.Auth.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Enums;
using ProtonVPN.Client.Logic.Connection.Contracts.Messages;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Features;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations.Countries;
using ProtonVPN.Client.Logic.Connection.Contracts.RequestCreators;
using ProtonVPN.Client.Logic.Connection.Contracts.SerializableEntities.Intents;
using ProtonVPN.Client.Logic.Connection.GuestHole;
using ProtonVPN.Client.Logic.Connection.Statistics;
using ProtonVPN.Client.Logic.Servers.Contracts;
using ProtonVPN.Client.Logic.Servers.Contracts.Models;
using ProtonVPN.Client.Logic.Services.Contracts;
using ProtonVPN.Client.Logic.Users.Contracts.Messages;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Client.Settings.Contracts.Messages;
using ProtonVPN.Common.Legacy.Abstract;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Crypto;
using ProtonVPN.ProcessCommunication.Contracts.Entities.LocalAgent;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.StatisticalEvents.Contracts.Dimensions;
using DisconnectionIntent = ProtonVPN.Common.Core.Networking.DisconnectionIntent;
using VpnProtocol = ProtonVPN.Common.Core.Networking.VpnProtocol;

namespace ProtonVPN.Client.Logic.Connection.Tests;

[TestClass]
public class ConnectionManagerTest
{
    private const int PAID_PLAN_TIER = 2;

    private ILogger? _logger;
    private ISettings? _settings;
    private IVpnServiceCaller? _vpnServiceCaller;
    private IEventMessageSender? _eventMessageSender;
    private IEntityMapper? _entityMapper;
    private IConnectionRequestCreator? _connectionRequestCreator;
    private IReconnectionRequestCreator? _reconnectionRequestCreator;
    private IDisconnectionRequestCreator? _disconnectionRequestCreator;
    private IServersLoader? _serversLoader;
    private IFavoriteServersStorage? _favoriteServersStorage;
    private IGuestHoleServersFileStorage? _guestHoleServersFileStorage;
    private IGuestHoleConnectionRequestCreator? _guestHoleConnectionRequestCreator;
    private IGuestHoleDisconnectionRequestCreator? _guestHoleDisconnectionRequestCreator;
    private IConnectionStatisticalEventsManager? _statisticalEventManager;
    private IConnectionKeyManager? _connectionKeyManager;
    private IServersUpdater _serversUpdater = null!;
    private IMaintenanceReconnectStorage? _maintenanceReconnectStorage;
    private IInterruptedConnectionStorage _interruptedConnectionStorage = null!;

    [TestInitialize]
    public void Initialize()
    {
        _logger = Substitute.For<ILogger>();
        _settings = Substitute.For<ISettings>();
        _vpnServiceCaller = Substitute.For<IVpnServiceCaller>();
        _eventMessageSender = Substitute.For<IEventMessageSender>();
        _entityMapper = Substitute.For<IEntityMapper>();
        _connectionRequestCreator = Substitute.For<IConnectionRequestCreator>();
        _reconnectionRequestCreator = Substitute.For<IReconnectionRequestCreator>();
        _disconnectionRequestCreator = Substitute.For<IDisconnectionRequestCreator>();
        _serversLoader = Substitute.For<IServersLoader>();
        _favoriteServersStorage = Substitute.For<IFavoriteServersStorage>();
        _guestHoleServersFileStorage = Substitute.For<IGuestHoleServersFileStorage>();
        _guestHoleConnectionRequestCreator = Substitute.For<IGuestHoleConnectionRequestCreator>();
        _guestHoleDisconnectionRequestCreator = Substitute.For<IGuestHoleDisconnectionRequestCreator>();
        _statisticalEventManager = Substitute.For<IConnectionStatisticalEventsManager>();
        _connectionKeyManager = Substitute.For<IConnectionKeyManager>();
        _serversUpdater = Substitute.For<IServersUpdater>();
        _maintenanceReconnectStorage = Substitute.For<IMaintenanceReconnectStorage>();
        _interruptedConnectionStorage = Substitute.For<IInterruptedConnectionStorage>();

        _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(GetConnectionRequestIpcEntity());
        _reconnectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(GetConnectionRequestIpcEntity());
    }

    [TestCleanup]
    public virtual void Cleanup()
    {
        _logger = null;
        _settings = null;
        _vpnServiceCaller = null;
        _eventMessageSender = null;
        _entityMapper = null;
        _connectionRequestCreator = null;
        _reconnectionRequestCreator = null;
        _disconnectionRequestCreator = null;
        _serversLoader = null;
        _favoriteServersStorage = null;
        _guestHoleServersFileStorage = null;
        _guestHoleConnectionRequestCreator = null;
        _guestHoleDisconnectionRequestCreator = null;
        _statisticalEventManager = null;
        _connectionKeyManager = null;
        _serversUpdater = null!;
    }

    [TestMethod]
    public async Task ConnectAsync_UpdatesOverdueLoads_BeforeCreatingTheRequest()
    {
        // Act
        await GetConnectionManager().ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));

        // Assert
        Received.InOrder(() =>
        {
            _serversUpdater!.UpdateOverdueLoadsAsync();
            _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>());
        });
    }

    [TestMethod]
    public async Task ReconnectAsync_UpdatesOverdueLoads_BeforeCreatingTheRequest()
    {
        // Arrange
        ConnectionManager connectionManager = GetConnectionManager();
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        _serversUpdater!.ClearReceivedCalls();

        // Act
        await connectionManager.ReconnectAsync(VpnTriggerDimension.Auto);

        // Assert
        Received.InOrder(() =>
        {
            _serversUpdater!.UpdateOverdueLoadsAsync();
            _reconnectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>());
        });
    }

    [TestMethod]
    [DataRow(typeof(SecureCoreFeatureIntent))]
    [DataRow(typeof(TorFeatureIntent))]
    public async Task ConnectAsync_ShouldNot_ChangeConnectionIntentWhenPortForwardingEnabledAsync(Type featureIntentType)
    {
        // Arrange
        _settings!.IsPortForwardingEnabled.Returns(true);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));

        ConnectionManager connectionManager = GetConnectionManager();
        IFeatureIntent featureIntent = GetFeatureIntent(featureIntentType);
        IConnectionIntent connectionIntent = GetConnectionIntent(featureIntent);

        // Act
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);

        // Assert
        Assert.IsTrue(connectionManager.CurrentConnectionIntent?.IsSameAs(connectionIntent));
    }

    [TestMethod]
    [DataRow(typeof(SecureCoreFeatureIntent))]
    [DataRow(typeof(TorFeatureIntent))]
    public async Task ConnectAsync_ShouldNot_ChangeConnectionIntentWhenPortForwardingDisabledAsync(Type featureIntentType)
    {
        // Arrange
        _settings!.IsPortForwardingEnabled.Returns(false);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));

        ConnectionManager connectionManager = GetConnectionManager();
        IFeatureIntent featureIntent = GetFeatureIntent(featureIntentType);
        IConnectionIntent connectionIntent = GetConnectionIntent(featureIntent);

        // Act
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);

        // Assert
        Assert.IsTrue(connectionManager.CurrentConnectionIntent?.IsSameAs(connectionIntent));
    }

    [TestMethod]
    [DataRow(typeof(SecureCoreFeatureIntent))]
    [DataRow(typeof(TorFeatureIntent))]
    public async Task ReconnectAsync_ShouldNot_ChangeConnectionIntentWhenPortForwardingEnabledAsync(Type featureIntentType)
    {
        // Arrange
        _settings!.IsPortForwardingEnabled.Returns(true);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));

        ConnectionManager connectionManager = GetConnectionManager();
        IFeatureIntent featureIntent = GetFeatureIntent(featureIntentType);
        IConnectionIntent connectionIntent = GetConnectionIntent(featureIntent);

        // Act
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);
        await connectionManager.ReconnectAsync(VpnTriggerDimension.Auto);

        // Assert
        Assert.IsTrue(connectionManager.CurrentConnectionIntent?.IsSameAs(connectionIntent));
    }

    [TestMethod]
    public async Task HandleAsync_ShouldSendMessageWithInnerChangeButNoStatusChange_WhenInnerStatusesMapToSameConnectionStatusAsync()
    {
        // Arrange
        SetupStatusMapping();
        ConnectionManager connectionManager = GetConnectionManager();

        // Act
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting));
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Authenticating));
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.AssigningIp));

        // Assert
        _eventMessageSender!.Received(3).Send(Arg.Any<ConnectionStatusChangedMessage>());
        _eventMessageSender!.Received(2).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && !m.HasConnectionStatusChanged && m.HasInnerStatusOrErrorChanged));
    }

    [TestMethod]
    public async Task HandleAsync_ShouldSendMessageWithInnerChange_WhenErrorChangesForSameConnectionStatusAsync()
    {
        // Arrange
        SetupStatusMapping();
        ConnectionManager connectionManager = GetConnectionManager();

        // Act
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting, VpnErrorTypeIpcEntity.None));
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting, VpnErrorTypeIpcEntity.Unpaid));

        // Assert
        _eventMessageSender!.Received(1).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && !m.HasConnectionStatusChanged && m.HasInnerStatusOrErrorChanged));
    }

    [TestMethod]
    public async Task HandleAsync_ShouldSendMessageWithConnectionIntentChanged_WhenConnectingToDifferentIntentAsync()
    {
        // Arrange
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        SetupStatusMapping();
        ConnectionManager connectionManager = GetConnectionManager();
        IConnectionIntent firstIntent = GetConnectionIntent(GetFeatureIntent(typeof(TorFeatureIntent)));
        IConnectionIntent secondIntent = GetConnectionIntent(GetFeatureIntent(typeof(SecureCoreFeatureIntent)));

        // The very first status update is always force-sent (and thus reports every flag as changed),
        // so it is consumed here to observe the steady-state behavior below.
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, firstIntent);
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting));
        _eventMessageSender!.ClearReceivedCalls();

        // Act
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Authenticating));
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, secondIntent);
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting));

        // Assert
        _eventMessageSender!.Received(1).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && !m.HasConnectionIntentChanged));
        _eventMessageSender!.Received(1).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && m.HasConnectionIntentChanged));
    }

    private void SetupStatusMapping()
    {
        _entityMapper!.Map<VpnStatusIpcEntity, ConnectionStatus>(Arg.Any<VpnStatusIpcEntity>())
            .Returns(callInfo => callInfo.Arg<VpnStatusIpcEntity>() switch
            {
                VpnStatusIpcEntity.Disconnected or VpnStatusIpcEntity.Disconnecting => ConnectionStatus.Disconnected,
                VpnStatusIpcEntity.Connected => ConnectionStatus.Connected,
                _ => ConnectionStatus.Connecting
            });
    }

    private VpnStateIpcEntity GetVpnStateIpcEntity(
        VpnStatusIpcEntity status,
        VpnErrorTypeIpcEntity error = VpnErrorTypeIpcEntity.None)
    {
        return new VpnStateIpcEntity
        {
            Status = status,
            Error = error,
            EndpointIp = string.Empty,
            Label = string.Empty,
            ConnectionCertificatePem = string.Empty,
        };
    }

    [TestMethod]
    public async Task DisconnectFromGuestHoleAsync_ShouldUseGuestHoleDisconnectionRequestCreator()
    {
        DisconnectionRequestIpcEntity guestHoleRequest = new();
        _guestHoleDisconnectionRequestCreator!
            .Create(VpnError.None, DisconnectionIntent.UserRequested)
            .Returns(guestHoleRequest);

        ConnectionManager connectionManager = GetConnectionManager();

        await connectionManager.DisconnectFromGuestHoleAsync();

        _guestHoleDisconnectionRequestCreator.Received(1).Create(VpnError.None, DisconnectionIntent.UserRequested);
        _disconnectionRequestCreator!.DidNotReceive().Create(Arg.Any<VpnError>(), Arg.Any<DisconnectionIntent>());
        await _vpnServiceCaller!.Received(1).DisconnectAsync(guestHoleRequest);
        Assert.IsNull(connectionManager.CurrentConnectionIntent);
    }

    [TestMethod]
    public async Task ConnectAsync_WhenGuestHoleIsActive_ShouldDisconnectGuestHoleBeforeNormalConnection()
    {
        DisconnectionRequestIpcEntity guestHoleRequest = new();
        ConnectionRequestIpcEntity normalRequest = GetConnectionRequestIpcEntity();
        _guestHoleDisconnectionRequestCreator!
            .Create(VpnError.NoneKeepEnabledKillSwitch, DisconnectionIntent.Unexpected)
            .Returns(guestHoleRequest);
        _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(normalRequest);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));

        ConnectionManager connectionManager = GetConnectionManager();
        connectionManager.Receive(new GuestHoleStatusChangedMessage(true));

        IConnectionIntent connectionIntent = GetConnectionIntent(new SecureCoreFeatureIntent());
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);

        Received.InOrder(() =>
        {
            _vpnServiceCaller!.DisconnectAsync(guestHoleRequest);
            _vpnServiceCaller.ConnectAsync(normalRequest);
        });
        Assert.IsTrue(connectionManager.CurrentConnectionIntent?.IsSameAs(connectionIntent));
    }

    [TestMethod]
    public async Task ConnectAsync_WhenNormalConnectedStateArrivesBeforeGuestHoleInactive_ShouldRestoreConnectionDetails()
    {
        const string endpointIp = "198.51.100.10";
        const string label = "US-NY#1";

        PhysicalServer physicalServer = new()
        {
            Id = "physical-server-id",
            EntryIp = endpointIp,
            ExitIp = "203.0.113.10",
            Domain = "node.example",
            Label = label,
            Status = 1,
            X25519PublicKey = string.Empty,
            Signature = string.Empty,
        };
        Server server = new()
        {
            Id = "server-id",
            Name = "US-NY#1",
            City = "New York",
            State = "NY",
            EntryCountry = "US",
            ExitCountry = "US",
            HostCountry = "US",
            Domain = "example",
            Servers = [physicalServer],
            GatewayName = string.Empty,
            StatusReference = new StatusReference(),
            EntryLocation = new GeoLocation(),
            ExitLocation = new GeoLocation(),
        };

        DisconnectionRequestIpcEntity guestHoleRequest = new();
        _guestHoleDisconnectionRequestCreator!
            .Create(VpnError.NoneKeepEnabledKillSwitch, DisconnectionIntent.Unexpected)
            .Returns(guestHoleRequest);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        _serversLoader!.GetServers().Returns([server]);
        _entityMapper!
            .Map<VpnProtocolIpcEntity, VpnProtocol>(VpnProtocolIpcEntity.WireGuardUdp)
            .Returns(VpnProtocol.WireGuardUdp);
        _entityMapper
            .Map<VpnStatusIpcEntity, ConnectionStatus>(VpnStatusIpcEntity.Connected)
            .Returns(ConnectionStatus.Connected);

        ConnectionManager connectionManager = GetConnectionManager();
        connectionManager.Receive(new GuestHoleStatusChangedMessage(true));

        IConnectionIntent connectionIntent = GetConnectionIntent(new SecureCoreFeatureIntent());
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);

        await connectionManager.HandleAsync(new VpnStateIpcEntity
        {
            Status = VpnStatusIpcEntity.Connected,
            Error = VpnErrorTypeIpcEntity.None,
            EndpointIp = endpointIp,
            EndpointPort = 51820,
            VpnProtocol = VpnProtocolIpcEntity.WireGuardUdp,
            Label = label,
        });

        Assert.IsNull(
            connectionManager.CurrentConnectionDetails,
            "The normal Connected state should remain hidden while the Guest Hole active marker is stale.");

        connectionManager.Receive(new GuestHoleStatusChangedMessage(false));

        Assert.IsNotNull(
            connectionManager.CurrentConnectionDetails,
            "The cached normal Connected state was lost when the Guest Hole inactive event arrived after it.");
    }

    [TestMethod]
    public async Task ConnectAsync_RefreshesOverdueLoadsBeforeSelectingServer()
    {
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        TaskCompletionSource refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _serversUpdater.UpdateOverdueLoadsAsync().Returns(refresh.Task);
        ConnectionManager manager = GetConnectionManager();

        Task connect = manager.ConnectAsync(VpnTriggerDimension.Auto,
            GetConnectionIntent(new SecureCoreFeatureIntent()));
        try
        {
            Assert.IsFalse(connect.IsCompleted);
            _ = _connectionRequestCreator!.DidNotReceive().CreateAsync(Arg.Any<IConnectionIntent>());
        }
        finally
        {
            refresh.TrySetResult();
        }
        await connect.WaitAsync(TimeSpan.FromSeconds(5));
        _ = _connectionRequestCreator!.Received(1).CreateAsync(Arg.Any<IConnectionIntent>());
    }

    [TestMethod]
    public async Task DisconnectAsync_ValidationFailureAndNullReconnectIntent_UseUnexpectedIntent()
    {
        DisconnectionRequestIpcEntity unexpectedRequest = new();
        _disconnectionRequestCreator!
            .Create(Arg.Any<VpnError>(), DisconnectionIntent.Unexpected)
            .Returns(unexpectedRequest);

        // Request with zero servers triggers VpnError.NoServers validation failure
        _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(new ConnectionRequestIpcEntity
        {
            Servers = [],
            Credentials = new VpnCredentialsIpcEntity(),
        });

        ConnectionManager manager = GetConnectionManager();
        await manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));

        _disconnectionRequestCreator.Received(1).Create(VpnError.NoServers, DisconnectionIntent.Unexpected);
        await _vpnServiceCaller!.Received(1).DisconnectAsync(unexpectedRequest);

        // Reconnect with null CurrentConnectionIntent must also use Unexpected intent
        _disconnectionRequestCreator.ClearReceivedCalls();
        bool reconnecting = await manager.ReconnectAsync(VpnTriggerDimension.Auto);
        Assert.IsFalse(reconnecting);
        _disconnectionRequestCreator.Received(1).Create(VpnError.None, DisconnectionIntent.Unexpected);
    }

    [TestMethod]
    public async Task PrepareMaintenanceShutdownAsync_WhenConnected_SavesReconnectStateAndCallsService()
    {
        SetupStatusMapping();
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        _settings.IsKillSwitchEnabled.Returns(true);
        _entityMapper!.Map<IConnectionIntent, SerializableConnectionIntent>(Arg.Any<IConnectionIntent>())
            .Returns(new SerializableConnectionIntent());
        _vpnServiceCaller!.PrepareMaintenanceShutdownAsync(Arg.Any<MaintenanceShutdownRequestIpcEntity>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok(new MaintenanceShutdownResponseIpcEntity
            {
                WasConnectionActive = true,
                WasKillSwitchArmed = true,
                KillSwitchMode = ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn.KillSwitchModeIpcEntity.Soft,
                IsPersistentProtectionVerified = true,
            }));

        ConnectionManager manager = GetConnectionManager();
        await manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        await manager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connected));

        MaintenanceShutdownResponseIpcEntity? response = await manager.PrepareMaintenanceShutdownAsync("fastpatch");

        Assert.IsNotNull(response);
        Assert.IsTrue(response.IsPersistentProtectionVerified);
        Assert.IsTrue(manager.IsMaintenanceShutdownInProgress);
        _maintenanceReconnectStorage!.Received(1).Save(Arg.Is<MaintenanceReconnectState>(s => s.ConnectionIntent != null));
    }

    [TestMethod]
    public async Task PrepareMaintenanceShutdownAsync_WhenReconnectSaveFails_DoesNotDisconnectService()
    {
        SetupStatusMapping();
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        _entityMapper!.Map<IConnectionIntent, SerializableConnectionIntent>(Arg.Any<IConnectionIntent>())
            .Returns(new SerializableConnectionIntent());
        _maintenanceReconnectStorage!.When(s => s.Save(Arg.Any<MaintenanceReconnectState>()))
            .Do(_ => throw new IOException("Simulated disk failure"));

        ConnectionManager manager = GetConnectionManager();
        await manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        await manager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connected));

        Assert.IsNull(await manager.PrepareMaintenanceShutdownAsync("fastpatch"));
        Assert.IsFalse(manager.IsMaintenanceShutdownInProgress);
        await _vpnServiceCaller!.DidNotReceive().PrepareMaintenanceShutdownAsync(
            Arg.Any<MaintenanceShutdownRequestIpcEntity>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task MaintenanceShutdown_RejectsWhileConnectionRequestIsBeingBuilt()
    {
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        TaskCompletionSource<ConnectionRequestIpcEntity> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(pending.Task);
        ConnectionManager manager = GetConnectionManager();
        Task connecting = manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        try
        {
            Assert.IsFalse(connecting.IsCompleted);
            Assert.IsNull(await manager.PrepareMaintenanceShutdownAsync("fastpatch"));
            Assert.IsFalse(manager.IsMaintenanceShutdownInProgress);
            await _vpnServiceCaller!.DidNotReceive().PrepareMaintenanceShutdownAsync(
                Arg.Any<MaintenanceShutdownRequestIpcEntity>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            pending.TrySetResult(GetConnectionRequestIpcEntity());
            await connecting;
        }
    }

    [TestMethod]
    public async Task MaintenanceShutdown_BlocksOverlappingConnectionOperations_AndReopensOnFailure()
    {
        TaskCompletionSource<Result<MaintenanceShutdownResponseIpcEntity>> pending =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        _vpnServiceCaller!.PrepareMaintenanceShutdownAsync(Arg.Any<MaintenanceShutdownRequestIpcEntity>(), Arg.Any<CancellationToken>())
            .Returns(pending.Task);
        ConnectionManager manager = GetConnectionManager();
        Task<MaintenanceShutdownResponseIpcEntity?> maintenance = manager.PrepareMaintenanceShutdownAsync("fastpatch");
        try
        {
            Assert.IsTrue(manager.IsMaintenanceShutdownInProgress);
            Assert.IsFalse(manager.IsConnectAllowed);
            _maintenanceReconnectStorage!.ClearReceivedCalls();
            await manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
            await manager.DisconnectAsync(VpnTriggerDimension.Auto, DisconnectionIntent.UserRequested);
            Assert.IsFalse(await manager.ReconnectAsync(VpnTriggerDimension.Auto));
            Assert.IsNull(await manager.PrepareMaintenanceShutdownAsync("duplicate"));
            _maintenanceReconnectStorage!.DidNotReceive().Clear();
            await _vpnServiceCaller.DidNotReceive().ConnectAsync(Arg.Any<ConnectionRequestIpcEntity>());
            await _vpnServiceCaller.DidNotReceive().DisconnectAsync(Arg.Any<DisconnectionRequestIpcEntity>());
            await _vpnServiceCaller.Received(1).PrepareMaintenanceShutdownAsync(
                Arg.Any<MaintenanceShutdownRequestIpcEntity>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            pending.TrySetResult(Result.Fail<MaintenanceShutdownResponseIpcEntity>("fixture failure"));
            await maintenance;
        }

        Assert.IsFalse(manager.IsMaintenanceShutdownInProgress);
        await manager.DisconnectAsync(VpnTriggerDimension.Auto, DisconnectionIntent.UserRequested);
        await _vpnServiceCaller.Received(1).DisconnectAsync(Arg.Any<DisconnectionRequestIpcEntity>());
    }

    [TestMethod]
    public async Task InterruptedConnection_ConfirmedConnectionSurvivesUnexpectedDisconnect_ButNotUserDisconnect()
    {
        SetupStatusMapping();
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        _settings.UserId.Returns("user-alpha");
        _settings.IsResumeInterruptedConnectionEnabled.Returns(false);
        ConnectionRequestIpcEntity request = GetConnectionRequestIpcEntity();
        request.RetryId = Guid.NewGuid();
        request.Servers = [new VpnServerIpcEntity { Ip = "198.51.100.10", Label = "1" }];
        _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(request);
        _entityMapper!.Map<IConnectionIntent, SerializableConnectionIntent>(Arg.Any<IConnectionIntent>())
            .Returns(call => new SerializableConnectionIntent
            {
                Feature = new SerializableFeatureIntent { TypeName = call.Arg<IConnectionIntent>().Feature?.GetType().Name },
            });
        _entityMapper.Map<VpnProtocolIpcEntity, VpnProtocol>(VpnProtocolIpcEntity.WireGuardUdp).Returns(VpnProtocol.WireGuardUdp);
        _serversLoader!.GetServers().Returns([new Server
        {
            Id = "server-id",
            Name = "US-NY#1",
            City = "New York",
            State = "NY",
            EntryCountry = "US",
            ExitCountry = "US",
            HostCountry = "US",
            Domain = "example",
            GatewayName = string.Empty,
            StatusReference = new StatusReference(),
            EntryLocation = new GeoLocation(),
            ExitLocation = new GeoLocation(),
            Servers = [new PhysicalServer
            {
                Id = "physical-server-id",
                EntryIp = "198.51.100.10",
                ExitIp = "203.0.113.10",
                Domain = "node.example",
                Label = "1",
                Status = 1,
                X25519PublicKey = string.Empty,
                Signature = string.Empty,
            }],
        }]);
        ConnectionManager manager = GetConnectionManager();
        await manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        _interruptedConnectionStorage.DidNotReceive().Save(Arg.Any<MaintenanceReconnectState>());
        VpnStateIpcEntity connected = new()
        {
            Status = VpnStatusIpcEntity.Connected,
            Error = VpnErrorTypeIpcEntity.None,
            EndpointIp = "198.51.100.10",
            ConnectionRequestId = request.RetryId,
            EndpointPort = 51820,
            VpnProtocol = VpnProtocolIpcEntity.WireGuardUdp,
            Label = "1",
        };
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.DidNotReceive().Save(Arg.Any<MaintenanceReconnectState>());
        _settings.IsResumeInterruptedConnectionEnabled.Returns(true);
        manager.Receive(new SettingChangedMessage(nameof(ISettings.IsResumeInterruptedConnectionEnabled), typeof(bool), false, true));
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.Received(1).Save(Arg.Is<MaintenanceReconnectState>(s =>
            s.Preference != null && s.Preference.PreferredServerId == "server-id" &&
            s.Preference.PreferredProtocol == VpnProtocol.WireGuardUdp));
        // A switch may spend time refreshing loads and building its request. Periodic
        // Connected reports for the old tunnel must not publish the pending intent.
        TaskCompletionSource refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _serversUpdater.UpdateOverdueLoadsAsync().Returns(refresh.Task);
        ConnectionRequestIpcEntity nextRequest = GetConnectionRequestIpcEntity();
        nextRequest.RetryId = Guid.NewGuid();
        nextRequest.Servers = request.Servers;
        _connectionRequestCreator.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(nextRequest);
        Task switching = manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new SecureCoreFeatureIntent()));
        try
        {
            await manager.HandleAsync(connected);
            _interruptedConnectionStorage.Received(1).Save(Arg.Any<MaintenanceReconnectState>());
        }
        finally
        {
            refresh.TrySetResult();
            await switching;
        }
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.Received(1).Save(Arg.Any<MaintenanceReconnectState>());
        await manager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting));
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.Received(1).Save(Arg.Any<MaintenanceReconnectState>());
        connected.ConnectionRequestId = nextRequest.RetryId;
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.Received(2).Save(Arg.Any<MaintenanceReconnectState>());
        _interruptedConnectionStorage.Received(1).Save(Arg.Is<MaintenanceReconnectState>(s =>
            s.ConnectionIntent!.Feature!.TypeName == nameof(SecureCoreFeatureIntent)));
        // A delayed Connected status from the superseded request cannot overwrite B,
        // even though both attempts used exactly the same endpoint.
        connected.ConnectionRequestId = request.RetryId;
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.Received(2).Save(Arg.Any<MaintenanceReconnectState>());
        connected.ConnectionRequestId = nextRequest.RetryId;
        await manager.HandleAsync(connected);

        // Disabling capture clears the record and subsequent status polling does not recreate it.
        _settings.IsResumeInterruptedConnectionEnabled.Returns(false);
        manager.Receive(new SettingChangedMessage(nameof(ISettings.IsResumeInterruptedConnectionEnabled), typeof(bool), true, false));
        _interruptedConnectionStorage.Received(1).Clear();
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.Received(2).Save(Arg.Any<MaintenanceReconnectState>());
        _settings.IsResumeInterruptedConnectionEnabled.Returns(true);
        manager.Receive(new SettingChangedMessage(nameof(ISettings.IsResumeInterruptedConnectionEnabled), typeof(bool), false, true));
        _interruptedConnectionStorage.Received(3).Save(Arg.Any<MaintenanceReconnectState>());
        _interruptedConnectionStorage.ClearReceivedCalls();

        await manager.DisconnectAsync(VpnTriggerDimension.Auto, DisconnectionIntent.Unexpected);
        _interruptedConnectionStorage.DidNotReceive().Clear();
        await manager.DisconnectAsync(VpnTriggerDimension.Auto, DisconnectionIntent.UserRequested);
        _interruptedConnectionStorage.Received(1).Clear();
        await manager.HandleAsync(connected);
        _interruptedConnectionStorage.DidNotReceive().Save(Arg.Any<MaintenanceReconnectState>());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SupersededConnectionPreparation_DoesNotDispatch(bool reconnect)
    {
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        ConnectionManager manager = GetConnectionManager();
        await manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        _vpnServiceCaller!.ClearReceivedCalls();

        TaskCompletionSource<ConnectionRequestIpcEntity> delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConnectionRequestIpcEntity newer = GetConnectionRequestIpcEntity();
        newer.RetryId = Guid.NewGuid();
        if (reconnect)
            _reconnectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(delayed.Task);
        else
            _connectionRequestCreator!.CreateAsync(Arg.Is<IConnectionIntent>(i => i.Feature is TorFeatureIntent)).Returns(delayed.Task);
        _connectionRequestCreator!.CreateAsync(Arg.Is<IConnectionIntent>(i => i.Feature is SecureCoreFeatureIntent)).Returns(newer);

        Task older = reconnect ? manager.ReconnectAsync(VpnTriggerDimension.Auto) :
            manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        try
        {
            Assert.IsFalse(older.IsCompleted);
            await manager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new SecureCoreFeatureIntent()));
        }
        finally
        {
            delayed.TrySetResult(GetConnectionRequestIpcEntity());
            await older;
        }
        await _vpnServiceCaller!.Received(1).ConnectAsync(Arg.Any<ConnectionRequestIpcEntity>());
        await _vpnServiceCaller!.Received(1).ConnectAsync(newer);
    }

    private ConnectionRequestIpcEntity GetConnectionRequestIpcEntity()
    {
        return new ConnectionRequestIpcEntity()
        {
            Servers = [new VpnServerIpcEntity()],
            Credentials = new VpnCredentialsIpcEntity
            {
                Certificate = new ConnectionCertificateIpcEntity()
                {
                    Pem = "pem",
                    ExpirationDateUtc = DateTime.Now.AddDays(1)
                },
                ClientKeyPair = new AsymmetricKeyPairIpcEntity
                {
                    PublicKey = new PublicKeyIpcEntity(),
                    SecretKey = new SecretKeyIpcEntity(),
                }
            }
        };
    }

    private ConnectionManager GetConnectionManager()
    {
        return new(
            _logger!,
            _settings!,
            _vpnServiceCaller!,
            _eventMessageSender!,
            _entityMapper!,
            _connectionRequestCreator!,
            _reconnectionRequestCreator!,
            _disconnectionRequestCreator!,
            _serversLoader!,
            _favoriteServersStorage!,
            _guestHoleServersFileStorage!,
            _guestHoleConnectionRequestCreator!,
            _guestHoleDisconnectionRequestCreator!,
            _statisticalEventManager!,
            _connectionKeyManager!,
            _serversUpdater,
            _maintenanceReconnectStorage,
            _interruptedConnectionStorage);
    }

    private IConnectionIntent GetConnectionIntent(IFeatureIntent featureIntent)
    {
        return new ConnectionIntent(SingleCountryLocationIntent.From("US"), featureIntent);
    }

    private IFeatureIntent GetFeatureIntent(Type type)
    {
        return (Activator.CreateInstance(type) as IFeatureIntent)!;
    }
}
