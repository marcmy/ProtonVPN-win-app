/*
 * Copyright (c) 2025 Proton AG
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
using System.Diagnostics.CodeAnalysis;
using ProtonVPN.Common.Core.Dns;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.Common.Legacy.Helpers;
using ProtonVPN.Common.Legacy.KillSwitch;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Settings;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.Service.Firewall;
using ProtonVPN.Service.KillSwitch;

namespace ProtonVPN.Service.Settings;

public class ServiceSettings : IServiceSettings
{
    private readonly ISettingsFileStorage _storage;

    private readonly IIpFilter _ipFilter;
    private readonly IKillSwitchStateStorage? _killSwitchStateStorage;
    private MainSettingsIpcEntity? _settings;

    public event EventHandler<MainSettingsIpcEntity>? SettingsChanged;

    public ServiceSettings(ISettingsFileStorage storage, IIpFilter ipFilter, IKillSwitchStateStorage? killSwitchStateStorage = null)
    {
        _storage = storage;
        _ipFilter = ipFilter;
        _killSwitchStateStorage = killSwitchStateStorage;
    }

    public KillSwitchMode KillSwitchMode
    {
        get
        {
            Load();
            return (KillSwitchMode)_settings.KillSwitchMode;
        }
    }

    public SplitTunnelSettingsIpcEntity SplitTunnelSettings
    {
        get
        {
            Load();
            return _settings.SplitTunnel ??= new SplitTunnelSettingsIpcEntity();
        }
    }

    public bool Ipv6LeakProtection
    {
        get
        {
            Load();
            return _settings.Ipv6LeakProtection;
        }
    }

    public bool IsIpv6Enabled
    {
        get
        {
            Load();
            return _settings.IsIpv6Enabled;
        }
    }

    public List<string> Ipv6Fragments
    {
        get
        {
            Load();
            return _settings.Ipv6Fragments ??= [];
        }
    }

    public bool IsShareCrashReportsEnabled
    {
        get
        {
            Load();
            return _settings.IsShareCrashReportsEnabled;
        }
    }

    public bool IsLocalAreaNetworkAccessEnabled
    {
        get
        {
            Load();
            return _settings.IsLocalAreaNetworkAccessEnabled;
        }
    }

    public VpnProtocol VpnProtocol
    {
        get
        {
            Load();
            return (VpnProtocol)_settings.VpnProtocol;
        }
    }

    public OpenVpnAdapter OpenVpnAdapter
    {
        get
        {
            Load();
            return (OpenVpnAdapter)_settings.OpenVpnAdapter;
        }
    }

    public DnsBlockMode DnsBlockMode
    {
        get
        {
            Load();
            return (DnsBlockMode)_settings.DnsBlockMode;
        }
    }

    public bool IsPortForwardingForAppsEnabled
    {
        get
        {
            Load();
            return _settings.PortForwardingForApps;
        }
    }

    public void Apply(MainSettingsIpcEntity settings)
    {
        Ensure.NotNull(settings, nameof(settings));

        _settings = settings;
        Save(settings);

        SettingsChanged?.Invoke(this, settings);
    }

    [MemberNotNull(nameof(_settings))]
    private void Load()
    {
        if (_settings == null)
        {
            MainSettingsIpcEntity? stored = _storage.Get();
            _settings = stored ?? new MainSettingsIpcEntity();
            if (_settings.KillSwitchMode == KillSwitchModeIpcEntity.Off)
            {
                StandardKillSwitchState persistedStandardState = _killSwitchStateStorage?.Load() ?? StandardKillSwitchState.Disarmed;
                if (stored is null && persistedStandardState == StandardKillSwitchState.Armed)
                {
                    // The independent armed marker survives loss of both settings and WFP filters.
                    _settings.KillSwitchMode = KillSwitchModeIpcEntity.Soft;
                }
                else if (_ipFilter.PermanentSublayer.GetFilterCount() > 0)
                {
                    _settings.KillSwitchMode = persistedStandardState is StandardKillSwitchState.Armed or StandardKillSwitchState.Disarming
                        ? KillSwitchModeIpcEntity.Soft
                        : KillSwitchModeIpcEntity.Hard;
                }
            }
        }
    }

    private void Save(MainSettingsIpcEntity settings)
    {
        _storage.Set(settings);
    }
}
