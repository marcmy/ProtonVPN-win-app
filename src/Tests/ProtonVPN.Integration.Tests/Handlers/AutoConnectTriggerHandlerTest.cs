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

using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using ProtonVPN.Client.Common.Messages;
using ProtonVPN.Client.Handlers;
using ProtonVPN.Client.Logic.Auth.Contracts;
using ProtonVPN.Client.Logic.Auth.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Enums;
using ProtonVPN.Client.Logic.Connection.Contracts.GuestHole;
using ProtonVPN.Client.Logic.Connection.Contracts.Messages;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations.Countries;
using ProtonVPN.Client.Logic.Profiles.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.SerializableEntities.Intents;
using ProtonVPN.Client.Logic.Profiles.Contracts;
using ProtonVPN.Client.Logic.Recents.Contracts;
using ProtonVPN.Client.Logic.Recents.Contracts.Messages;
using ProtonVPN.Client.Logic.Servers.Cache;
using ProtonVPN.Client.Logic.Servers.Contracts.Messages;
using ProtonVPN.Client.Logic.Services.Contracts;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.ProcessCommunication.Client;
using ProtonVPN.StatisticalEvents.Contracts.Dimensions;

namespace ProtonVPN.Integration.Tests.Handlers;

[TestClass]
public class AutoConnectTriggerHandlerTest
{
    [TestMethod]
    public async Task Receive_WhenGuestHoleIsActive_ShouldNotAutoConnectAsync()
    {
        // Arrange
        bool isGuestHoleActive = true;
        IConnectionManager connectionManager = Substitute.For<IConnectionManager>();
        IRecentConnectionsManager recentConnectionsManager = Substitute.For<IRecentConnectionsManager>();
        ISettings settings = Substitute.For<ISettings>();
        IServersCache serversCache = Substitute.For<IServersCache>();
        IGuestHoleManager guestHoleManager = Substitute.For<IGuestHoleManager>();
        IUserAuthenticator userAuthenticator = Substitute.For<IUserAuthenticator>();

        ConfigureAutoConnectPrerequisites(
            connectionManager,
            settings,
            serversCache,
            guestHoleManager,
            userAuthenticator,
            () => isGuestHoleActive);

        AutoConnectTriggerHandler handler = new(
            connectionManager,
            recentConnectionsManager,
            settings,
            serversCache,
            guestHoleManager,
            userAuthenticator);

        // Act
        SetHandlerReady(handler);

        // Assert
        await connectionManager.DidNotReceive().ConnectAsync(
            Arg.Any<VpnTriggerDimension>(),
            Arg.Any<IConnectionIntent>());
    }

    [TestMethod]
    public async Task Receive_WhenGuestHoleBecomesInactive_ShouldReconsiderAutoConnectAsync()
    {
        // Arrange
        bool isGuestHoleActive = true;
        IConnectionIntent expectedConnectionIntent = ConnectionIntent.Default;
        IConnectionManager connectionManager = Substitute.For<IConnectionManager>();
        IRecentConnectionsManager recentConnectionsManager = Substitute.For<IRecentConnectionsManager>();
        ISettings settings = Substitute.For<ISettings>();
        IServersCache serversCache = Substitute.For<IServersCache>();
        IGuestHoleManager guestHoleManager = Substitute.For<IGuestHoleManager>();
        IUserAuthenticator userAuthenticator = Substitute.For<IUserAuthenticator>();

        ConfigureAutoConnectPrerequisites(
            connectionManager,
            settings,
            serversCache,
            guestHoleManager,
            userAuthenticator,
            () => isGuestHoleActive);
        recentConnectionsManager.GetDefaultConnection().Returns(expectedConnectionIntent);
        connectionManager.ConnectAsync(VpnTriggerDimension.Auto, expectedConnectionIntent).Returns(Task.CompletedTask);

        AutoConnectTriggerHandler handler = new(
            connectionManager,
            recentConnectionsManager,
            settings,
            serversCache,
            guestHoleManager,
            userAuthenticator);
        SetHandlerReady(handler);
        await connectionManager.DidNotReceive().ConnectAsync(
            Arg.Any<VpnTriggerDimension>(),
            Arg.Any<IConnectionIntent>());

        // Act
        isGuestHoleActive = false;
        handler.Receive(new GuestHoleStatusChangedMessage(false));

        // Assert
        recentConnectionsManager.Received(1).GetDefaultConnection();
        await connectionManager.Received(1).ConnectAsync(
            VpnTriggerDimension.Auto,
            expectedConnectionIntent);
    }

    [TestMethod]
    public async Task Receive_WhenMaintenanceReconnectStateExists_ReconnectsWithPreferenceEvenWhenAutoConnectDisabled()
    {
        // Arrange
        bool isGuestHoleActive = false;
        IConnectionIntent restoredIntent = ConnectionIntent.Default;
        ConnectionReconnectPreference preference = new()
        {
            PreferredServerId = "srv-ch-1",
            PreferredPhysicalServerId = "phys-ch-1",
            PreferredEntryIp = "198.51.100.77",
            PreferredProtocol = VpnProtocol.WireGuardUdp,
        };
        MaintenanceReconnectState storedState = new()
        {
            ConnectionIntent = new SerializableConnectionIntent(),
            Preference = preference,
            CreatedAtUtc = DateTime.UtcNow,
            WasKillSwitchArmed = true,
        };

        IConnectionManager connectionManager = Substitute.For<IConnectionManager>();
        IRecentConnectionsManager recentConnectionsManager = Substitute.For<IRecentConnectionsManager>();
        ISettings settings = Substitute.For<ISettings>();
        IServersCache serversCache = Substitute.For<IServersCache>();
        IGuestHoleManager guestHoleManager = Substitute.For<IGuestHoleManager>();
        IUserAuthenticator userAuthenticator = Substitute.For<IUserAuthenticator>();
        IMaintenanceReconnectStorage storage = Substitute.For<IMaintenanceReconnectStorage>();
        IProfilesManager profilesManager = Substitute.For<IProfilesManager>();
        IEntityMapper entityMapper = Substitute.For<IEntityMapper>();

        ConfigureAutoConnectPrerequisites(
            connectionManager,
            settings,
            serversCache,
            guestHoleManager,
            userAuthenticator,
            () => isGuestHoleActive);
        settings.IsAutoConnectEnabled.Returns(false); // Auto-connect OFF, maintenance reconnect MUST STILL run!
        storage.Load().Returns(storedState);
        entityMapper.Map<SerializableConnectionIntent, IConnectionIntent>(storedState.ConnectionIntent).Returns(restoredIntent);

        AutoConnectTriggerHandler handler = new(
            connectionManager,
            recentConnectionsManager,
            settings,
            serversCache,
            guestHoleManager,
            userAuthenticator,
            storage,
            profilesManager,
            entityMapper);

        // Act
        SetHandlerReady(handler);

        // Assert
        storage.Received(1).Clear();
        await connectionManager.Received(1).ConnectAsync(VpnTriggerDimension.Auto, restoredIntent, preference);
    }

    [TestMethod]
    [DataRow(false, false, false, false, false)]
    [DataRow(false, true, false, false, false)]
    [DataRow(false, true, true, true, false)]
    [DataRow(true, false, true, false, true)]
    [DataRow(true, true, false, false, true)]
    [DataRow(true, true, true, true, false)]
    public async Task StartupReconnect_UsesIndependentTogglesAndPrioritizesInterruptedConnection(
        bool autoConnect, bool resume, bool hasState, bool expectResume, bool expectDefault)
    {
        IConnectionManager connectionManager = Substitute.For<IConnectionManager>();
        IRecentConnectionsManager recents = Substitute.For<IRecentConnectionsManager>();
        ISettings settings = Substitute.For<ISettings>();
        IServersCache serversCache = Substitute.For<IServersCache>();
        IGuestHoleManager guestHoleManager = Substitute.For<IGuestHoleManager>();
        IUserAuthenticator authenticator = Substitute.For<IUserAuthenticator>();
        IInterruptedConnectionStorage storage = Substitute.For<IInterruptedConnectionStorage>();
        IEntityMapper mapper = Substitute.For<IEntityMapper>();
        ConfigureAutoConnectPrerequisites(connectionManager, settings, serversCache, guestHoleManager, authenticator, () => false);
        settings.IsAutoConnectEnabled.Returns(autoConnect);
        settings.IsResumeInterruptedConnectionEnabled.Returns(resume);
        IConnectionIntent defaultIntent = ConnectionIntent.Default;
        IConnectionIntent restoredIntent = new ConnectionIntent(SingleCountryLocationIntent.From("CH"));
        recents.GetDefaultConnection().Returns(defaultIntent);
        ConnectionReconnectPreference preference = new() { PreferredServerId = "previous-server" };
        MaintenanceReconnectState state = new() { ConnectionIntent = new SerializableConnectionIntent(), Preference = preference };
        storage.Load().Returns(hasState ? state : null);
        mapper.Map<SerializableConnectionIntent, IConnectionIntent>(state.ConnectionIntent).Returns(restoredIntent);
        AutoConnectTriggerHandler handler = new(connectionManager, recents, settings, serversCache, guestHoleManager, authenticator,
            entityMapper: mapper, interruptedConnectionStorage: storage);

        SetHandlerReady(handler);
        handler.Receive(new RecentConnectionsChangedMessage()); // No duplicate connection attempt.

        await connectionManager.Received(expectResume ? 1 : 0).ConnectAsync(VpnTriggerDimension.Auto, restoredIntent, preference);
        await connectionManager.Received(expectDefault ? 1 : 0).ConnectAsync(VpnTriggerDimension.Auto, defaultIntent);
        await connectionManager.DidNotReceive().ConnectAsync(VpnTriggerDimension.Auto, defaultIntent, Arg.Any<ConnectionReconnectPreference?>());
        storage.Received(expectResume ? 0 : 1).Clear();
    }

    [TestMethod]
    [DataRow("US", true)]
    [DataRow("CH", false)]
    public async Task StartupReconnect_ProfileChangesInvalidateOldEndpoint(string currentCountry, bool keepPreference)
    {
        IConnectionManager manager = Substitute.For<IConnectionManager>();
        IRecentConnectionsManager recents = Substitute.For<IRecentConnectionsManager>();
        ISettings settings = Substitute.For<ISettings>();
        IServersCache servers = Substitute.For<IServersCache>();
        IGuestHoleManager guestHole = Substitute.For<IGuestHoleManager>();
        IUserAuthenticator auth = Substitute.For<IUserAuthenticator>();
        IInterruptedConnectionStorage storage = Substitute.For<IInterruptedConnectionStorage>();
        IProfilesManager profiles = Substitute.For<IProfilesManager>();
        IEntityMapper mapper = Substitute.For<IEntityMapper>();
        ConfigureAutoConnectPrerequisites(manager, settings, servers, guestHole, auth, () => false);
        settings.IsAutoConnectEnabled.Returns(false);
        settings.IsResumeInterruptedConnectionEnabled.Returns(true);
        IConnectionProfile profile = new ConnectionProfile(SingleCountryLocationIntent.From(currentCountry));
        IConnectionIntent saved = new ConnectionIntent(SingleCountryLocationIntent.From("US"));
        ConnectionReconnectPreference preference = new() { PreferredServerId = "old-US-server" };
        MaintenanceReconnectState state = new()
        {
            ProfileId = profile.Id,
            ConnectionIntent = new SerializableConnectionIntent(),
            Preference = preference,
        };
        storage.Load().Returns(state);
        profiles.GetById(profile.Id).Returns(profile);
        mapper.Map<SerializableConnectionIntent, IConnectionIntent>(state.ConnectionIntent).Returns(saved);
        AutoConnectTriggerHandler handler = new(manager, recents, settings, servers, guestHole, auth,
            profilesManager: profiles, entityMapper: mapper, interruptedConnectionStorage: storage);

        SetHandlerReady(handler);

        await manager.Received(1).ConnectAsync(VpnTriggerDimension.Auto, profile, keepPreference ? preference : null);
    }

    [TestMethod]
    public void ApplicationStoppedMessageHandler_MaintenanceExit_DoesNotStopVpnService()
    {
        IServiceManager serviceManager = Substitute.For<IServiceManager>();
        IClientControllerListener listener = Substitute.For<IClientControllerListener>();
        INamedPipesConnectionFactory pipeFactory = Substitute.For<INamedPipesConnectionFactory>();
        ApplicationStoppedMessageHandler handler = new(serviceManager, [], listener, pipeFactory);

        handler.Receive(new ApplicationStoppedMessage { IsMaintenanceExit = true });
        serviceManager.DidNotReceive().Stop();

        handler.Receive(new ApplicationStoppedMessage { IsMaintenanceExit = false });
        serviceManager.Received(1).Stop();
    }

    private static void ConfigureAutoConnectPrerequisites(
        IConnectionManager connectionManager,
        ISettings settings,
        IServersCache serversCache,
        IGuestHoleManager guestHoleManager,
        IUserAuthenticator userAuthenticator,
        Func<bool> isGuestHoleActive)
    {
        connectionManager.IsDisconnected.Returns(true);
        settings.IsAutoConnectEnabled.Returns(true);
        settings.ConnectionCertificate.Returns(new ConnectionCertificate
        {
            Pem = "certificate",
            RequestUtcDate = DateTimeOffset.UtcNow.AddMinutes(-1),
            RefreshUtcDate = DateTimeOffset.UtcNow.AddMinutes(30),
            ExpirationUtcDate = DateTimeOffset.UtcNow.AddHours(1),
        });
        serversCache.IsEmpty().Returns(false);
        guestHoleManager.IsActive.Returns(_ => isGuestHoleActive());
        userAuthenticator.IsLoggedIn.Returns(true);
        userAuthenticator.IsAutoLogin.Returns(true);
    }

    private static void SetHandlerReady(AutoConnectTriggerHandler handler)
    {
        handler.Receive(new ServerListChangedMessage());
        handler.Receive(new RecentConnectionsChangedMessage());
        handler.Receive(new ConnectionStatusChangedMessage(ConnectionStatus.Disconnected));
    }
}
