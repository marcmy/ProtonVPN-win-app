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

using Microsoft.UI.Xaml.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using ProtonVPN.Client.Common.Dispatching;
using ProtonVPN.Client.Common.Models;
using ProtonVPN.Client.Contracts.Services.Browsing;
using ProtonVPN.Client.Core.Services.Activation;
using ProtonVPN.Client.Localization.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Client.Services.Lifecycle;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Client.Settings.Contracts.Enums;
using ProtonVPN.Common.Core.Networking;
using ProtonVPN.Configurations.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.OperatingSystems.Processes.Contracts;
using ProtonVPN.StatisticalEvents.Contracts.Dimensions;

namespace ProtonVPN.Integration.Tests.Services;

[TestClass]
public class AppExitInvokerTest
{
    private IConnectionManager _connectionManager = null!;
    private ISettings _settings = null!;
    private IMainWindowActivator _mainWindowActivator = null!;
    private IMainWindowOverlayActivator _overlayActivator = null!;
    private ILocalizationProvider _localizer = null!;
    private IUIThreadDispatcher _dispatcher = null!;
    private AppExitInvoker _sut = null!;

    [TestInitialize]
    public void Setup()
    {
        _connectionManager = Substitute.For<IConnectionManager>();
        _settings = Substitute.For<ISettings>();
        _mainWindowActivator = Substitute.For<IMainWindowActivator>();
        _overlayActivator = Substitute.For<IMainWindowOverlayActivator>();
        _localizer = Substitute.For<ILocalizationProvider>();
        _dispatcher = Substitute.For<IUIThreadDispatcher>();

        _dispatcher.TryEnqueueAsync(Arg.Any<Func<Task>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(async ci =>
            {
                await ci.Arg<Func<Task>>()();
                return true;
            });

        _overlayActivator.ShowLoadingMessageAsync(Arg.Any<MessageDialogParameters>(), Arg.Any<Task>())
            .Returns(async ci =>
            {
                await ci.Arg<Task>();
                return ContentDialogResult.None;
            });

        _sut = new AppExitInvoker(
            Substitute.For<ILogger>(),
            Substitute.For<IConfiguration>(),
            Substitute.For<ICommandLineCaller>(),
            _localizer,
            _connectionManager,
            _settings,
            _mainWindowActivator,
            Substitute.For<IUrlsBrowser>(),
            _overlayActivator,
            _dispatcher);
    }

    [TestMethod]
    public async Task ExitWithConfirmationAsync_WhenDisconnectedWithArmedStandardKillSwitch_ReleasesProtectionWithUserRequestedIntent()
    {
        _connectionManager.IsDisconnected.Returns(true);
        _connectionManager.IsNetworkBlocked.Returns(true);
        _settings.IsKillSwitchEnabled.Returns(true);
        _settings.KillSwitchMode.Returns(KillSwitchMode.Standard);
        _connectionManager.DisconnectAsync(VpnTriggerDimension.Exit, DisconnectionIntent.UserRequested)
            .Returns(Task.CompletedTask);

        await _sut.ExitWithConfirmationAsync();

        await _connectionManager.Received(1).DisconnectAsync(VpnTriggerDimension.Exit, DisconnectionIntent.UserRequested);
        _mainWindowActivator.Received(1).Exit();
    }

    [TestMethod]
    public async Task MaintenanceExitAsync_SkipsDisconnectAndMarksMaintenanceExit()
    {
        _connectionManager.IsDisconnected.Returns(false);
        _connectionManager.IsNetworkBlocked.Returns(true);
        _settings.IsKillSwitchEnabled.Returns(true);
        _settings.KillSwitchMode.Returns(KillSwitchMode.Standard);

        await _sut.MaintenanceExitAsync();

        await _connectionManager.DidNotReceive().DisconnectAsync(Arg.Any<VpnTriggerDimension>());
        await _connectionManager.DidNotReceive().DisconnectAsync(Arg.Any<VpnTriggerDimension>(), Arg.Any<DisconnectionIntent>());
        Received.InOrder(() =>
        {
            _mainWindowActivator.MarkMaintenanceExit();
            _mainWindowActivator.Exit();
        });
    }

    [TestMethod]
    public async Task ForceExitAsync_WhenConnected_UsesUnexpectedDisconnectionIntent()
    {
        _connectionManager.IsDisconnected.Returns(false);
        _connectionManager.DisconnectAsync(VpnTriggerDimension.Exit, DisconnectionIntent.Unexpected)
            .Returns(Task.CompletedTask);

        await _sut.ForceExitAsync();

        await _connectionManager.Received(1).DisconnectAsync(VpnTriggerDimension.Exit, DisconnectionIntent.Unexpected);
        await _connectionManager.DidNotReceive().DisconnectAsync(VpnTriggerDimension.Exit, DisconnectionIntent.UserRequested);
        _mainWindowActivator.Received(1).Exit();
    }
}
