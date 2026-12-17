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

using ProtonVPN.Common.Core.Networking;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;

namespace ProtonVPN.ProcessCommunication.EntityMapping.Common.Core.Networking;

public class DisconnectionIntentMapper : IMapper<DisconnectionIntent, DisconnectionIntentIpcEntity>
{
    public DisconnectionIntentIpcEntity Map(DisconnectionIntent leftEntity)
    {
        return leftEntity switch
        {
            DisconnectionIntent.UserRequested => DisconnectionIntentIpcEntity.UserRequested,
            DisconnectionIntent.Maintenance => DisconnectionIntentIpcEntity.Maintenance,
            _ => DisconnectionIntentIpcEntity.Unexpected,
        };
    }

    public DisconnectionIntent Map(DisconnectionIntentIpcEntity rightEntity)
    {
        return rightEntity switch
        {
            DisconnectionIntentIpcEntity.UserRequested => DisconnectionIntent.UserRequested,
            DisconnectionIntentIpcEntity.Maintenance => DisconnectionIntent.Maintenance,
            _ => DisconnectionIntent.Unexpected,
        };
    }
}
