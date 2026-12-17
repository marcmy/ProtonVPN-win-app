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

using Autofac;
using ProtonVPN.Common.Core.Extensions;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.Common.Legacy.KillSwitch;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.FirewallLogs;
using ProtonVPN.OperatingSystems.Network.Contracts;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Settings;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.Service.Firewall;
using ProtonVPN.Service.Settings;

namespace ProtonVPN.Service.KillSwitch;

public class KillSwitch : IKillSwitch, IServiceSettingsAware, IStartable
{
    private readonly IFirewall _firewall;
    private readonly IServiceSettings _serviceSettings;
    private readonly INetworkInterfaceProvider _networkInterfaceProvider;
    private readonly IKillSwitchStateStorage? _stateStorage;
    private readonly ILogger? _logger;
    private readonly object _stateLock = new();

    private VpnState _lastVpnState = new(VpnStatus.Disconnected, default);
    private KillSwitchMode _killSwitchMode;
    private StandardKillSwitchState _standardState = StandardKillSwitchState.Disarmed;
    private VpnProtocol _lastConnectedProtocol;

    public KillSwitch(
        IFirewall firewall,
        IServiceSettings serviceSettings,
        INetworkInterfaceProvider networkInterfaceProvider,
        IKillSwitchStateStorage? stateStorage = null,
        ILogger? logger = null)
    {
        _firewall = firewall;
        _serviceSettings = serviceSettings;
        _networkInterfaceProvider = networkInterfaceProvider;
        _stateStorage = stateStorage;
        _logger = logger;
    }

    public bool IsStandardKillSwitchArmed
    {
        get
        {
            lock (_stateLock)
            {
                return _standardState == StandardKillSwitchState.Armed;
            }
        }
    }

    public void Start()
    {
        KillSwitchMode mode = _serviceSettings.KillSwitchMode;
        StandardKillSwitchState persisted = _stateStorage?.Load() ?? StandardKillSwitchState.Disarmed;
        uint permanentFilterCount = _firewall.GetPermanentFilterCount();

        lock (_stateLock)
        {
            _killSwitchMode = mode;
        }

        switch (mode)
        {
            case KillSwitchMode.Soft:
                ReconcileStandardKillSwitchOnStart(persisted, permanentFilterCount);
                break;
            case KillSwitchMode.Hard:
                lock (_stateLock)
                {
                    _standardState = StandardKillSwitchState.Disarmed;
                }

                if (persisted != StandardKillSwitchState.Disarmed)
                {
                    PersistStandardState(StandardKillSwitchState.Disarmed);
                }

                // Advanced mode is always armed, including startup after WFP filters were lost.
                EnableLeakProtection(CreateDisconnectedState(), forceFullBlock: true);

                break;
            case KillSwitchMode.Off:
                if (persisted == StandardKillSwitchState.Disarming)
                {
                    DisarmAndDisableLeakProtection();
                }
                else
                {
                    lock (_stateLock)
                    {
                        _standardState = StandardKillSwitchState.Disarmed;
                    }
                }

                break;
        }
    }

    public void OnVpnConnecting(VpnState state)
    {
        lock (_stateLock)
        {
            _lastVpnState = state;
        }

        UpdateLeakProtectionStatus(state);
    }

    public void OnVpnConnected(VpnState state)
    {
        bool hasVpnProtocolChanged;
        lock (_stateLock)
        {
            _lastVpnState = state;
            hasVpnProtocolChanged = state.VpnProtocol != _lastConnectedProtocol;
            _lastConnectedProtocol = state.VpnProtocol;
        }

        UpdateLeakProtectionStatus(state, hasVpnProtocolChanged);
    }

    public void OnVpnDisconnected(VpnState state)
    {
        lock (_stateLock)
        {
            _lastVpnState = state;
        }

        UpdateLeakProtectionStatus(state);
    }

    public bool GetExpectedLeakProtectionStatus(VpnState state)
    {
        return UpdatedLeakProtectionStatus(state) ?? _firewall.LeakProtectionEnabled;
    }

    public bool IsLeakProtectionActive(VpnState state)
    {
        if (!_firewall.LeakProtectionEnabled)
        {
            return false;
        }

        if (state.Status == VpnStatus.Disconnected &&
            _serviceSettings.KillSwitchMode is KillSwitchMode.Soft or KillSwitchMode.Hard)
        {
            return _firewall.VerifyPersistentLeakProtectionActive();
        }

        return _firewall.LeakProtectionEnabled;
    }

    public bool VerifyPersistentProtectionActive()
    {
        return _firewall.VerifyPersistentLeakProtectionActive();
    }

    public bool EnsurePersistentProtectionForShutdown(VpnState state, DisconnectionIntent intent)
    {
        if (intent == DisconnectionIntent.UserRequested && _serviceSettings.KillSwitchMode != KillSwitchMode.Hard)
        {
            return false;
        }

        KillSwitchMode mode = _serviceSettings.KillSwitchMode;
        bool shouldProtect = mode == KillSwitchMode.Hard ||
            (mode == KillSwitchMode.Soft && (IsActiveConnectionStatus(state.Status) || IsStandardKillSwitchArmed || _firewall.LeakProtectionEnabled));

        if (!shouldProtect)
        {
            return false;
        }

        EnableLeakProtection(CreateDisconnectedState(intent), forceFullBlock: true);
        return _firewall.VerifyPersistentLeakProtectionActive();
    }

    public void AssigningIp(VpnState state)
    {
        lock (_stateLock)
        {
            _lastVpnState = state;
        }

        // AssigningIp VPN status for WireGuard is fired when WireGuard finishes its startup "Startup complete"
        // Only then the interface is up and we can get its index to permit it on the firewall.
        if (state.VpnProtocol.IsProTunOrWireGuard())
        {
            EnableLeakProtection(state);
        }
    }

    private void ReconcileStandardKillSwitchOnStart(StandardKillSwitchState persisted, uint permanentFilterCount)
    {
        switch (persisted)
        {
            case StandardKillSwitchState.Disarming:
                _logger?.Info<FirewallLog>("Detected interrupted Standard Kill Switch disarm on startup; completing disarm.");
                lock (_stateLock)
                {
                    _standardState = StandardKillSwitchState.Disarming;
                }

                DisarmAndDisableLeakProtection();
                break;

            case StandardKillSwitchState.Armed:
                _logger?.Info<FirewallLog>(
                    $"Reconciling armed Standard Kill Switch on startup (existing permanent filters: {permanentFilterCount}).");
                lock (_stateLock)
                {
                    _standardState = StandardKillSwitchState.Armed;
                }

                EnableLeakProtection(CreateDisconnectedState(), forceFullBlock: true);
                break;

            case StandardKillSwitchState.Disarmed when permanentFilterCount > 0:
                _logger?.Warn<FirewallLog>(
                    $"Detected {permanentFilterCount} persistent filters with Disarmed Standard Kill Switch state. Failing closed to Armed.");
                lock (_stateLock)
                {
                    _standardState = StandardKillSwitchState.Armed;
                }

                PersistStandardState(StandardKillSwitchState.Armed);
                EnableLeakProtection(CreateDisconnectedState(), forceFullBlock: true);
                break;

            default:
                lock (_stateLock)
                {
                    _standardState = StandardKillSwitchState.Disarmed;
                }

                break;
        }
    }

    private void UpdateLeakProtectionStatus(VpnState state, bool hasVpnProtocolChanged = false)
    {
        switch (UpdatedLeakProtectionStatus(state))
        {
            case true:
                EnableLeakProtection(state, hasVpnProtocolChanged);
                break;
            case false:
                DisarmAndDisableLeakProtection();
                break;
        }
    }

    public void OnServiceSettingsChanged(MainSettingsIpcEntity settings)
    {
        VpnState lastVpnState;
        KillSwitchMode previousKillSwitchMode;
        lock (_stateLock)
        {
            lastVpnState = _lastVpnState;
            previousKillSwitchMode = _killSwitchMode;
        }

        KillSwitchMode killSwitchMode = (KillSwitchMode)settings.KillSwitchMode;
        if (previousKillSwitchMode != killSwitchMode)
        {
            HandleKillSwitchModeChange(previousKillSwitchMode, killSwitchMode, lastVpnState);
        }
        else if (killSwitchMode == KillSwitchMode.Hard && !_firewall.LeakProtectionEnabled)
        {
            EnableLeakProtection(lastVpnState);
        }

        lock (_stateLock)
        {
            _killSwitchMode = killSwitchMode;
        }

        if (_firewall.IsLocalAreaNetworkAccessEnabled.HasValue &&
            settings.IsLocalAreaNetworkAccessEnabled != _firewall.IsLocalAreaNetworkAccessEnabled &&
            lastVpnState.Status == VpnStatus.Connected)
        {
            EnableLeakProtection(lastVpnState);
        }
    }

    // Uses the VPN state snapshot taken under _stateLock, so every case below sees the same state even if
    // the VPN state changes concurrently.
    private void HandleKillSwitchModeChange(KillSwitchMode previousMode, KillSwitchMode newMode, VpnState lastVpnState)
    {
        bool isActiveConnection = IsActiveConnectionStatus(lastVpnState.Status);

        switch (newMode)
        {
            case KillSwitchMode.Off when !isActiveConnection:
                DisarmAndDisableLeakProtection();
                break;

            case KillSwitchMode.Off when isActiveConnection:
                // Downgrade cleanly from persistent to dynamic leak protection while keeping tunnel protected.
                EnableLeakProtection(lastVpnState);
                if (_firewall.GetPermanentFilterCount() == 0)
                {
                    lock (_stateLock)
                    {
                        _standardState = StandardKillSwitchState.Disarmed;
                    }

                    PersistStandardState(StandardKillSwitchState.Disarmed);
                }

                break;

            case KillSwitchMode.Hard:
                lock (_stateLock)
                {
                    _standardState = StandardKillSwitchState.Disarmed;
                }

                PersistStandardState(StandardKillSwitchState.Disarmed);
                EnableLeakProtection(lastVpnState);
                break;

            case KillSwitchMode.Soft when isActiveConnection:
                EnableLeakProtection(lastVpnState);
                break;

            case KillSwitchMode.Soft:
                if (previousMode == KillSwitchMode.Hard && lastVpnState.Error != VpnError.NoneKeepEnabledKillSwitch)
                {
                    DisarmAndDisableLeakProtection();
                }

                break;
        }
    }

    private void DisarmAndDisableLeakProtection()
    {
        bool wasNotDisarmed;
        lock (_stateLock)
        {
            wasNotDisarmed = _standardState != StandardKillSwitchState.Disarmed;
            if (wasNotDisarmed)
            {
                _standardState = StandardKillSwitchState.Disarming;
            }
        }

        if (wasNotDisarmed)
        {
            PersistStandardState(StandardKillSwitchState.Disarming);
        }

        _firewall.DisableLeakProtection();

        if (_firewall.GetPermanentFilterCount() == 0 && !_firewall.LeakProtectionEnabled)
        {
            lock (_stateLock)
            {
                _standardState = StandardKillSwitchState.Disarmed;
            }

            if (wasNotDisarmed)
            {
                PersistStandardState(StandardKillSwitchState.Disarmed);
            }
        }
        else
        {
            _logger?.Error<FirewallLog>("Failed to verify complete removal of persistent kill switch filters during disarm.");
        }
    }

    private void EnableLeakProtection(VpnState state, bool hasVpnProtocolChanged = false, bool forceFullBlock = false)
    {
        bool isDisconnected = state.Status == VpnStatus.Disconnected;
        bool dnsLeakOnly = !forceFullBlock &&
            !isDisconnected &&
            _serviceSettings.SplitTunnelSettings.Mode == SplitTunnelModeIpcEntity.Permit &&
            state.Status == VpnStatus.Connected;
        bool persistent = _serviceSettings.KillSwitchMode is KillSwitchMode.Soft or KillSwitchMode.Hard;

        uint interfaceIndex = 0;
        if (!isDisconnected)
        {
            INetworkInterface networkInterface = _networkInterfaceProvider.GetByVpnProtocol(state.VpnProtocol, state.OpenVpnAdapter);
            interfaceIndex = networkInterface?.Index ?? 0;
        }

        FirewallParams firewallParams = new()
        {
            ServerIp = isDisconnected ? string.Empty : state.RemoteIp ?? string.Empty,
            DnsLeakOnly = dnsLeakOnly,
            InterfaceIndex = interfaceIndex,
            AddInterfaceFilters = !isDisconnected && interfaceIndex > 0,
            Persistent = persistent,
            IsLocalAreaNetworkAccessEnabled = _serviceSettings.IsLocalAreaNetworkAccessEnabled,
            DnsBlockMode = _serviceSettings.DnsBlockMode,
            ForceRecreateDnsBlock = hasVpnProtocolChanged,
        };

        // Persist the intent before attempting WFP installation. A failed or interrupted
        // installation must not erase the obligation to restore protection on startup.
        if (_serviceSettings.KillSwitchMode == KillSwitchMode.Soft && persistent)
        {
            bool shouldPersist;
            lock (_stateLock)
            {
                shouldPersist = _standardState != StandardKillSwitchState.Armed;
                _standardState = StandardKillSwitchState.Armed;
            }

            if (shouldPersist)
            {
                PersistStandardState(StandardKillSwitchState.Armed);
            }
        }

        _firewall.EnableLeakProtection(firewallParams);
    }

    private bool? UpdatedLeakProtectionStatus(VpnState state)
    {
        switch (state.Status)
        {
            case VpnStatus.Pinging:
            case VpnStatus.Connecting:
            case VpnStatus.Reconnecting:
            case VpnStatus.Connected:
                return true;

            case VpnStatus.Disconnecting:
            case VpnStatus.Disconnected:
                if (state.Error == VpnError.PlanNeedsToBeUpgraded)
                {
                    // Since PlanNeedsToBeUpgraded is received only when connected, we don't want to
                    // disable firewall while reconnecting, so keep the current firewall state.
                    return null;
                }

                if (_serviceSettings.KillSwitchMode == KillSwitchMode.Hard)
                {
                    return true;
                }

                if (_serviceSettings.KillSwitchMode == KillSwitchMode.Off)
                {
                    return false;
                }

                // Standard (Soft) Kill Switch is persistent and intent-aware.
                if (state.DisconnectionIntent == DisconnectionIntent.UserRequested &&
                    state.Error != VpnError.NoneKeepEnabledKillSwitch)
                {
                    return false;
                }

                return IsStandardKillSwitchArmed || _firewall.LeakProtectionEnabled;
        }

        return null;
    }

    private void PersistStandardState(StandardKillSwitchState state)
    {
        try
        {
            _stateStorage?.Save(state);
        }
        catch (System.Exception ex)
        {
            _logger?.Error<FirewallLog>($"Failed to persist Standard Kill Switch state '{state}'.", ex);
        }
    }

    private static bool IsActiveConnectionStatus(VpnStatus status)
    {
        return status is VpnStatus.Pinging
            or VpnStatus.Connecting
            or VpnStatus.AssigningIp
            or VpnStatus.Reconnecting
            or VpnStatus.Connected;
    }

    private static VpnState CreateDisconnectedState(DisconnectionIntent intent = DisconnectionIntent.Unexpected)
    {
        return new VpnState(VpnStatus.Disconnected, VpnError.None, VpnProtocol.Smart, intent);
    }
}
