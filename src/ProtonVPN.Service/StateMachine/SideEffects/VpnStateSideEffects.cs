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

using System.Threading.Tasks;
using ProtonVPN.Common.Core.Extensions;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.Common.Legacy.KillSwitch;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.ConnectLogs;
using ProtonVPN.Service.KillSwitch;
using ProtonVPN.Service.PortMapping;
using ProtonVPN.Service.Settings;
using ProtonVPN.Service.SplitTunneling;
using ProtonVPN.Service.Vpn;
using ProtonVPN.Vpn.PortMapping;

namespace ProtonVPN.Service.StateMachine.SideEffects;

internal sealed class VpnStateSideEffects : IVpnStateSideEffects
{
    private readonly ILogger _logger;
    private readonly IKillSwitch _killSwitch;
    private readonly ISplitTunnel _splitTunnel;
    private readonly IIPv6Manager _ipv6Manager;
    private readonly IPortMappingProtocolClient _portMappingProtocolClient;
    private readonly PortForwardingForAppsRouteShim _portForwardingForAppsRouteShim;
    private readonly IServiceSettings _serviceSettings;

    private VpnStatus? _vpnStatus;
    private State? _state;
    private VpnError? _vpnError;
    private DisconnectionIntent? _disconnectionIntent;

    public VpnStateSideEffects(
        ILogger logger,
        IKillSwitch killSwitch,
        ISplitTunnel splitTunnel,
        IIPv6Manager ipv6Manager,
        IPortMappingProtocolClient portMappingProtocolClient,
        PortForwardingForAppsRouteShim portForwardingForAppsRouteShim,
        IServiceSettings serviceSettings)
    {
        _logger = logger;
        _killSwitch = killSwitch;
        _splitTunnel = splitTunnel;
        _ipv6Manager = ipv6Manager;
        _portMappingProtocolClient = portMappingProtocolClient;
        _portForwardingForAppsRouteShim = portForwardingForAppsRouteShim;
        _serviceSettings = serviceSettings;
    }

    public bool IsKillSwitchArmed =>
        _killSwitch.IsStandardKillSwitchArmed ||
        (_serviceSettings.KillSwitchMode == KillSwitchMode.Hard && _killSwitch.VerifyPersistentProtectionActive());

    public KillSwitchMode KillSwitchMode => _serviceSettings.KillSwitchMode;

    public bool PrepareForShutdown(VpnState currentState, DisconnectionIntent intent)
    {
        return _killSwitch.EnsurePersistentProtectionForShutdown(currentState, intent);
    }

    public bool VerifyPersistentProtectionActive()
    {
        return _killSwitch.VerifyPersistentProtectionActive();
    }

    public async Task ApplyAsync(VpnState state, State stateMachineState)
    {
        _portForwardingForAppsRouteShim.SetVpnState(state);
        HandlePortForwarding(state);

        bool isRepeatedState = _vpnStatus == state.Status &&
            _state == stateMachineState &&
            _vpnError == state.Error &&
            _disconnectionIntent == state.DisconnectionIntent;

        // Never suppress an explicit UserRequested disconnect in Disconnected state,
        // because an armed Standard Kill Switch must be released when the user clicks Disconnect or Exit.
        if (isRepeatedState && state.DisconnectionIntent != DisconnectionIntent.UserRequested)
        {
            return;
        }

        _vpnStatus = state.Status;
        _state = stateMachineState;
        _vpnError = state.Error;
        _disconnectionIntent = state.DisconnectionIntent;

        switch (state.Status)
        {
            case VpnStatus.Connecting:
                _killSwitch.OnVpnConnecting(state);
                _splitTunnel.OnVpnConnecting(state);
                break;
            case VpnStatus.AssigningIp:
                _killSwitch.AssigningIp(state);
                break;
            case VpnStatus.Connected:
                _killSwitch.OnVpnConnected(state);
                _splitTunnel.OnVpnConnected(state);
                break;
            case VpnStatus.Disconnected:
                if (stateMachineState == State.Disconnected)
                {
                    _killSwitch.OnVpnDisconnected(state);
                }

                _splitTunnel.OnVpnDisconnected(state, stateMachineState != State.Disconnected);
                break;
        }

        await _ipv6Manager.OnVpnStatusChangedAsync(state.Status);
    }

    public void UpdateSplitTunnelContext(SplitTunnelContext context)
    {
        _splitTunnel.UpdateContext(context);
    }

    private void HandlePortForwarding(VpnState state)
    {
        _portMappingProtocolClient.SetVpnState(state);

        if (IsToStartPortMappingProtocolClient(state))
        {
            _logger.Debug<ConnectLog>("Requesting NAT-PMP client to start.");
            _portMappingProtocolClient.StartAsync().FireAndForget();
        }
        else if (IsToStopPortMappingProtocolClient(state))
        {
            _logger.Debug<ConnectLog>("Requesting NAT-PMP client to stop.");
            _portMappingProtocolClient.StopAsync().FireAndForget();
        }
    }

    private static bool IsToStartPortMappingProtocolClient(VpnState state)
    {
        return state.Status == VpnStatus.Connected && state.PortForwarding;
    }

    private static bool IsToStopPortMappingProtocolClient(VpnState state)
    {
        return state.Status != VpnStatus.Connected || !state.PortForwarding;
    }
}
