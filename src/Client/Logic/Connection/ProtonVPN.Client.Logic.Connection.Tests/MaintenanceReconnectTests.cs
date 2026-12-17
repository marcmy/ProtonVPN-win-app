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
using ProtonVPN.Client.Logic.Auth.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Enums;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations.Countries;
using ProtonVPN.Client.Logic.Connection.Contracts.RequestCreators;
using ProtonVPN.Client.Logic.Connection.Contracts.SerializableEntities.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.ServerListGenerators;
using ProtonVPN.Client.Logic.Connection.Contracts.Validators;
using ProtonVPN.Client.Logic.Connection.RequestCreators;
using ProtonVPN.Client.Logic.Servers.Contracts;
using ProtonVPN.Client.Logic.Servers.Contracts.Models;
using ProtonVPN.Client.Logic.Users.Contracts;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Client.Settings.Contracts.Observers;
using ProtonVPN.Common.Legacy.Vpn;
using ProtonVPN.Configurations.Contracts;
using ProtonVPN.Crypto.Contracts;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Crypto;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Settings;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.StatisticalEvents.Contracts.Dimensions;
using VpnProtocol = ProtonVPN.Common.Core.Networking.VpnProtocol;

namespace ProtonVPN.Client.Logic.Connection.Tests;

[TestClass]
public class MaintenanceReconnectTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Directory.CreateTempSubdirectory("proton-maint-reconnect-").FullName;
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [TestMethod]
    public void MaintenanceReconnectStorage_RoundTripsUserScopedState_AndDiscardsExpiredOrCorrupt()
    {
        DateTime now = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        IStaticConfiguration config = Substitute.For<IStaticConfiguration>();
        config.StorageFolder.Returns(_tempDir);
        ISettings settings = Substitute.For<ISettings>();
        settings.UserId.Returns("user-alpha");

        MaintenanceReconnectStorage storage = new(
            Substitute.For<ILogger>(),
            config,
            settings,
            () => now,
            TimeSpan.FromMinutes(30));

        storage.Save(new MaintenanceReconnectState
        {
            ConnectionIntent = new SerializableConnectionIntent(),
            Preference = new ConnectionReconnectPreference
            {
                PreferredServerId = "srv-1",
                PreferredPhysicalServerId = "phys-1",
                PreferredEntryIp = "198.51.100.42",
                PreferredLabel = "1",
                PreferredProtocol = VpnProtocol.WireGuardTcp,
            },
            WasKillSwitchArmed = true,
        });

        MaintenanceReconnectState? loaded = storage.Load();
        Assert.IsNotNull(loaded);
        Assert.AreEqual("srv-1", loaded.Preference?.PreferredServerId);
        Assert.AreEqual(VpnProtocol.WireGuardTcp, loaded.Preference?.PreferredProtocol);

        // Different user does not see user-alpha's state
        settings.UserId.Returns("user-beta");
        Assert.IsNull(storage.Load());

        // Expired state is discarded
        settings.UserId.Returns("user-alpha");
        now = now.AddMinutes(31);
        Assert.IsNull(storage.Load());
    }

    [TestMethod]
    public void InterruptedConnectionStorage_IsDurableUserScopedAndIndependentOfMaintenance()
    {
        IStaticConfiguration config = Substitute.For<IStaticConfiguration>();
        config.StorageFolder.Returns(_tempDir);
        ISettings settings = Substitute.For<ISettings>();
        settings.UserId.Returns("user-alpha");
        ILogger logger = Substitute.For<ILogger>();
        InterruptedConnectionStorage storage = new(logger, config, settings);
        storage.Save(new MaintenanceReconnectState
        {
            CreatedAtUtc = DateTime.UtcNow.AddDays(-30),
            ConnectionIntent = new SerializableConnectionIntent(),
            Preference = new ConnectionReconnectPreference { PreferredServerId = "srv-1" },
        });
        MaintenanceReconnectStorage maintenance = new(logger, config, settings);
        Assert.IsNull(maintenance.Load());
        maintenance.Clear();
        InterruptedConnectionStorage restarted = new(logger, config, settings);
        Assert.AreEqual("srv-1", restarted.Load()?.Preference?.PreferredServerId);
        settings.UserId.Returns("user-beta");
        Assert.IsNull(restarted.Load());
        settings.UserId.Returns("user-alpha");
        restarted.Clear();
        Assert.IsNull(new InterruptedConnectionStorage(logger, config, settings).Load());
    }

    [TestMethod]
    public void InterruptedConnectionStorage_LockedRecordIsDurablyCancelled_AndNewConnectionReplacesIt()
    {
        IStaticConfiguration config = Substitute.For<IStaticConfiguration>();
        config.StorageFolder.Returns(_tempDir);
        ISettings settings = Substitute.For<ISettings>();
        settings.UserId.Returns("user-alpha");
        ILogger logger = Substitute.For<ILogger>();
        InterruptedConnectionStorage storage = new(logger, config, settings);
        MaintenanceReconnectState state = new()
        {
            ConnectionIntent = new SerializableConnectionIntent(),
            Preference = new ConnectionReconnectPreference { PreferredServerId = "srv-1" },
        };
        storage.Save(state);
        string file = Directory.GetFiles(_tempDir, "InterruptedConnection.*.json").Single();
        using (FileStream locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            storage.Clear();
            Assert.IsTrue(File.Exists(file), "The fixture must deny deletion.");
            Assert.IsNull(new InterruptedConnectionStorage(logger, config, settings).Load());
        }

        storage.Save(state);
        Assert.AreEqual("srv-1", new InterruptedConnectionStorage(logger, config, settings).Load()?.Preference?.PreferredServerId);
        storage.Clear();
        Assert.IsNull(new InterruptedConnectionStorage(logger, config, settings).Load());
    }

    [TestMethod]
    public void MaintenanceReconnectStorage_UnavailableStorageFailsExplicitly()
    {
        IStaticConfiguration config = Substitute.For<IStaticConfiguration>();
        ISettings settings = Substitute.For<ISettings>();
        config.StorageFolder.Returns(_tempDir);
        MaintenanceReconnectStorage storage = new(Substitute.For<ILogger>(), config, settings);
        Assert.ThrowsExactly<InvalidOperationException>(() => storage.Save(new MaintenanceReconnectState()));

        settings.UserId.Returns("user-alpha");
        string blockingFile = Path.Combine(_tempDir, "not-a-directory");
        File.WriteAllText(blockingFile, "fixture");
        config.StorageFolder.Returns(blockingFile);
        Assert.Throws<IOException>(() => storage.Save(new MaintenanceReconnectState()));
    }

    [TestMethod]
    public async Task ConnectionRequestCreator_WithReconnectPreference_PrioritizesSameServerAndProtocolWithFallback()
    {
        ISettings settings = Substitute.For<ISettings>();
        settings.ConnectionCertificate.Returns(new ConnectionCertificate
        {
            Pem = "cert-pem",
            RequestUtcDate = DateTimeOffset.UtcNow.AddMinutes(-5),
            RefreshUtcDate = DateTimeOffset.UtcNow.AddHours(1),
            ExpirationUtcDate = DateTimeOffset.UtcNow.AddHours(2),
        });
        settings.WireGuardUdpPorts.Returns([51820]);
        settings.WireGuardTcpPorts.Returns([443]);
        settings.WireGuardTlsPorts.Returns([443]);
        settings.OpenVpnUdpPorts.Returns([1194]);
        settings.OpenVpnTcpPorts.Returns([443]);

        IEntityMapper mapper = Substitute.For<IEntityMapper>();
        mapper.Map<VpnProtocol, VpnProtocolIpcEntity>(Arg.Any<VpnProtocol>())
            .Returns(ci => (VpnProtocolIpcEntity)ci.Arg<VpnProtocol>());
        mapper.Map<VpnProtocol, VpnProtocolIpcEntity>(Arg.Any<IEnumerable<VpnProtocol>>())
            .Returns(ci => ci.Arg<IEnumerable<VpnProtocol>>().Select(p => (VpnProtocolIpcEntity)p).ToList());
        mapper.Map<VpnProtocolIpcEntity, VpnProtocol>(Arg.Any<IEnumerable<VpnProtocolIpcEntity>>())
            .Returns(ci => ci.Arg<IEnumerable<VpnProtocolIpcEntity>>().Select(p => (VpnProtocol)p).ToList());
        mapper.Map<VpnHost, VpnServerIpcEntity>(Arg.Any<IEnumerable<VpnHost>>())
            .Returns(ci => ci.Arg<IEnumerable<VpnHost>>().Select(h => new VpnServerIpcEntity
            {
                Name = h.Name,
                Ip = h.Ip,
                Label = h.Label,
            }).ToList());
        mapper.Map<PublicKey, PublicKeyIpcEntity>(Arg.Any<PublicKey>()).Returns(new PublicKeyIpcEntity());
        mapper.Map<SecretKey, SecretKeyIpcEntity>(Arg.Any<SecretKey>()).Returns(new SecretKeyIpcEntity());

        string validBase64Key = Convert.ToBase64String(new byte[32]);
        IConnectionKeyManager keyManager = Substitute.For<IConnectionKeyManager>();
        keyManager.GetKeyPairOrNull().Returns(new AsymmetricKeyPair(
            new SecretKey(validBase64Key, KeyAlgorithm.Ed25519),
            new PublicKey(validBase64Key, KeyAlgorithm.Ed25519)));

        IMainSettingsRequestCreator mainSettingsCreator = Substitute.For<IMainSettingsRequestCreator>();
        mainSettingsCreator.Create(Arg.Any<IConnectionIntent?>()).Returns(new MainSettingsIpcEntity
        {
            VpnProtocol = VpnProtocolIpcEntity.Smart,
            SplitTunnel = new SplitTunnelSettingsIpcEntity { Ips = [], AppPaths = [] },
        });

        PhysicalServer fallbackServer = new()
        {
            Id = "phys-fallback",
            EntryIp = "198.51.100.1",
            ExitIp = "203.0.113.1",
            Domain = "fallback.example",
            Label = "0",
            Status = 1,
            X25519PublicKey = string.Empty,
            Signature = string.Empty,
        };
        PhysicalServer preferredServer = new()
        {
            Id = "phys-preferred",
            EntryIp = "198.51.100.2",
            ExitIp = "203.0.113.2",
            Domain = "preferred.example",
            Label = "1",
            Status = 1,
            X25519PublicKey = string.Empty,
            Signature = string.Empty,
        };

        ServerListResult listResult = new([fallbackServer, preferredServer], new ServerListDiagnostic(false));
        IServerListGenerator serverListGenerator = Substitute.For<IServerListGenerator>();
        serverListGenerator.Generate(Arg.Any<IConnectionIntent>(), Arg.Any<IList<VpnProtocol>>())
            .Returns(listResult);
        ISmartServerListGenerator smartGenerator = Substitute.For<ISmartServerListGenerator>();
        smartGenerator.Generate(Arg.Any<IConnectionIntent>(), Arg.Any<IList<VpnProtocol>>())
            .Returns(listResult);

        ConnectionRequestCreator creator = new(
            Substitute.For<ILogger>(),
            settings,
            mapper,
            keyManager,
            Substitute.For<IConnectionCertificateManager>(),
            serverListGenerator,
            smartGenerator,
            Substitute.For<IFeatureFlagsObserver>(),
            mainSettingsCreator);

        ConnectionRequestIpcEntity request = await creator.CreateAsync(
            new ConnectionIntent(SingleCountryLocationIntent.From("CH")),
            new ConnectionReconnectPreference
            {
                PreferredPhysicalServerId = "phys-preferred",
                PreferredEntryIp = "198.51.100.2",
                PreferredLabel = "1",
                PreferredProtocol = VpnProtocol.WireGuardTcp,
            });

        Assert.AreEqual(VpnProtocolIpcEntity.WireGuardTcp, request.Config.PreferredProtocols[0]);
        Assert.IsTrue(request.Config.PreferredProtocols.Count > 1, "Fallback protocols must be preserved.");
        Assert.AreEqual(2, request.Servers.Length);
        Assert.AreEqual("198.51.100.2", request.Servers[0].Ip, "Preferred server must be placed at index 0.");
        Assert.AreEqual("198.51.100.1", request.Servers[1].Ip, "Fallback server must remain available.");
    }

    [TestMethod]
    public async Task ConnectionErrorHandler_SuppressesAutoReconnectDuringMaintenanceShutdown()
    {
        IConnectionManager connectionManager = Substitute.For<IConnectionManager>();
        connectionManager.IsDisconnected.Returns(false);
        connectionManager.CurrentConnectionIntent.Returns(ConnectionIntent.Default);
        connectionManager.IsMaintenanceShutdownInProgress.Returns(false);

        IEntityMapper mapper = Substitute.For<IEntityMapper>();
        mapper.Map<VpnErrorTypeIpcEntity, VpnError>(VpnErrorTypeIpcEntity.None).Returns(VpnError.None);

        ConnectionErrorHandler handler = new(
            Substitute.For<ILogger>(),
            mapper,
            Substitute.For<IEventMessageSender>(),
            Substitute.For<IConnectionCertificateManager>(),
            Substitute.For<INetworkAdapterValidator>(),
            connectionManager,
            Substitute.For<IVpnPlanUpdater>());

        ConnectionErrorHandlerResult result = await handler.HandleAsync(new VpnStateIpcEntity
        {
            Status = VpnStatusIpcEntity.Disconnected,
            Error = VpnErrorTypeIpcEntity.None,
            DisconnectionIntent = DisconnectionIntentIpcEntity.Maintenance,
            ConnectionCertificatePem = string.Empty,
        });

        Assert.AreEqual(ConnectionErrorHandlerResult.NoAction, result);
        await connectionManager.DidNotReceive().ReconnectAsync(Arg.Any<VpnTriggerDimension>());
    }
}
