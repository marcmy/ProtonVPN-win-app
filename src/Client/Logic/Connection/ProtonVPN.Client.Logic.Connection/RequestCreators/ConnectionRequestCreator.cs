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

using ProtonVPN.Client.Logic.Auth.Contracts;
using ProtonVPN.Client.Logic.Auth.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.RequestCreators;
using ProtonVPN.Client.Logic.Connection.Contracts.ServerListGenerators;
using ProtonVPN.Client.Logic.Servers.Contracts;
using ProtonVPN.Client.Logic.Servers.Contracts.Models;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Client.Settings.Contracts.Observers;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.Common.Legacy.Vpn;
using ProtonVPN.Crypto.Contracts;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.UserCertificateLogs;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Crypto;
using ProtonVPN.ProcessCommunication.Contracts.Entities.LocalAgent;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Settings;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;

namespace ProtonVPN.Client.Logic.Connection.RequestCreators;

public class ConnectionRequestCreator : ConnectionRequestCreatorBase, IConnectionRequestCreator
{
    protected readonly IServerListGenerator ServerListGenerator;
    protected readonly ISmartServerListGenerator SmartServerListGenerator;

    private readonly IConnectionKeyManager _connectionKeyManager;
    private readonly IConnectionCertificateManager _connectionCertificateManager;
    private readonly IServersLoader? _serversLoader;

    public ConnectionRequestCreator(
        ILogger logger,
        ISettings settings,
        IEntityMapper entityMapper,
        IConnectionKeyManager connectionKeyManager,
        IConnectionCertificateManager connectionCertificateManager,
        IServerListGenerator serverListGenerator,
        ISmartServerListGenerator smartServerListGenerator,
        IFeatureFlagsObserver featureFlagsObserver,
        IMainSettingsRequestCreator mainSettingsRequestCreator,
        IServersLoader? serversLoader = null)
        : base(logger, settings, entityMapper, featureFlagsObserver, mainSettingsRequestCreator)
    {
        ServerListGenerator = serverListGenerator;
        SmartServerListGenerator = smartServerListGenerator;

        _connectionKeyManager = connectionKeyManager;
        _connectionCertificateManager = connectionCertificateManager;
        _serversLoader = serversLoader;
    }

    public virtual Task<ConnectionRequestIpcEntity> CreateAsync(IConnectionIntent connectionIntent)
    {
        return CreateAsync(connectionIntent, reconnectPreference: null);
    }

    public virtual async Task<ConnectionRequestIpcEntity> CreateAsync(
        IConnectionIntent connectionIntent,
        ConnectionReconnectPreference? reconnectPreference)
    {
        MainSettingsIpcEntity settings = GetSettings(connectionIntent);
        VpnConfigIpcEntity config = GetVpnConfig(settings, connectionIntent);
        ApplyPreferredProtocol(config, reconnectPreference);

        List<VpnProtocol> preferredProtocols = EntityMapper.Map<VpnProtocolIpcEntity, VpnProtocol>(config.PreferredProtocols);
        ServerListResult serverListResult = GetServerListResult(connectionIntent, preferredProtocols);
        IList<PhysicalServer> orderedServers = ApplyPreferredServer(serverListResult.PhysicalServers, reconnectPreference);
        VpnServerIpcEntity[] servers = PhysicalServersToVpnServerIpcEntities(orderedServers);
        bool areAllServersExcluded = servers.Length == 0 && serverListResult.Diagnostic.AreAllCandidatesExcluded;

        ConnectionRequestIpcEntity request = new()
        {
            RetryId = Guid.NewGuid(),
            Config = config,
            Credentials = await GetVpnCredentialsAsync(),
            Protocol = settings.VpnProtocol,
            Servers = servers,
            Settings = settings,
            AreAllServersExcludedByUserPreference = areAllServersExcluded,
        };

        return request;
    }

    private void ApplyPreferredProtocol(VpnConfigIpcEntity config, ConnectionReconnectPreference? reconnectPreference)
    {
        if (reconnectPreference?.PreferredProtocol is not { } preferredProtocol ||
            preferredProtocol == VpnProtocol.Smart)
        {
            return;
        }

        VpnProtocolIpcEntity preferredProtocolIpc = EntityMapper.Map<VpnProtocol, VpnProtocolIpcEntity>(preferredProtocol);
        List<VpnProtocolIpcEntity> updatedProtocols = (config.PreferredProtocols ?? []).ToList();
        if (updatedProtocols.Remove(preferredProtocolIpc) || config.VpnProtocol == VpnProtocolIpcEntity.Smart)
        {
            updatedProtocols.Insert(0, preferredProtocolIpc);
            config.PreferredProtocols = updatedProtocols;
        }
    }

    private IList<PhysicalServer> ApplyPreferredServer(
        IEnumerable<PhysicalServer> generatedServers,
        ConnectionReconnectPreference? reconnectPreference)
    {
        List<PhysicalServer> ordered = (generatedServers ?? []).ToList();
        if (reconnectPreference is null)
        {
            return ordered;
        }

        int existingIndex = ordered.FindIndex(server => MatchesPreference(server, reconnectPreference));
        if (existingIndex > 0)
        {
            PhysicalServer preferred = ordered[existingIndex];
            ordered.RemoveAt(existingIndex);
            ordered.Insert(0, preferred);
            return ordered;
        }

        if (existingIndex == 0)
        {
            return ordered;
        }

        PhysicalServer? loadedPreferred = TryFindPreferredPhysicalServer(reconnectPreference);
        if (loadedPreferred is not null)
        {
            ordered.Insert(0, loadedPreferred);
        }

        return ordered;
    }

    private PhysicalServer? TryFindPreferredPhysicalServer(ConnectionReconnectPreference preference)
    {
        if (_serversLoader is null || string.IsNullOrWhiteSpace(preference.PreferredServerId))
        {
            return null;
        }

        Server? server = _serversLoader.GetById(preference.PreferredServerId);
        if (server is null || server.IsUnderMaintenance())
        {
            return null;
        }

        return server.Servers.FirstOrDefault(ps => !ps.IsUnderMaintenance() && MatchesPreference(ps, preference));
    }

    private static bool MatchesPreference(PhysicalServer physicalServer, ConnectionReconnectPreference preference)
    {
        if (!string.IsNullOrWhiteSpace(preference.PreferredPhysicalServerId) &&
            string.Equals(physicalServer.Id, preference.PreferredPhysicalServerId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(preference.PreferredEntryIp) &&
            string.Equals(physicalServer.EntryIp, preference.PreferredEntryIp, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(preference.PreferredLabel) ||
                string.Equals(physicalServer.Label, preference.PreferredLabel, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    protected ServerListResult GetServerListResult(IConnectionIntent connectionIntent, IList<VpnProtocol> preferredProtocols)
    {
        return IsToBypassSmartServerListGenerator(connectionIntent)
            ? ServerListGenerator.Generate(connectionIntent, preferredProtocols)
            : SmartServerListGenerator.Generate(connectionIntent, preferredProtocols);
    }

    protected override async Task<VpnCredentialsIpcEntity> GetVpnCredentialsAsync()
    {
        await RequestCertificateIfNecessaryAsync();

        ConnectionCertificate? connectionCertificate = Settings.ConnectionCertificate;
        AsymmetricKeyPair? keyPair = _connectionKeyManager.GetKeyPairOrNull();

        return new VpnCredentialsIpcEntity
        {
            Certificate = connectionCertificate.HasValue ? CreateCertificate(connectionCertificate.Value) : null,
            ClientKeyPair = keyPair is null ? null : new AsymmetricKeyPairIpcEntity
            {
                PublicKey = EntityMapper.Map<PublicKey, PublicKeyIpcEntity>(keyPair.PublicKey),
                SecretKey = EntityMapper.Map<SecretKey, SecretKeyIpcEntity>(keyPair.SecretKey)
            }
        };
    }

    private async Task RequestCertificateIfNecessaryAsync()
    {
        if (_connectionKeyManager.GetKeyPairOrNull() is null)
        {
            Logger.Info<UserCertificateLog>("Connection keys are missing, forcing new keys and certificate.");
            await _connectionCertificateManager.ForceRequestNewKeyPairAndCertificateAsync();
        }
        else
        {
            ConnectionCertificate? connectionCertificate = Settings.ConnectionCertificate;

            if (connectionCertificate is null)
            {
                Logger.Info<UserCertificateLog>("Connection certificate is missing, requesting a new certificate.");
                await _connectionCertificateManager.RequestNewCertificateAsync();
            }
            else if (connectionCertificate.Value.ExpirationUtcDate <= DateTimeOffset.UtcNow)
            {
                Logger.Info<UserCertificateLog>("Connection certificate is expired, requesting a new certificate.");
                await _connectionCertificateManager.RequestNewCertificateAsync();
            }
        }
    }

    private ConnectionCertificateIpcEntity CreateCertificate(ConnectionCertificate connectionCertificate)
    {
        return new()
        {
            Pem = connectionCertificate.Pem,
            ExpirationDateUtc = connectionCertificate.ExpirationUtcDate.UtcDateTime,
        };
    }

    protected VpnServerIpcEntity[] PhysicalServersToVpnServerIpcEntities(IEnumerable<PhysicalServer> physicalServers)
    {
        IEnumerable<VpnHost> hosts = physicalServers
            .Select(s => new VpnHost(s.Domain, s.EntryIp, s.Label, GetServerPublicKey(s), s.Signature, s.IsIpv6Supported, s.RelayIpByProtocol));
        return EntityMapper.Map<VpnHost, VpnServerIpcEntity>(hosts).ToArray();
    }

    protected PublicKey? GetServerPublicKey(PhysicalServer server)
    {
        return string.IsNullOrEmpty(server.X25519PublicKey)
            ? null
            : new PublicKey(server.X25519PublicKey, KeyAlgorithm.X25519);
    }
}