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

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using ProtonVPN.Common.Core.Dns;
using ProtonVPN.Configurations.Contracts;
using ProtonVPN.Configurations.Contracts.Entities;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.NetworkFilter;
using ProtonVPN.Service.Driver;
using ProtonVPN.Service.Firewall;
using ProtonVPN.Vpn.NRPT;
using Action = ProtonVPN.NetworkFilter.Action;

namespace ProtonVPN.Service.Tests.Firewall;

[TestClass]
public class FirewallTransitionTests
{
    private ILogger _logger = null!;
    private ICalloutDriver _calloutDriver = null!;
    private IStaticConfiguration _staticConfig = null!;
    private INrptWrapper _nrptWrapper = null!;
    private InMemoryIpFilter _ipFilter = null!;
    private IpLayer _ipLayer = null!;

    [TestInitialize]
    public void Setup()
    {
        _logger = Substitute.For<ILogger>();
        _calloutDriver = Substitute.For<ICalloutDriver>();
        _staticConfig = Substitute.For<IStaticConfiguration>();
        IOpenVpnConfigurations openVpnConfig = Substitute.For<IOpenVpnConfigurations>();
        IWireGuardConfigurations wireGuardConfig = Substitute.For<IWireGuardConfigurations>();
        openVpnConfig.ExePath.Returns(@"C:\Program Files\Proton\VPN\openvpn.exe");
        wireGuardConfig.ServicePath.Returns(@"C:\Program Files\Proton\VPN\ProtonVPN.WireGuardService.exe");
        _staticConfig.ClientExePath.Returns(@"C:\Program Files\Proton\VPN\ProtonVPN.Client.exe");
        _staticConfig.ServiceExePath.Returns(@"C:\Program Files\Proton\VPN\ProtonVPNService.exe");
        _staticConfig.OpenVpn.Returns(openVpnConfig);
        _staticConfig.WireGuard.Returns(wireGuardConfig);

        _nrptWrapper = Substitute.For<INrptWrapper>();
        _nrptWrapper.CreateRule().Returns(true);
        _ipFilter = new InMemoryIpFilter();
        _ipLayer = new IpLayer();
    }

    [TestMethod]
    public void PersistentEnable_InstallsIpv4Ipv6AndDnsBlockFilters_AndVerifiesProtection()
    {
        Service.Firewall.Firewall firewall = CreateFirewall();

        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 7,
            AddInterfaceFilters = true,
            Persistent = true,
            DnsLeakOnly = false,
            DnsBlockMode = DnsBlockMode.Nrpt,
            IsLocalAreaNetworkAccessEnabled = true,
        });

        firewall.LeakProtectionEnabled.Should().BeTrue();
        firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
        _ipFilter.Permanent.HasPersistentFullBlock(Layer.AppAuthConnectV4).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentFullBlock(Layer.AppAuthConnectV6).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentFullBlock(Layer.AppAuthRecvAcceptV6).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentDnsBlock(Layer.AppAuthConnectV4, "UDP", 53).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentDnsBlock(Layer.AppAuthConnectV4, "TCP", 53).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentDnsBlock(Layer.AppAuthConnectV6, "UDP", 53).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentDnsBlock(Layer.AppAuthConnectV6, "TCP", 53).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentDnsBlock(Layer.AppAuthRecvAcceptV6, "UDP", 53).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentDnsBlock(Layer.AppAuthRecvAcceptV6, "TCP", 53).Should().BeTrue();
    }

    [TestMethod]
    public void PersistentVerification_FailsWhenAnyRequiredFullLayerBlockDisappears()
    {
        foreach (Layer layer in new[] { Layer.AppAuthConnectV4, Layer.AppAuthConnectV6, Layer.AppAuthRecvAcceptV6 })
        {
            _ipFilter = new InMemoryIpFilter();
            Service.Firewall.Firewall firewall = CreateFirewall();
            firewall.EnableLeakProtection(new FirewallParams
            {
                Persistent = true,
                DnsBlockMode = DnsBlockMode.Nrpt,
            });
            firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
            Guid block = _ipFilter.Permanent.ActiveFilters.Single(f =>
                f.Kind == "Layer" && f.Layer == layer && f.Action == Action.SoftBlock).Guid;
            _ipFilter.Permanent.DestroyFilter(block);
            _ipFilter.Permanent.GetFilterCount().Should().BeGreaterThan(0);
            firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse(
                $"missing {layer} cannot be masked by unrelated persistent filters");
        }
    }

    [TestMethod]
    public void PersistentProtection_ReapplyRestoresMissingBlockRulesWithoutDeletingSurvivors()
    {
        Service.Firewall.Firewall firewall = CreateFirewall();
        FirewallParams Desired() => new() { Persistent = true, DnsBlockMode = DnsBlockMode.Nrpt };
        firewall.EnableLeakProtection(Desired());
        foreach (Layer layer in new[] { Layer.AppAuthConnectV4, Layer.AppAuthConnectV6, Layer.AppAuthRecvAcceptV6 })
        {
            foreach (string kind in new[] { "Layer", "RemoteUdpPort", "RemoteTcpPort" })
            {
                Guid missing = _ipFilter.Permanent.ActiveFilters.Single(f => f.Layer == layer && f.Kind == kind &&
                    (kind == "Layer" ? f.Action == Action.SoftBlock : f.Action == Action.HardBlock && f.Port == 53)).Guid;
                _ipFilter.Permanent.DestroyFilter(missing);
                firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();
                List<Guid> survivors = _ipFilter.Permanent.GetFilters();
                firewall.EnableLeakProtection(Desired());
                firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
                _ipFilter.Permanent.GetFilters().Should().Contain(survivors);
                _ipFilter.Permanent.GetFilterCount().Should().Be((uint)survivors.Count + 1);
            }
        }
    }

    [TestMethod]
    public void SessionTypeTransition_DynamicToPermanentAndBack_HasZeroLeakWindowAtEveryIntermediateStep()
    {
        Service.Firewall.Firewall firewall = CreateFirewall();

        // Start in Dynamic mode (KillSwitch Off while connected)
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 5,
            AddInterfaceFilters = true,
            Persistent = false,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        // Assert that at EVERY intermediate WFP add/delete step, IPv4, IPv6, and DNS blocks stay active across dynamic+permanent.
        int observedMutations = 0;
        _ipFilter.OnMutation = () =>
        {
            observedMutations++;
            AssertNoLeakWindow(_ipFilter);
        };

        // Transition Dynamic -> Permanent (Off -> Standard/Advanced while connected)
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 5,
            AddInterfaceFilters = true,
            Persistent = true,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        observedMutations.Should().BeGreaterThan(0);
        firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
        _ipFilter.Dynamic.GetFilterCount().Should().Be(0);

        // Transition Permanent -> Dynamic (Standard/Advanced -> Off while connected)
        observedMutations = 0;
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 5,
            AddInterfaceFilters = true,
            Persistent = false,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        observedMutations.Should().BeGreaterThan(0);
        firewall.LeakProtectionEnabled.Should().BeTrue();
        firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0);
        _ipFilter.Dynamic.GetFilterCount().Should().BeGreaterThan(0);
    }

    [TestMethod]
    public void DnsCalloutTeardown_OnDisconnectOrModeSwitch_DeletesDnsHardPermitBeforeCalloutOnDynamicSublayer()
    {
        Service.Firewall.Firewall firewall = CreateFirewall();

        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 9,
            AddInterfaceFilters = true,
            Persistent = true,
            DnsBlockMode = DnsBlockMode.Callout,
            IsLocalAreaNetworkAccessEnabled = true,
        });

        _ipFilter.Dynamic.ActiveFilters.Any(f => f.Kind == "BlockOutsideDns").Should().BeTrue();
        _ipFilter.Dynamic.ActiveFilters.Any(f => f.Kind == "RemoteUdpPort" && f.Action == Action.HardPermit && f.Port == 53).Should().BeTrue();

        _ipFilter.Operations.Clear();

        // Transition to Disconnected (AddInterfaceFilters = false, ServerIp = "")
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = string.Empty,
            InterfaceIndex = 0,
            AddInterfaceFilters = false,
            Persistent = true,
            DnsBlockMode = DnsBlockMode.Callout,
            IsLocalAreaNetworkAccessEnabled = true,
        });

        // Verify UDP 53 HardPermit was removed BEFORE the BlockOutsideDns callout, both via DynamicSublayer.
        int permitDeleteIndex = _ipFilter.Operations.FindIndex(op =>
            op.Operation == "DestroyFilter" && op.Sublayer == SessionType.Dynamic && op.FilterKind == "RemoteUdpPort" && op.FilterAction == Action.HardPermit);
        int calloutDeleteIndex = _ipFilter.Operations.FindIndex(op =>
            op.Operation == "DestroyFilter" && op.Sublayer == SessionType.Dynamic && op.FilterKind == "BlockOutsideDns");

        permitDeleteIndex.Should().BeGreaterThanOrEqualTo(0);
        calloutDeleteIndex.Should().BeGreaterThan(permitDeleteIndex, "UDP 53 HardPermit must always be deleted before tearing down the DNS callout.");

        // Stale tunnel/server permits must all be gone on Disconnected while persistent blocks remain active.
        _ipFilter.Permanent.ActiveFilters.Any(f => f.Kind == "NetInterface").Should().BeFalse();
        _ipFilter.Permanent.ActiveFilters.Any(f => f.Kind == "RemoteIPv4").Should().BeFalse();
        _ipFilter.Permanent.ActiveFilters.Any(f => f.Kind == "BlockOutsideOpenVpn").Should().BeFalse();
        _ipFilter.Dynamic.ActiveFilters.Any(f => f.Kind == "BlockOutsideDns").Should().BeFalse();
        _ipFilter.Dynamic.ActiveFilters.Any(f => f.Kind == "RemoteUdpPort" && f.Action == Action.HardPermit && f.Port == 53).Should().BeFalse();
        firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    public void PermanentStateAfterReboot_ReconcilesFullFilterSetBeforeDeletingOldPermanentFilters()
    {
        // Simulate pre-existing persistent filters left across reboot in PermanentSublayer
        Guid oldIpv4 = _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Old IPv4", ""), Action.SoftBlock, Layer.AppAuthConnectV4, 1, persistent: true);
        Guid oldIpv6 = _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Old IPv6", ""), Action.SoftBlock, Layer.AppAuthConnectV6, 1, persistent: true);
        Guid oldIpv6Recv = _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Old IPv6 Recv", ""), Action.SoftBlock, Layer.AppAuthRecvAcceptV6, 1, persistent: true);
        Guid oldDnsV4Udp = _ipFilter.Permanent.CreateRemoteUdpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV4, 3, 53, persistent: true);
        Guid oldDnsV4Tcp = _ipFilter.Permanent.CreateRemoteTcpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV4, 3, 53, persistent: true);
        Guid oldDnsV6Udp = _ipFilter.Permanent.CreateRemoteUdpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV6, 3, 53, persistent: true);
        Guid oldDnsV6Tcp = _ipFilter.Permanent.CreateRemoteTcpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV6, 3, 53, persistent: true);

        Service.Firewall.Firewall firewall = CreateFirewall();
        firewall.Start();
        firewall.LeakProtectionEnabled.Should().BeTrue();

        _ipFilter.OnMutation = () => AssertNoLeakWindow(_ipFilter);

        // Reconcile into full persistent Disconnected state (e.g., KillSwitch.Start() after reboot)
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = string.Empty,
            AddInterfaceFilters = false,
            Persistent = true,
            DnsLeakOnly = false,
            DnsBlockMode = DnsBlockMode.Nrpt,
            IsLocalAreaNetworkAccessEnabled = false,
        });

        // Old GUIDs must be gone, replaced cleanly by new persistent filters with zero leak window.
        List<Guid> remaining = _ipFilter.Permanent.GetFilters();
        remaining.Should().NotContain(oldIpv4);
        remaining.Should().NotContain(oldIpv6);
        remaining.Should().NotContain(oldIpv6Recv);
        remaining.Should().NotContain(oldDnsV4Udp);
        remaining.Should().NotContain(oldDnsV4Tcp);
        remaining.Should().NotContain(oldDnsV6Udp);
        remaining.Should().NotContain(oldDnsV6Tcp);
        firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    public void PermanentStateAfterReboot_DowngradingToDynamic_InstallsDynamicFiltersBeforeRemovingPermanent()
    {
        _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Old IPv4", ""), Action.SoftBlock, Layer.AppAuthConnectV4, 1, persistent: true);
        _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Old IPv6", ""), Action.SoftBlock, Layer.AppAuthConnectV6, 1, persistent: true);
        _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Old IPv6 Recv", ""), Action.SoftBlock, Layer.AppAuthRecvAcceptV6, 1, persistent: true);
        _ipFilter.Permanent.CreateRemoteUdpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV4, 3, 53, persistent: true);
        _ipFilter.Permanent.CreateRemoteTcpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV4, 3, 53, persistent: true);
        _ipFilter.Permanent.CreateRemoteUdpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV6, 3, 53, persistent: true);
        _ipFilter.Permanent.CreateRemoteTcpPortFilter(new DisplayData("Old DNS", ""), Action.HardBlock, Layer.AppAuthConnectV6, 3, 53, persistent: true);

        Service.Firewall.Firewall firewall = CreateFirewall();
        firewall.Start();

        _ipFilter.OnMutation = () => AssertNoLeakWindow(_ipFilter);

        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 4,
            AddInterfaceFilters = true,
            Persistent = false,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        _ipFilter.Permanent.GetFilterCount().Should().Be(0);
        _ipFilter.Dynamic.GetFilterCount().Should().BeGreaterThan(0);
        firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();
    }

    [TestMethod]
    public void ApplyFiltersFailure_DoesNotDeleteExistingFilters_AndNeverClaimsProtectionWhenUninstalled()
    {
        Service.Firewall.Firewall firewall = CreateFirewall();

        // Fail on initial enable: must NOT claim LeakProtectionEnabled or VerifyPersistentLeakProtectionActive
        _ipFilter.Permanent.FailOnCreateCallNumber = 4;
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            Persistent = true,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        firewall.LeakProtectionEnabled.Should().BeFalse();
        firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0, "partial filters from failed initial enable must be rolled back");

        // Now succeed cleanly
        _ipFilter.Permanent.FailOnCreateCallNumber = null;
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 5,
            AddInterfaceFilters = true,
            Persistent = true,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        List<Guid> establishedPermanent = _ipFilter.Permanent.GetFilters();
        establishedPermanent.Count.Should().BeGreaterThan(0);
        firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();

        // Inject failure during Permanent -> Dynamic downgrade: pre-existing permanent filters MUST stay intact!
        _ipFilter.Dynamic.FailOnCreateCallNumber = 3;
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 5,
            AddInterfaceFilters = true,
            Persistent = false,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        _ipFilter.Permanent.GetFilters().Should().BeEquivalentTo(establishedPermanent);
        _ipFilter.Dynamic.GetFilterCount().Should().Be(0);
        firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    public void SplitTunnelPermitDnsLeakOnly_DoesNotClaimFullPersistentBlock_UntilUpgradedToFullBlock()
    {
        Service.Firewall.Firewall firewall = CreateFirewall();

        // Connected in SplitTunnel Permit mode -> DnsLeakOnly = true
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = "198.51.100.10",
            InterfaceIndex = 8,
            AddInterfaceFilters = true,
            Persistent = true,
            DnsLeakOnly = true,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        firewall.LeakProtectionEnabled.Should().BeTrue();
        firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse(
            "DnsLeakOnly mode does not block non-DNS IPv4/IPv6 traffic and must not claim full persistent kill switch protection.");

        // Upgrade to full persistent block (e.g., before disconnect/shutdown/maintenance)
        firewall.EnableLeakProtection(new FirewallParams
        {
            ServerIp = string.Empty,
            InterfaceIndex = 0,
            AddInterfaceFilters = false,
            Persistent = true,
            DnsLeakOnly = false,
            DnsBlockMode = DnsBlockMode.Nrpt,
        });

        firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
        _ipFilter.Permanent.HasPersistentFullBlock(Layer.AppAuthConnectV4).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentFullBlock(Layer.AppAuthConnectV6).Should().BeTrue();
        _ipFilter.Permanent.HasPersistentFullBlock(Layer.AppAuthRecvAcceptV6).Should().BeTrue();
    }

    private Service.Firewall.Firewall CreateFirewall()
    {
        return new Service.Firewall.Firewall(
            _logger,
            _calloutDriver,
            _staticConfig,
            _ipLayer,
            _ipFilter,
            _nrptWrapper);
    }

    private static void AssertNoLeakWindow(InMemoryIpFilter ipFilter)
    {
        List<RecordedFilter> all = [.. ipFilter.Dynamic.ActiveFilters, .. ipFilter.Permanent.ActiveFilters];
        all.Any(f => f.Kind == "Layer" && f.Layer == Layer.AppAuthConnectV4 && f.Action == Action.SoftBlock)
            .Should().BeTrue("IPv4 block filter must never drop to zero during a firewall transition");
        all.Any(f => f.Kind == "Layer" && f.Layer == Layer.AppAuthConnectV6 && f.Action == Action.SoftBlock)
            .Should().BeTrue("IPv6 connect block filter must never drop to zero during a firewall transition");
        all.Any(f => f.Kind == "Layer" && f.Layer == Layer.AppAuthRecvAcceptV6 && f.Action == Action.SoftBlock)
            .Should().BeTrue("IPv6 recv-accept block filter must never drop to zero during a firewall transition");
        all.Any(f => f.Kind == "RemoteUdpPort" && f.Layer == Layer.AppAuthConnectV4 && f.Action == Action.HardBlock && f.Port == 53)
            .Should().BeTrue("IPv4 UDP DNS block filter must never drop to zero during a firewall transition");
        all.Any(f => f.Kind == "RemoteTcpPort" && f.Layer == Layer.AppAuthConnectV4 && f.Action == Action.HardBlock && f.Port == 53)
            .Should().BeTrue("IPv4 TCP DNS block filter must never drop to zero during a firewall transition");
    }

    internal sealed record RecordedFilter(
        Guid Guid,
        string Kind,
        string Name,
        Action Action,
        Layer Layer,
        uint Weight,
        bool Persistent,
        uint? Port = null);

    internal sealed record RecordedOperation(
        string Operation,
        SessionType Sublayer,
        Guid? FilterGuid,
        string? FilterKind,
        Action? FilterAction);

    internal sealed class InMemoryIpFilter : IIpFilter
    {
        public InMemoryFirewallSublayer Permanent { get; }
        public InMemoryFirewallSublayer Dynamic { get; }
        public List<RecordedOperation> Operations { get; } = [];
        public System.Action? OnMutation { get; set; }

        public InMemoryIpFilter()
        {
            Permanent = new InMemoryFirewallSublayer(SessionType.Permanent, Operations, () => OnMutation?.Invoke());
            Dynamic = new InMemoryFirewallSublayer(SessionType.Dynamic, Operations, () => OnMutation?.Invoke());
        }

        public IFirewallSublayer PermanentSublayer => Permanent;
        public IFirewallSublayer DynamicSublayer => Dynamic;
        public IFirewallSublayer GetSublayer(SessionType type) => type == SessionType.Dynamic ? Dynamic : Permanent;
    }

    internal sealed class InMemoryFirewallSublayer : IFirewallSublayer
    {
        private readonly SessionType _sessionType;
        private readonly List<RecordedOperation> _operations;
        private readonly System.Action _onMutation;
        private readonly List<RecordedFilter> _filters = [];
        private int _createCount;

        public InMemoryFirewallSublayer(SessionType sessionType, List<RecordedOperation> operations, System.Action onMutation)
        {
            _sessionType = sessionType;
            _operations = operations;
            _onMutation = onMutation;
        }

        public int? FailOnCreateCallNumber { get; set; }
        public IReadOnlyList<RecordedFilter> ActiveFilters => _filters;

        public bool HasPersistentFullBlock(Layer layer) =>
            _filters.Any(f => f.Kind == "Layer" && f.Layer == layer && f.Action == Action.SoftBlock && f.Persistent);

        public bool HasPersistentDnsBlock(Layer layer, string proto, uint port) =>
            _filters.Any(f => f.Kind == (proto == "UDP" ? "RemoteUdpPort" : "RemoteTcpPort") &&
                              f.Layer == layer && f.Action == Action.HardBlock && f.Port == port && f.Persistent);

        public void DestroyAllFilters()
        {
            _filters.Clear();
            _operations.Add(new RecordedOperation("DestroyAllFilters", _sessionType, null, null, null));
            _onMutation();
        }

        public void DestroyFiltersByName(string name)
        {
            _filters.RemoveAll(f => f.Name == name);
            _operations.Add(new RecordedOperation("DestroyFiltersByName", _sessionType, null, name, null));
            _onMutation();
        }

        public List<Guid> GetFilters() => _filters.Select(f => f.Guid).ToList();

        public uint GetFilterCount() => (uint)_filters.Count;

        public void DestroyFilter(Guid filterId)
        {
            RecordedFilter? existing = _filters.FirstOrDefault(f => f.Guid == filterId);
            if (existing is not null)
            {
                _filters.Remove(existing);
            }

            _operations.Add(new RecordedOperation("DestroyFilter", _sessionType, filterId, existing?.Kind, existing?.Action));
            _onMutation();
        }

        public Guid CreateLayerFilter(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("Layer", displayData.Name, action, layer, weight, persistent, id);

        public Guid CreateRemoteIPv4Filter(DisplayData displayData, Action action, Layer layer, uint weight, string address, bool persistent = false, Guid id = new()) =>
            Add("RemoteIPv4", displayData.Name, action, layer, weight, persistent, id);

        public Guid CreateAppFilter(DisplayData displayData, Action action, Layer layer, uint weight, string appIdentifier, bool isDnsPortExcluded, bool persistent = false, Guid id = new()) =>
            Add("App", displayData.Name, action, layer, weight, persistent, id);

        public Guid CreateRemoteNetworkIPFilter(DisplayData displayData, Action action, Layer layer, uint weight, NetworkAddress addr, bool persistent = false, Guid id = new()) =>
            Add("RemoteNetworkIP", displayData.Name, action, layer, weight, persistent, id);

        public Guid CreateRemoteUdpPortFilter(DisplayData displayData, Action action, Layer layer, uint weight, uint port, bool persistent = false, Guid id = new()) =>
            Add("RemoteUdpPort", displayData.Name, action, layer, weight, persistent, id, port);

        public Guid CreateRemoteTcpPortFilter(DisplayData displayData, Action action, Layer layer, uint weight, uint port, bool persistent = false, Guid id = new()) =>
            Add("RemoteTcpPort", displayData.Name, action, layer, weight, persistent, id, port);

        public Guid CreateNetInterfaceFilter(DisplayData displayData, Action action, Layer layer, uint index, uint weight, bool persistent = false, Guid id = new()) =>
            Add("NetInterface", displayData.Name, action, layer, weight, persistent, id);

        public Guid CreateLoopbackFilter(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false) =>
            Add("Loopback", displayData.Name, action, layer, weight, persistent, Guid.Empty);

        public Guid BlockOutsideDns(DisplayData displayData, Layer layer, uint weight, Guid calloutGuid, uint index, bool persistent = false) =>
            Add("BlockOutsideDns", displayData.Name, Action.Callout, layer, weight, persistent, Guid.Empty);

        public Guid BlockOutsideOpenVpn(DisplayData displayData, Layer layer, uint weight, string openVpnPath, string serverIpAddress, bool persistent = false, Guid id = new()) =>
            Add("BlockOutsideOpenVpn", displayData.Name, Action.HardBlock, layer, weight, persistent, id);

        public Guid PermitRouterSolicitationMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("Ndp", displayData.Name, action, layer, weight, persistent, id);

        public Guid PermitRouterAdvertisementMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("Ndp", displayData.Name, action, layer, weight, persistent, id);

        public Guid PermitNeighborSolicitationMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("Ndp", displayData.Name, action, layer, weight, persistent, id);

        public Guid PermitNeighborAdvertisementMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("Ndp", displayData.Name, action, layer, weight, persistent, id);

        public Guid PermitIcmpRedirectMessage(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("Ndp", displayData.Name, action, layer, weight, persistent, id);

        public Guid PermitOutboundIpv6Dhcp(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("DhcpV6", displayData.Name, action, layer, weight, persistent, id);

        public Guid PermitInboundIpv6Dhcp(DisplayData displayData, Action action, Layer layer, uint weight, bool persistent = false, Guid id = new()) =>
            Add("DhcpV6", displayData.Name, action, layer, weight, persistent, id);

        private Guid Add(string kind, string name, Action action, Layer layer, uint weight, bool persistent, Guid requestedId, uint? port = null)
        {
            _createCount++;
            if (FailOnCreateCallNumber.HasValue && _createCount == FailOnCreateCallNumber.Value)
            {
                throw new NetworkFilterException(0x80320012);
            }

            Guid guid = requestedId == Guid.Empty ? Guid.NewGuid() : requestedId;
            _filters.Add(new RecordedFilter(guid, kind, name, action, layer, weight, persistent, port));
            _operations.Add(new RecordedOperation("AddFilter", _sessionType, guid, kind, action));
            _onMutation();
            return guid;
        }
    }
}
