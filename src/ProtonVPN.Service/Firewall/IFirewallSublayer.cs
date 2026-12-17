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

public interface IFirewallSublayer
{
    void DestroyAllFilters();
    void DestroyFiltersByName(string name);
    List<Guid> GetFilters();
    uint GetFilterCount();
    void DestroyFilter(Guid filterId);

    Guid CreateLayerFilter(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
    Guid CreateRemoteIPv4Filter(DisplayData displayData, Action action, Layer layer, uint weight, string address, bool persistent = false, Guid id = new());
    Guid CreateAppFilter(DisplayData displayData, Action action, Layer layer, uint weight, string appIdentifier, bool isDnsPortExcluded, bool persistent = false, Guid id = new());
    Guid CreateRemoteNetworkIPFilter(DisplayData displayData, Action action, Layer layer, uint weight, NetworkAddress addr, bool persistent = false, Guid id = new());
    Guid CreateRemoteUdpPortFilter(DisplayData displayData, Action action, Layer layer, uint weight, uint port, bool persistent = false, Guid id = new());
    Guid CreateRemoteTcpPortFilter(DisplayData displayData, Action action, Layer layer, uint weight, uint port, bool persistent = false, Guid id = new());
    Guid CreateNetInterfaceFilter(DisplayData displayData, Action action, Layer layer, uint index, uint weight, bool persistent = false, Guid id = new());
    Guid CreateLoopbackFilter(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false);
    Guid BlockOutsideDns(DisplayData displayData, Layer layer, uint weight, Guid calloutGuid, uint index, bool persistent = false);
    Guid BlockOutsideOpenVpn(DisplayData displayData, Layer layer, uint weight, string openVpnPath, string serverIpAddress, bool persistent = false, Guid id = new());
    Guid PermitRouterSolicitationMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
    Guid PermitRouterAdvertisementMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
    Guid PermitNeighborSolicitationMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
    Guid PermitNeighborAdvertisementMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
    Guid PermitIcmpRedirectMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
    Guid PermitOutboundIpv6Dhcp(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
    Guid PermitInboundIpv6Dhcp(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new());
}
