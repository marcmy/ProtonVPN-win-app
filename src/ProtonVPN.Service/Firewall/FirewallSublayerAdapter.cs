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
using ProtonVPN.NetworkFilter;
using Action = ProtonVPN.NetworkFilter.Action;

namespace ProtonVPN.Service.Firewall;

internal sealed class FirewallSublayerAdapter : IFirewallSublayer
{
    private readonly Func<Sublayer> _sublayerAccessor;

    public FirewallSublayerAdapter(Func<Sublayer> sublayerAccessor)
    {
        _sublayerAccessor = sublayerAccessor;
    }

    private Sublayer Sublayer => _sublayerAccessor();

    public void DestroyAllFilters() => Sublayer.DestroyAllFilters();
    public void DestroyFiltersByName(string name) => Sublayer.DestroyFiltersByName(name);
    public List<Guid> GetFilters() => Sublayer.GetFilters();
    public uint GetFilterCount() => Sublayer.GetFilterCount();
    public void DestroyFilter(Guid filterId) => Sublayer.DestroyFilter(filterId);

    public Guid CreateLayerFilter(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.CreateLayerFilter(displayData, action, layer, weight, persistent, id);

    public Guid CreateRemoteIPv4Filter(DisplayData displayData, Action action, Layer layer, uint weight, string address, bool persistent = false, Guid id = new()) =>
        Sublayer.CreateRemoteIPv4Filter(displayData, action, layer, weight, address, persistent, id);

    public Guid CreateAppFilter(DisplayData displayData, Action action, Layer layer, uint weight, string appIdentifier, bool isDnsPortExcluded, bool persistent = false, Guid id = new()) =>
        Sublayer.CreateAppFilter(displayData, action, layer, weight, appIdentifier, isDnsPortExcluded, persistent, id);

    public Guid CreateRemoteNetworkIPFilter(DisplayData displayData, Action action, Layer layer, uint weight, NetworkAddress addr, bool persistent = false, Guid id = new()) =>
        Sublayer.CreateRemoteNetworkIPFilter(displayData, action, layer, weight, addr, persistent, id);

    public Guid CreateRemoteUdpPortFilter(DisplayData displayData, Action action, Layer layer, uint weight, uint port, bool persistent = false, Guid id = new()) =>
        Sublayer.CreateRemoteUdpPortFilter(displayData, action, layer, weight, port, persistent, id);

    public Guid CreateRemoteTcpPortFilter(DisplayData displayData, Action action, Layer layer, uint weight, uint port, bool persistent = false, Guid id = new()) =>
        Sublayer.CreateRemoteTcpPortFilter(displayData, action, layer, weight, port, persistent, id);

    public Guid CreateNetInterfaceFilter(DisplayData displayData, Action action, Layer layer, uint index, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.CreateNetInterfaceFilter(displayData, action, layer, index, weight, persistent, id);

    public Guid CreateLoopbackFilter(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false) =>
        Sublayer.CreateLoopbackFilter(displayData, action, layer, weight, persistent);

    public Guid BlockOutsideDns(DisplayData displayData, Layer layer, uint weight, Guid calloutGuid, uint index, bool persistent = false) =>
        Sublayer.BlockOutsideDns(displayData, layer, weight, calloutGuid, index, persistent);

    public Guid BlockOutsideOpenVpn(DisplayData displayData, Layer layer, uint weight, string openVpnPath, string serverIpAddress, bool persistent = false, Guid id = new()) =>
        Sublayer.BlockOutsideOpenVpn(displayData, layer, weight, openVpnPath, serverIpAddress, persistent, id);

    public Guid PermitRouterSolicitationMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.PermitRouterSolicitationMessage(displayData, action, layer, weight, persistent, id);

    public Guid PermitRouterAdvertisementMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.PermitRouterAdvertisementMessage(displayData, action, layer, weight, persistent, id);

    public Guid PermitNeighborSolicitationMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.PermitNeighborSolicitationMessage(displayData, action, layer, weight, persistent, id);

    public Guid PermitNeighborAdvertisementMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.PermitNeighborAdvertisementMessage(displayData, action, layer, weight, persistent, id);

    public Guid PermitIcmpRedirectMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.PermitIcmpRedirectMessage(displayData, action, layer, weight, persistent, id);

    public Guid PermitOutboundIpv6Dhcp(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.PermitOutboundIpv6Dhcp(displayData, action, layer, weight, persistent, id);

    public Guid PermitInboundIpv6Dhcp(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
        Sublayer.PermitInboundIpv6Dhcp(displayData, action, layer, weight, persistent, id);
}
