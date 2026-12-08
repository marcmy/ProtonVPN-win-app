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

using ProtonVPN.Client.EventMessaging.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Enums;
using ProtonVPN.Client.Logic.Connection.Contracts.GuestHole;
using ProtonVPN.Client.Logic.Connection.Contracts.Messages;
using ProtonVPN.Common.Core.Extensions;
using ProtonVPN.Common.Legacy.Abstract;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.GuestHoleLogs;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;

namespace ProtonVPN.Client.Logic.Connection.GuestHole;

public class GuestHoleManager : IGuestHoleManager,
    IEventMessageReceiver<ConnectionStatusChangedMessage>,
    IEventMessageReceiver<VpnStateIpcEntity>
{
    private const int CONNECTED_FUNC_DELAY_IN_MS = 1000;

    private static readonly TimeSpan _semaphoreTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger;
    private readonly IEventMessageSender _eventMessageSender;
    private readonly IGuestHoleConnector _guestHoleConnector;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly object _disconnectSync = new();

    private bool _isActive;
    private bool _wasConnected;
    private Func<Task<Result>>? _onConnectedFunc;
    private TaskCompletionSource<Result?>? _tcs;
    private TaskCompletionSource<bool>? _disconnectCompletionSource;
    private ConnectionStatus _lastVpnStatus = ConnectionStatus.Disconnected;

    public bool IsActive
    {
        get
        {
            lock (_disconnectSync)
            {
                return _isActive;
            }
        }
    }

    public GuestHoleManager(
        ILogger logger,
        IEventMessageSender eventMessageSender,
        IGuestHoleConnector guestHoleConnector)
    {
        _logger = logger;
        _eventMessageSender = eventMessageSender;
        _guestHoleConnector = guestHoleConnector;
    }

    public async Task<T?> ExecuteAsync<T>(Func<Task<Result>> onConnectedFunc, CancellationToken cancellationToken) where T : Result
    {
        if (!await _semaphore.WaitAsync(_semaphoreTimeout, cancellationToken))
        {
            _logger.Warn<GuestHoleLog>("Guest hole is already in use. Timed out waiting for access.");
            return null;
        }

        try
        {
            // Run continuations asynchronously so TrySetResult completes the Task first, and the code awaiting it in
            // ExecuteAsync resumes later instead of immediately inside Receive/HandleDisconnection.
            // Keep a local reference: a status change can complete and clear _tcs on another thread while
            // ConnectToGuestHoleAsync is still running.
            TaskCompletionSource<Result?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_disconnectSync)
            {
                _onConnectedFunc = onConnectedFunc;
                _tcs = tcs;
            }

            SetStatus(true);

            try
            {
                await _guestHoleConnector.ConnectToGuestHoleAsync();

                Result? result = await tcs.Task.WaitAsync(cancellationToken);
                if (result is null)
                {
                    await DisconnectAsync();
                }

                return (T?)result;
            }
            catch (GuestHoleException e)
            {
                _logger.Warn<GuestHoleLog>("Failed to connect to guest hole.", e);

                HandleDisconnection();
                return null;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                _logger.Info<GuestHoleLog>("Guest hole connection was cancelled.");

                await DisconnectAsync();

                throw;
            }
        }
        finally
        {
            await WaitForPendingDisconnectAsync();
            _semaphore.Release();
        }
    }

    private async Task WaitForPendingDisconnectAsync()
    {
        TaskCompletionSource<bool>? disconnectCompletionSource;
        lock (_disconnectSync)
        {
            disconnectCompletionSource = _disconnectCompletionSource;
        }

        if (disconnectCompletionSource is null)
        {
            return;
        }

        try
        {
            await disconnectCompletionSource.Task.WaitAsync(_semaphoreTimeout);
        }
        catch (TimeoutException)
        {
            lock (_disconnectSync)
            {
                if (ReferenceEquals(_disconnectCompletionSource, disconnectCompletionSource))
                {
                    _disconnectCompletionSource = null;
                }
            }

            _logger.Warn<GuestHoleLog>("Timed out waiting for Guest Hole to report the Disconnected state after disconnect was requested.");
        }
    }

    private void SetStatus(bool isActive)
    {
        lock (_disconnectSync)
        {
            _isActive = isActive;
        }

        _eventMessageSender.Send(new GuestHoleStatusChangedMessage(isActive));
    }

    public void Receive(ConnectionStatusChangedMessage message)
    {
        HandleConnectionStatusChangedAsync(message).FireAndForget();
    }

    public void Receive(VpnStateIpcEntity message)
    {
        if (message.Status != VpnStatusIpcEntity.Disconnected)
        {
            return;
        }

        bool shouldHandleDisconnection;
        lock (_disconnectSync)
        {
            // Guest Hole startup first tears down the ordinary VPN with
            // NoneKeepEnabledKillSwitch. That raw Disconnected state must not be
            // mistaken for Guest Hole teardown. Once Guest Hole has actually
            // connected, or once this manager has requested its own disconnect,
            // the raw service state is authoritative even though the normal
            // VpnStateIpcEntityHandler filters it from the connection-status stream.
            shouldHandleDisconnection = _isActive &&
                (_wasConnected || _disconnectCompletionSource is not null);
        }

        if (shouldHandleDisconnection)
        {
            HandleDisconnection();
        }
    }

    private async Task HandleConnectionStatusChangedAsync(ConnectionStatusChangedMessage message)
    {
        // Status messages can arrive on different threads. Check and record the status atomically so the same
        // transition is never handled twice, and capture the action so a concurrent completion can't clear it
        // while it's about to run.
        Func<Task<Result>>? onConnectedFunc = null;
        lock (_disconnectSync)
        {
            if (!_isActive || _lastVpnStatus == message.ConnectionStatus)
            {
                return;
            }

            _lastVpnStatus = message.ConnectionStatus;

            if (message.ConnectionStatus == ConnectionStatus.Connected && _tcs is not null)
            {
                onConnectedFunc = _onConnectedFunc;
                if (onConnectedFunc is not null)
                {
                    _wasConnected = true;
                }
            }
        }

        switch (message.ConnectionStatus)
        {
            case ConnectionStatus.Connected when onConnectedFunc is not null:
                _logger.Info<GuestHoleLog>("Connected to guest hole");

                Result? result;
                try
                {
                    await Task.Delay(CONNECTED_FUNC_DELAY_IN_MS);
                    result = await onConnectedFunc();
                }
                catch (Exception e)
                {
                    _logger.Error<GuestHoleLog>("Failed to execute action inside guest hole", e);
                    result = null;
                }

                SetTaskCompletionSourceResult(result);
                break;
            case ConnectionStatus.Disconnected:
                HandleDisconnection();
                break;
        }
    }

    private void HandleDisconnection()
    {
        bool wasConnected;
        lock (_disconnectSync)
        {
            if (!_isActive)
            {
                return;
            }

            _isActive = false;
            wasConnected = _wasConnected;
        }

        if (!wasConnected)
        {
            SetTaskCompletionSourceResult(null);
        }

        _eventMessageSender.Send(new GuestHoleStatusChangedMessage(false));
        CompletePendingDisconnect();
        _logger.Info<GuestHoleLog>("Disconnected from guest hole.");
    }

    private void CompletePendingDisconnect()
    {
        TaskCompletionSource<bool>? disconnectCompletionSource;
        lock (_disconnectSync)
        {
            disconnectCompletionSource = _disconnectCompletionSource;
            _disconnectCompletionSource = null;
        }

        disconnectCompletionSource?.TrySetResult(true);
    }

    private void SetTaskCompletionSourceResult(Result? result)
    {
        // Called from both the connected path and HandleDisconnection, which can run on different threads.
        // Take ownership of the completion source under the lock so only one caller completes it.
        TaskCompletionSource<Result?>? tcs;
        lock (_disconnectSync)
        {
            tcs = _tcs;
            if (tcs is null)
            {
                return;
            }

            _tcs = null;
            _onConnectedFunc = null;
            _wasConnected = false;
        }

        tcs.TrySetResult(result);
    }

    public async Task DisconnectAsync()
    {
        lock (_disconnectSync)
        {
            if (_isActive)
            {
                _disconnectCompletionSource ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        await _guestHoleConnector.DisconnectFromGuestHoleAsync();
    }
}
