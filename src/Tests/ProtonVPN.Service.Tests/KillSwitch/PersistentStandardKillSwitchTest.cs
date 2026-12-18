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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using ProtonVPN.Common.Core.Dns;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.Common.Legacy.KillSwitch;
using ProtonVPN.Common.Legacy.Vpn;
using ProtonVPN.Configurations.Contracts;
using ProtonVPN.Configurations.Contracts.Entities;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.NetworkFilter;
using ProtonVPN.OperatingSystems.Network.Contracts;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Dns;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Settings;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.Service.Driver;
using ProtonVPN.Service.Firewall;
using ProtonVPN.Service.KillSwitch;
using ProtonVPN.Service.PortMapping;
using ProtonVPN.Service.ProcessCommunication;
using ProtonVPN.Service.Settings;
using ProtonVPN.Service.SplitTunneling;
using ProtonVPN.Service.StateMachine;
using ProtonVPN.Service.StateMachine.SideEffects;
using ProtonVPN.Service.Tests.Firewall;
using ProtonVPN.Service.Vpn;
using ProtonVPN.Vpn.Connection;
using ProtonVPN.Vpn.LocalAgent;
using ProtonVPN.Vpn.NRPT;
using ProtonVPN.Vpn.PortMapping;

namespace ProtonVPN.Service.Tests.KillSwitch;

[TestClass]
public class PersistentStandardKillSwitchTest
{
    private string _tempDir = null!;
    private string _stateFilePath = null!;
    private ILogger _logger = null!;
    private FirewallTransitionTests.InMemoryIpFilter _ipFilter = null!;
    private Service.Firewall.Firewall _firewall = null!;
    private KillSwitchStateStorage _stateStorage = null!;
    private ISettingsFileStorage _settingsFileStorage = null!;
    private ServiceSettings _serviceSettings = null!;
    private INetworkInterfaceProvider _networkInterfaceProvider = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Directory.CreateTempSubdirectory("proton-ks-test-").FullName;
        _stateFilePath = Path.Combine(_tempDir, "KillSwitchState.json");
        _logger = Substitute.For<ILogger>();
        _ipFilter = new FirewallTransitionTests.InMemoryIpFilter();
        _stateStorage = new KillSwitchStateStorage(_logger, _stateFilePath);
        _settingsFileStorage = Substitute.For<ISettingsFileStorage>();
        _networkInterfaceProvider = Substitute.For<INetworkInterfaceProvider>();

        _firewall = CreateRealFirewall(_ipFilter);
        _serviceSettings = new ServiceSettings(_settingsFileStorage, _ipFilter, _stateStorage);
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
    public void ServiceMaintenancePipe_OnlyLocalAdministratorsAndSystemAreGrantedAccess()
    {
        var security = MaintenanceServicePipe.CreateSecurity();
        security.AreAccessRulesProtected.Should().BeTrue();
        var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
        int allowed = 0;
        foreach (System.IO.Pipes.PipeAccessRule rule in rules)
        {
            var sid = (System.Security.Principal.SecurityIdentifier)rule.IdentityReference;
            if (rule.AccessControlType == System.Security.AccessControl.AccessControlType.Allow)
            {
                (sid.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid) ||
                    sid.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid)).Should().BeTrue();
                allowed++;
            }
        }
        allowed.Should().Be(2);
    }

    [TestMethod]
    public async Task ServiceMaintenanceGate_ExcludesConcurrentOperationsAndReleasesOnCancel()
    {
        MaintenanceShutdownCoordinator coordinator = new();
        MaintenanceShutdownResult result = new(true, true, KillSwitchMode.Soft, true,
            VpnProtocol.WireGuardUdp, "", "");
        using (IDisposable operation = coordinator.TryBeginOperation()!)
        {
            operation.Should().NotBeNull();
            Func<Task> blocked = async () => await coordinator.PrepareAsync(_ => Task.FromResult(result), default);
            await blocked.Should().ThrowAsync<InvalidOperationException>();
        }

        TaskCompletionSource<MaintenanceShutdownResult> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<MaintenanceShutdownResult> preparation = coordinator.PrepareAsync(_ => pending.Task, default);
        coordinator.TryBeginOperation().Should().BeNull();
        Func<Task> duplicate = async () => await coordinator.PrepareAsync(_ => Task.FromResult(result), default);
        await duplicate.Should().ThrowAsync<InvalidOperationException>();
        pending.SetResult(result);
        await preparation;
        coordinator.IsMaintenanceShutdownRequested.Should().BeTrue();
        coordinator.GetPreparedResult().Should().Be(result);
        coordinator.TryBeginOperation().Should().BeNull();

        coordinator.CancelMaintenance();
        coordinator.IsMaintenanceShutdownRequested.Should().BeFalse();
        coordinator.GetPreparedResult().Should().BeNull();
        using IDisposable? recovered = coordinator.TryBeginOperation();
        recovered.Should().NotBeNull();
    }

    [TestMethod]
    public async Task ServiceMaintenanceGate_FailedOrCancelledPreparationReleasesReservation()
    {
        MaintenanceShutdownCoordinator coordinator = new();
        Func<Task> failure = async () => await coordinator.PrepareAsync(
            _ => Task.FromException<MaintenanceShutdownResult>(new IOException("fixture failure")), default);
        await failure.Should().ThrowAsync<IOException>();

        Task<MaintenanceShutdownResult> preparation = coordinator.PrepareAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }, default);
        coordinator.TryBeginOperation().Should().BeNull();
        coordinator.CancelMaintenance();
        Func<Task> cancelled = async () => await preparation;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        coordinator.IsMaintenanceShutdownRequested.Should().BeFalse();
        using IDisposable? recovered = coordinator.TryBeginOperation();
        recovered.Should().NotBeNull();
    }

    [TestMethod]
    public void StandardKillSwitch_ArmsPersistentlyOnConnecting_BeforeTunnelEstablishes()
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        killSwitch.IsStandardKillSwitchArmed.Should().BeFalse();
        _firewall.LeakProtectionEnabled.Should().BeFalse();

        killSwitch.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));

        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Armed);
    }

    [TestMethod]
    public void StandardKillSwitch_FailedInitialFilterInstall_PreservesArmedIntentForRestart()
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();
        _ipFilter.Permanent.FailOnCreateCallNumber = 4;
        killSwitch.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();
        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Armed);

        _ipFilter.Permanent.FailOnCreateCallNumber = null;
        Service.Firewall.Firewall restartedFirewall = CreateRealFirewall(_ipFilter);
        restartedFirewall.Start();
        new Service.KillSwitch.KillSwitch(restartedFirewall, _serviceSettings, _networkInterfaceProvider, _stateStorage, _logger).Start();
        restartedFirewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    public void StandardKillSwitch_UserRequestedDisconnect_ReleasesProtectionAndPersistsDisarmed()
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        killSwitch.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        killSwitch.OnVpnConnected(new VpnState(VpnStatus.Connected, VpnError.None, "10.2.0.2", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));

        killSwitch.OnVpnDisconnected(new VpnState(
            VpnStatus.Disconnected,
            VpnError.None,
            VpnProtocol.WireGuardUdp,
            DisconnectionIntent.UserRequested));

        killSwitch.IsStandardKillSwitchArmed.Should().BeFalse();
        _firewall.LeakProtectionEnabled.Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0);
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Disarmed);
    }

    [TestMethod]
    [DataRow(VpnError.None)]
    [DataRow(VpnError.Unknown)]
    [DataRow(VpnError.SessionLimitReachedPlus)]
    [DataRow(VpnError.NoTapAdaptersError)]
    [DataRow(VpnError.PingTimeoutError)]
    public void StandardKillSwitch_UnexpectedDisconnect_RetainsPersistentProtectionRegardlessOfError(VpnError error)
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        killSwitch.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        killSwitch.OnVpnConnected(new VpnState(VpnStatus.Connected, VpnError.None, "10.2.0.2", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));

        killSwitch.OnVpnDisconnected(new VpnState(
            VpnStatus.Disconnected,
            error,
            VpnProtocol.WireGuardUdp,
            DisconnectionIntent.Unexpected));

        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Armed);
    }

    [TestMethod]
    public void ServiceRestartAndReboot_WhenArmed_PreservesSoftModeAndProtection()
    {
        // First service lifetime: connect with Standard Kill Switch, then crash/reboot (no UserRequested disconnect)
        MainSettingsIpcEntity savedSettings = CreateSettings(KillSwitchModeIpcEntity.Soft);
        _settingsFileStorage.Get().Returns(savedSettings);
        _serviceSettings.Apply(savedSettings);

        Service.KillSwitch.KillSwitch firstInstance = CreateKillSwitch();
        firstInstance.Start();
        firstInstance.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        _ipFilter.Dynamic.DestroyAllFilters(); // Simulate process crash/reboot tearing down dynamic WFP session

        // Second service lifetime on same persistent WFP sublayer + persisted KillSwitchState.json
        Service.Firewall.Firewall rebootedFirewall = CreateRealFirewall(_ipFilter);
        rebootedFirewall.Start();
        ServiceSettings rebootedSettings = new(_settingsFileStorage, _ipFilter, _stateStorage);
        Service.KillSwitch.KillSwitch rebootedKillSwitch = new(rebootedFirewall, rebootedSettings, _networkInterfaceProvider, _stateStorage, _logger);
        rebootedKillSwitch.Start();

        // ServiceSettings.Load() MUST NOT corrupt Soft -> Hard!
        rebootedSettings.KillSwitchMode.Should().Be(KillSwitchMode.Soft);
        rebootedKillSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
        rebootedFirewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();

        // Startup VpnService.TriggerDisconnectAsync -> ReportDisconnected(VpnError.None) (Unexpected intent) must NOT disarm!
        rebootedKillSwitch.OnVpnDisconnected(new VpnState(VpnStatus.Disconnected, VpnError.None, VpnProtocol.Smart, DisconnectionIntent.Unexpected));
        rebootedKillSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
        rebootedFirewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    public void ServiceRestart_AfterIntentionalDisconnect_NeverAccidentallyRestoresProtection()
    {
        MainSettingsIpcEntity savedSettings = CreateSettings(KillSwitchModeIpcEntity.Soft);
        _settingsFileStorage.Get().Returns(savedSettings);
        _serviceSettings.Apply(savedSettings);

        Service.KillSwitch.KillSwitch firstInstance = CreateKillSwitch();
        firstInstance.Start();
        firstInstance.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        firstInstance.OnVpnDisconnected(new VpnState(VpnStatus.Disconnected, VpnError.None, VpnProtocol.WireGuardUdp, DisconnectionIntent.UserRequested));

        // Restart service
        Service.Firewall.Firewall restartedFirewall = CreateRealFirewall(_ipFilter);
        restartedFirewall.Start();
        ServiceSettings restartedSettings = new(_settingsFileStorage, _ipFilter, _stateStorage);
        Service.KillSwitch.KillSwitch restartedKillSwitch = new(restartedFirewall, restartedSettings, _networkInterfaceProvider, _stateStorage, _logger);
        restartedKillSwitch.Start();
        restartedKillSwitch.OnVpnDisconnected(new VpnState(VpnStatus.Disconnected, VpnError.None, VpnProtocol.Smart, DisconnectionIntent.Unexpected));

        restartedSettings.KillSwitchMode.Should().Be(KillSwitchMode.Soft);
        restartedKillSwitch.IsStandardKillSwitchArmed.Should().BeFalse();
        restartedFirewall.LeakProtectionEnabled.Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0);
    }

    [TestMethod]
    public void StartupReconciliation_HandlesCrashBeforePersist_CrashMidDisarm_AndMissingFiltersWhenArmed()
    {
        MainSettingsIpcEntity savedSettings = CreateSettings(KillSwitchModeIpcEntity.Soft);
        _settingsFileStorage.Get().Returns(savedSettings);

        // Case 1: Crash mid-disarm (Disarming + leftover permanent filters) -> completes disarm cleanly
        _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Leftover", ""), ProtonVPN.NetworkFilter.Action.SoftBlock, Layer.AppAuthConnectV4, 1, persistent: true);
        _stateStorage.Save(StandardKillSwitchState.Disarming);
        Service.Firewall.Firewall fw1 = CreateRealFirewall(_ipFilter);
        fw1.Start();
        Service.KillSwitch.KillSwitch ks1 = new(fw1, new ServiceSettings(_settingsFileStorage, _ipFilter, _stateStorage), _networkInterfaceProvider, _stateStorage, _logger);
        ks1.Start();
        ks1.IsStandardKillSwitchArmed.Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0);
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Disarmed);

        // Case 2: Crash after arming WFP before saving Armed (Disarmed + permanent filters > 0) -> fails closed to Armed
        _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Unpersisted", ""), ProtonVPN.NetworkFilter.Action.SoftBlock, Layer.AppAuthConnectV4, 1, persistent: true);
        _stateStorage.Save(StandardKillSwitchState.Disarmed);
        Service.Firewall.Firewall fw2 = CreateRealFirewall(_ipFilter);
        fw2.Start();
        Service.KillSwitch.KillSwitch ks2 = new(fw2, new ServiceSettings(_settingsFileStorage, _ipFilter, _stateStorage), _networkInterfaceProvider, _stateStorage, _logger);
        ks2.Start();
        ks2.IsStandardKillSwitchArmed.Should().BeTrue();
        fw2.VerifyPersistentLeakProtectionActive().Should().BeTrue();
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Armed);

        // Case 3: Armed persisted but WFP filters wiped (Armed + 0 filters) -> fails closed and re-arms
        _ipFilter.Permanent.DestroyAllFilters();
        _stateStorage.Save(StandardKillSwitchState.Armed);
        Service.Firewall.Firewall fw3 = CreateRealFirewall(_ipFilter);
        fw3.Start();
        Service.KillSwitch.KillSwitch ks3 = new(fw3, new ServiceSettings(_settingsFileStorage, _ipFilter, _stateStorage), _networkInterfaceProvider, _stateStorage, _logger);
        ks3.Start();
        ks3.IsStandardKillSwitchArmed.Should().BeTrue();
        fw3.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    [DataRow("{corrupt json!!!")]
    [DataRow("{}")]
    [DataRow("{\"State\":null}")]
    [DataRow("{\"State\":999}")]
    [DataRow("{\"State\":\"Unknown\"}")]
    public void CorruptKillSwitchStateFile_FailsClosedToArmed(string content)
    {
        File.WriteAllText(_stateFilePath, content);
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Armed);
    }

    [TestMethod]
    public void MissingStateFile_IsDisarmedButUnreadableStateFileFailsClosed()
    {
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Disarmed);
        File.WriteAllText(_stateFilePath, "{\"State\":\"Armed\"}");
        using FileStream locked = File.Open(_stateFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Armed);
    }

    [TestMethod]
    public void AdvancedKillSwitch_StartupWithMissingFilters_RebuildsProtectionImmediately()
    {
        ApplyMode(KillSwitchModeIpcEntity.Hard);
        CreateKillSwitch().Start();
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    public void ArmedStandardState_StartupWithMissingSettingsAndFilters_RestoresProtection()
    {
        _settingsFileStorage.Get().Returns((MainSettingsIpcEntity?)null);
        _stateStorage.Save(StandardKillSwitchState.Armed);
        _serviceSettings.KillSwitchMode.Should().Be(KillSwitchMode.Soft);
        CreateKillSwitch().Start();
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    [TestMethod]
    public void ServiceSettingsLoad_WhenSettingsMissingAndPermanentFiltersExist_InfersSoftIfArmedElseHard()
    {
        _settingsFileStorage.Get().Returns((MainSettingsIpcEntity?)null);
        _ipFilter.Permanent.CreateLayerFilter(new DisplayData("Persistent", ""), ProtonVPN.NetworkFilter.Action.SoftBlock, Layer.AppAuthConnectV4, 1, persistent: true);

        _stateStorage.Save(StandardKillSwitchState.Armed);
        new ServiceSettings(_settingsFileStorage, _ipFilter, _stateStorage).KillSwitchMode.Should().Be(KillSwitchMode.Soft);

        _stateStorage.Save(StandardKillSwitchState.Disarmed);
        new ServiceSettings(_settingsFileStorage, _ipFilter, _stateStorage).KillSwitchMode.Should().Be(KillSwitchMode.Hard);
    }

    [TestMethod]
    public void UserExplicitlyDisablesKillSwitch_ReleasesWhenDisconnected_AndDowngradesToDynamicWhenConnected()
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        // Armed while disconnected -> disable KS releases protection
        killSwitch.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        killSwitch.OnVpnDisconnected(new VpnState(VpnStatus.Disconnected, VpnError.Unknown, VpnProtocol.WireGuardUdp, DisconnectionIntent.Unexpected));
        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();

        ApplyMode(KillSwitchModeIpcEntity.Off);
        killSwitch.OnServiceSettingsChanged(CreateSettings(KillSwitchModeIpcEntity.Off));
        killSwitch.IsStandardKillSwitchArmed.Should().BeFalse();
        _firewall.LeakProtectionEnabled.Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0);

        // Armed while connected -> switch Soft -> Off downgrades cleanly to dynamic filters
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        killSwitch.OnServiceSettingsChanged(CreateSettings(KillSwitchModeIpcEntity.Soft));
        killSwitch.OnVpnConnected(new VpnState(VpnStatus.Connected, VpnError.None, "10.2.0.2", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();

        ApplyMode(KillSwitchModeIpcEntity.Off);
        killSwitch.OnServiceSettingsChanged(CreateSettings(KillSwitchModeIpcEntity.Off));
        _firewall.LeakProtectionEnabled.Should().BeTrue();
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0);
        _ipFilter.Dynamic.GetFilterCount().Should().BeGreaterThan(0);
    }

    [TestMethod]
    public async Task StateMachineAndSideEffects_WhenAlreadyDisconnectedWithArmedStandardKs_AllowsUserRequestedDisconnectToRelease()
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        // Arm Standard Kill Switch then drop unexpectedly
        killSwitch.OnVpnConnecting(new VpnState(VpnStatus.Connecting, VpnError.None, "", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));

        ISplitTunnel splitTunnel = Substitute.For<ISplitTunnel>();
        IIPv6Manager ipv6Manager = Substitute.For<IIPv6Manager>();
        IPortMappingProtocolClient pmp = Substitute.For<IPortMappingProtocolClient>();
        PortForwardingForAppsRouteShim routeShim = CreateRouteShim(pmp);

        VpnStateSideEffects sideEffects = new(_logger, killSwitch, splitTunnel, ipv6Manager, pmp, routeShim, _serviceSettings);

        // First Disconnected (Unexpected) retains protection
        await sideEffects.ApplyAsync(
            new VpnState(VpnStatus.Disconnected, VpnError.Unknown, VpnProtocol.WireGuardUdp, DisconnectionIntent.Unexpected),
            State.Disconnected);
        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();

        // Subsequent UserRequested Disconnect while ALREADY in State.Disconnected MUST NOT be deduplicated/ignored
        await sideEffects.ApplyAsync(
            new VpnState(VpnStatus.Disconnected, VpnError.None, VpnProtocol.WireGuardUdp, DisconnectionIntent.UserRequested),
            State.Disconnected);

        killSwitch.IsStandardKillSwitchArmed.Should().BeFalse();
        _firewall.LeakProtectionEnabled.Should().BeFalse();
        _ipFilter.Permanent.GetFilterCount().Should().Be(0);
    }

    [TestMethod]
    public async Task MaintenanceShutdown_WithSplitTunnelPermit_UpgradesToFullPersistentBlockBeforeTunnelDisconnect()
    {
        MainSettingsIpcEntity permitSettings = CreateSettings(KillSwitchModeIpcEntity.Soft, SplitTunnelModeIpcEntity.Permit);
        _settingsFileStorage.Get().Returns(permitSettings);
        _serviceSettings.Apply(permitSettings);

        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        // Connected in SplitTunnel Permit mode -> DnsLeakOnly = true
        VpnState connected = new(VpnStatus.Connected, VpnError.None, "10.2.0.2", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp);
        killSwitch.OnVpnConnected(connected);
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();

        ISplitTunnel splitTunnel = Substitute.For<ISplitTunnel>();
        IIPv6Manager ipv6Manager = Substitute.For<IIPv6Manager>();
        IPortMappingProtocolClient pmp = Substitute.For<IPortMappingProtocolClient>();
        PortForwardingForAppsRouteShim routeShim = CreateRouteShim(pmp);
        VpnStateSideEffects sideEffects = new(_logger, killSwitch, splitTunnel, ipv6Manager, pmp, routeShim, _serviceSettings);

        ITunnelOrchestrator tunnelOrchestrator = Substitute.For<ITunnelOrchestrator>();
        bool wasPersistentBlockVerifiedBeforeTunnelStopped = false;
        tunnelOrchestrator.DisconnectAsync().Returns(_ =>
        {
            wasPersistentBlockVerifiedBeforeTunnelStopped = _firewall.VerifyPersistentLeakProtectionActive();
            return Task.CompletedTask;
        });

        VpnConnectionStateMachine sm = new(
            _logger,
            Substitute.For<ILocalAgent>(),
            Substitute.For<ILocalAgentTlsCredentialsCache>(),
            Substitute.For<ILocalAgentEventReceiver>(),
            Substitute.For<IVpnEndpointCandidates>(),
            Substitute.For<IConnectionProbe>(),
            tunnelOrchestrator,
            sideEffects);

        MaintenanceShutdownResult result = await sm.PrepareMaintenanceShutdownAsync("fastpatch", CancellationToken.None);

        wasPersistentBlockVerifiedBeforeTunnelStopped.Should().BeTrue(
            "full persistent block must be active BEFORE tunnel teardown begins");
        result.IsPersistentProtectionVerified.Should().BeTrue();
        result.KillSwitchMode.Should().Be(KillSwitchMode.Soft);
        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
    }

    [TestMethod]
    public async Task ServiceStop_AfterUserDisconnect_DoesNotRearmStandardKillSwitch()
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();
        killSwitch.OnVpnConnected(new VpnState(VpnStatus.Connected, VpnError.None,
            "10.2.0.2", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();

        IPortMappingProtocolClient pmp = Substitute.For<IPortMappingProtocolClient>();
        IIPv6Manager ipv6Manager = Substitute.For<IIPv6Manager>();
        VpnStateSideEffects sideEffects = new(_logger, killSwitch, Substitute.For<ISplitTunnel>(),
            ipv6Manager, pmp, CreateRouteShim(pmp), _serviceSettings);

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ipv6Manager.OnVpnStatusChangedAsync(VpnStatus.Disconnected).Returns(_ =>
        {
            entered.TrySetResult();
            return release.Task;
        });
        ITunnelOrchestrator tunnelOrchestrator = Substitute.For<ITunnelOrchestrator>();

        IVpnEndpointCandidates candidates = Substitute.For<IVpnEndpointCandidates>();
        VpnConnectionStateMachine sm = new(_logger, Substitute.For<ILocalAgent>(),
            Substitute.For<ILocalAgentTlsCredentialsCache>(), Substitute.For<ILocalAgentEventReceiver>(),
            candidates, Substitute.For<IConnectionProbe>(), tunnelOrchestrator, sideEffects);

        sm.Disconnect(VpnError.None, DisconnectionIntent.UserRequested);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The awaited IPv6 transition callback is a supervisor checkpoint, unlike background tunnel teardown.
            sm.Connect([], new VpnConfig(new VpnConfigParameters { PreferredProtocols = [VpnProtocol.WireGuardUdp] }), default);
            sm.Reconnect();
            Task stopping = sm.DisconnectAsync(DisconnectionIntent.Unexpected);
            stopping.IsCompleted.Should().BeFalse("service stop must wait for the pending transition");
            release.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            candidates.DidNotReceive().Set(Arg.Any<System.Collections.Generic.IReadOnlyList<VpnHost>>());
            killSwitch.IsStandardKillSwitchArmed.Should().BeFalse();
            _stateStorage.Load().Should().Be(StandardKillSwitchState.Disarmed);
            _ipFilter.Permanent.GetFilterCount().Should().Be(0);
            _firewall.LeakProtectionEnabled.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    public async Task SystemShutdown_DisconnectAsyncUnexpected_UpgradesSplitTunnelPermitBeforeTunnelStopsAndRetainsProtection()
    {
        MainSettingsIpcEntity permitSettings = CreateSettings(KillSwitchModeIpcEntity.Soft, SplitTunnelModeIpcEntity.Permit);
        _settingsFileStorage.Get().Returns(permitSettings);
        _serviceSettings.Apply(permitSettings);

        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        VpnState connected = new(VpnStatus.Connected, VpnError.None, "10.2.0.2", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp);
        killSwitch.OnVpnConnected(connected);
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeFalse();

        ISplitTunnel splitTunnel = Substitute.For<ISplitTunnel>();
        IIPv6Manager ipv6Manager = Substitute.For<IIPv6Manager>();
        IPortMappingProtocolClient pmp = Substitute.For<IPortMappingProtocolClient>();
        PortForwardingForAppsRouteShim routeShim = CreateRouteShim(pmp);
        VpnStateSideEffects sideEffects = new(_logger, killSwitch, splitTunnel, ipv6Manager, pmp, routeShim, _serviceSettings);

        ITunnelOrchestrator tunnelOrchestrator = Substitute.For<ITunnelOrchestrator>();
        bool wasPersistentBlockVerifiedBeforeTunnelStopped = false;
        tunnelOrchestrator.DisconnectAsync().Returns(_ =>
        {
            wasPersistentBlockVerifiedBeforeTunnelStopped = _firewall.VerifyPersistentLeakProtectionActive();
            return Task.CompletedTask;
        });

        VpnConnectionStateMachine sm = new(
            _logger,
            Substitute.For<ILocalAgent>(),
            Substitute.For<ILocalAgentTlsCredentialsCache>(),
            Substitute.For<ILocalAgentEventReceiver>(),
            Substitute.For<IVpnEndpointCandidates>(),
            Substitute.For<IConnectionProbe>(),
            tunnelOrchestrator,
            sideEffects);

        await sm.DisconnectAsync(DisconnectionIntent.Unexpected);

        wasPersistentBlockVerifiedBeforeTunnelStopped.Should().BeTrue(
            "system shutdown must install full persistent block before tearing down tunnel");
        killSwitch.IsStandardKillSwitchArmed.Should().BeTrue();
        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
        _stateStorage.Load().Should().Be(StandardKillSwitchState.Armed);
    }

    [TestMethod]
    public async Task MaintenanceShutdown_WhenRequiredProtectionCannotBeVerified_DoesNotStopTunnel()
    {
        IVpnStateSideEffects sideEffects = Substitute.For<IVpnStateSideEffects>();
        sideEffects.KillSwitchMode.Returns(KillSwitchMode.Soft);
        sideEffects.IsKillSwitchArmed.Returns(true);
        sideEffects.PrepareForShutdown(Arg.Any<VpnState>(), DisconnectionIntent.Maintenance).Returns(true);
        sideEffects.VerifyPersistentProtectionActive().Returns(false);

        ITunnelOrchestrator tunnelOrchestrator = Substitute.For<ITunnelOrchestrator>();
        VpnConnectionStateMachine sm = new(
            _logger,
            Substitute.For<ILocalAgent>(),
            Substitute.For<ILocalAgentTlsCredentialsCache>(),
            Substitute.For<ILocalAgentEventReceiver>(),
            Substitute.For<IVpnEndpointCandidates>(),
            Substitute.For<IConnectionProbe>(),
            tunnelOrchestrator,
            sideEffects);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        Func<Task> act = async () => await sm.PrepareMaintenanceShutdownAsync("fastpatch", cts.Token);
        await act.Should().ThrowAsync<InvalidOperationException>();
        await tunnelOrchestrator.DidNotReceive().DisconnectAsync();
    }

    [TestMethod]
    public async Task MaintenanceShutdown_CancelledDuringPreparation_DoesNotStopTunnel()
    {
        using CancellationTokenSource cts = new();
        IVpnStateSideEffects sideEffects = Substitute.For<IVpnStateSideEffects>();
        sideEffects.KillSwitchMode.Returns(KillSwitchMode.Soft);
        sideEffects.IsKillSwitchArmed.Returns(true);
        sideEffects.PrepareForShutdown(Arg.Any<VpnState>(), DisconnectionIntent.Maintenance).Returns(_ =>
        {
            cts.Cancel();
            return true;
        });
        sideEffects.VerifyPersistentProtectionActive().Returns(true);
        ITunnelOrchestrator tunnelOrchestrator = Substitute.For<ITunnelOrchestrator>();
        VpnConnectionStateMachine sm = new(
            _logger,
            Substitute.For<ILocalAgent>(),
            Substitute.For<ILocalAgentTlsCredentialsCache>(),
            Substitute.For<ILocalAgentEventReceiver>(),
            Substitute.For<IVpnEndpointCandidates>(),
            Substitute.For<IConnectionProbe>(),
            tunnelOrchestrator,
            sideEffects);

        Func<Task> act = async () => await sm.PrepareMaintenanceShutdownAsync("fastpatch", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        // A subsequent serialized request acts as a barrier for the cancelled message.
        sideEffects.PrepareForShutdown(Arg.Any<VpnState>(), DisconnectionIntent.Maintenance).Returns(false);
        using CancellationTokenSource barrier = new(TimeSpan.FromSeconds(5));
        Func<Task> next = async () => await sm.PrepareMaintenanceShutdownAsync("barrier", barrier.Token);
        await next.Should().ThrowAsync<InvalidOperationException>();
        await tunnelOrchestrator.DidNotReceive().DisconnectAsync();
    }

    [TestMethod]
    public async Task MaintenanceShutdown_WhenStandardKillSwitchDisarmed_DoesNotArmProtection()
    {
        ApplyMode(KillSwitchModeIpcEntity.Soft);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        ISplitTunnel splitTunnel = Substitute.For<ISplitTunnel>();
        IIPv6Manager ipv6Manager = Substitute.For<IIPv6Manager>();
        IPortMappingProtocolClient pmp = Substitute.For<IPortMappingProtocolClient>();
        PortForwardingForAppsRouteShim routeShim = CreateRouteShim(pmp);
        VpnStateSideEffects sideEffects = new(_logger, killSwitch, splitTunnel, ipv6Manager, pmp, routeShim, _serviceSettings);

        VpnConnectionStateMachine sm = new(
            _logger,
            Substitute.For<ILocalAgent>(),
            Substitute.For<ILocalAgentTlsCredentialsCache>(),
            Substitute.For<ILocalAgentEventReceiver>(),
            Substitute.For<IVpnEndpointCandidates>(),
            Substitute.For<IConnectionProbe>(),
            Substitute.For<ITunnelOrchestrator>(),
            sideEffects);

        MaintenanceShutdownResult result = await sm.PrepareMaintenanceShutdownAsync("fastpatch", CancellationToken.None);

        result.WasConnectionActive.Should().BeFalse();
        result.WasKillSwitchArmed.Should().BeFalse();
        result.IsPersistentProtectionVerified.Should().BeFalse();
        killSwitch.IsStandardKillSwitchArmed.Should().BeFalse();
        _firewall.LeakProtectionEnabled.Should().BeFalse();
    }

    [TestMethod]
    public async Task ClientControllerSender_NeverClaimsNetworkBlockedWhenKillSwitchVerificationFails()
    {
        IKillSwitch killSwitch = Substitute.For<IKillSwitch>();
        VpnState disconnected = new(VpnStatus.Disconnected, VpnError.Unknown, VpnProtocol.WireGuardUdp, DisconnectionIntent.Unexpected);
        killSwitch.GetExpectedLeakProtectionStatus(Arg.Any<VpnState>()).Returns(true);
        killSwitch.IsLeakProtectionActive(Arg.Any<VpnState>()).Returns(false);

        IEntityMapper mapper = Substitute.For<IEntityMapper>();
        mapper.Map<VpnStatus, VpnStatusIpcEntity>(VpnStatus.Disconnected).Returns(VpnStatusIpcEntity.Disconnected);
        mapper.Map<VpnError, VpnErrorTypeIpcEntity>(VpnError.Unknown).Returns(VpnErrorTypeIpcEntity.Unknown);
        mapper.Map<DisconnectionIntent, DisconnectionIntentIpcEntity>(DisconnectionIntent.Unexpected).Returns(DisconnectionIntentIpcEntity.Unexpected);

        IVpnConnectionStateMachine sm = Substitute.For<IVpnConnectionStateMachine>();
        Func<VpnState, Task>? onStateChanged = null;
        sm.When(x => x.SubscribeToStateChanged(Arg.Any<Func<VpnState, Task>>()))
            .Do(ci => onStateChanged = ci.Arg<Func<VpnState, Task>>());

        ClientControllerSender sender = new(
            killSwitch,
            _logger,
            mapper,
            Substitute.For<ILocalAgent>(),
            Substitute.For<ILocalAgentEventReceiver>(),
            sm,
            Substitute.For<IPortMappingProtocolClient>());

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        await onStateChanged!(disconnected);

        VpnStateIpcEntity? received = null;
        await foreach (VpnStateIpcEntity entity in sender.StreamVpnStateChangeAsync(cts.Token))
        {
            received = entity;
            break;
        }

        received.Should().NotBeNull();
        received!.NetworkBlocked.Should().BeFalse("must never report NetworkBlocked=true when live firewall verification returns false");
        received.DisconnectionIntent.Should().Be(DisconnectionIntentIpcEntity.Unexpected);
    }

    [TestMethod]
    public void AdvancedKillSwitch_SemanticsUnchanged_RemainsActiveOnUserRequestedDisconnect()
    {
        ApplyMode(KillSwitchModeIpcEntity.Hard);
        Service.KillSwitch.KillSwitch killSwitch = CreateKillSwitch();
        killSwitch.Start();

        killSwitch.OnVpnConnected(new VpnState(VpnStatus.Connected, VpnError.None, "10.2.0.2", "198.51.100.10", 51820, VpnProtocol.WireGuardUdp));
        killSwitch.OnVpnDisconnected(new VpnState(VpnStatus.Disconnected, VpnError.None, VpnProtocol.WireGuardUdp, DisconnectionIntent.UserRequested));

        _firewall.VerifyPersistentLeakProtectionActive().Should().BeTrue();
    }

    private PortForwardingForAppsRouteShim CreateRouteShim(IPortMappingProtocolClient pmp) =>
        new(_logger, _serviceSettings, pmp, Substitute.For<IPortForwardingRouteOperations>());

    private Service.KillSwitch.KillSwitch CreateKillSwitch() =>
        new(_firewall, _serviceSettings, _networkInterfaceProvider, _stateStorage, _logger);

    private void ApplyMode(KillSwitchModeIpcEntity mode)
    {
        MainSettingsIpcEntity settings = CreateSettings(mode);
        _settingsFileStorage.Get().Returns(settings);
        _serviceSettings.Apply(settings);
    }

    private static MainSettingsIpcEntity CreateSettings(
        KillSwitchModeIpcEntity mode,
        SplitTunnelModeIpcEntity splitTunnelMode = SplitTunnelModeIpcEntity.Disabled)
    {
        return new MainSettingsIpcEntity
        {
            KillSwitchMode = mode,
            SplitTunnel = new SplitTunnelSettingsIpcEntity
            {
                Mode = splitTunnelMode,
                AppPaths = [],
                Ips = [],
            },
            IsLocalAreaNetworkAccessEnabled = true,
            DnsBlockMode = DnsBlockModeIpcEntity.Nrpt,
        };
    }

    private static Service.Firewall.Firewall CreateRealFirewall(IIpFilter ipFilter)
    {
        IStaticConfiguration staticConfig = Substitute.For<IStaticConfiguration>();
        IOpenVpnConfigurations openVpnConfig = Substitute.For<IOpenVpnConfigurations>();
        IWireGuardConfigurations wireGuardConfig = Substitute.For<IWireGuardConfigurations>();
        openVpnConfig.ExePath.Returns(@"C:\Program Files\Proton\VPN\openvpn.exe");
        wireGuardConfig.ServicePath.Returns(@"C:\Program Files\Proton\VPN\ProtonVPN.WireGuardService.exe");
        staticConfig.ClientExePath.Returns(@"C:\Program Files\Proton\VPN\ProtonVPN.Client.exe");
        staticConfig.ServiceExePath.Returns(@"C:\Program Files\Proton\VPN\ProtonVPNService.exe");
        staticConfig.OpenVpn.Returns(openVpnConfig);
        staticConfig.WireGuard.Returns(wireGuardConfig);

        INrptWrapper nrptWrapper = Substitute.For<INrptWrapper>();
        nrptWrapper.CreateRule().Returns(true);

        return new Service.Firewall.Firewall(
            Substitute.For<ILogger>(),
            Substitute.For<ICalloutDriver>(),
            staticConfig,
            new IpLayer(),
            ipFilter,
            nrptWrapper);
    }
}
