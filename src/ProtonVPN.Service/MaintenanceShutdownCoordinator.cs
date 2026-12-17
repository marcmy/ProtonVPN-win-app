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
using System.Threading;
using System.Threading.Tasks;
using ProtonVPN.Service.StateMachine;

namespace ProtonVPN.Service;

public interface IMaintenanceShutdownCoordinator
{
    bool IsMaintenanceShutdownRequested { get; }
    MaintenanceShutdownResult? GetPreparedResult();
    IDisposable? TryBeginOperation();
    Task<MaintenanceShutdownResult> PrepareAsync(
        Func<CancellationToken, Task<MaintenanceShutdownResult>> prepare, CancellationToken cancellationToken);
    void CancelMaintenance();
}

internal sealed class MaintenanceShutdownCoordinator : IMaintenanceShutdownCoordinator
{
    private readonly object _sync = new();
    private int _activeOperations;
    private CancellationTokenSource? _preparation;
    private bool _cancelRequested;
    private MaintenanceShutdownResult? _preparedResult;
    private volatile bool _isMaintenanceShutdownRequested;

    public bool IsMaintenanceShutdownRequested => _isMaintenanceShutdownRequested;

    public MaintenanceShutdownResult? GetPreparedResult()
    {
        lock (_sync)
            return _isMaintenanceShutdownRequested ? _preparedResult : null;
    }

    public IDisposable? TryBeginOperation()
    {
        lock (_sync)
        {
            if (_preparation is not null || _isMaintenanceShutdownRequested)
                return null;

            _activeOperations++;
            return new Operation(this);
        }
    }

    public async Task<MaintenanceShutdownResult> PrepareAsync(
        Func<CancellationToken, Task<MaintenanceShutdownResult>> prepare, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancellationTokenSource preparation;
        lock (_sync)
        {
            if (_activeOperations != 0 || _preparation is not null || _isMaintenanceShutdownRequested)
                throw new InvalidOperationException("VPN service is busy or maintenance is already pending.");

            preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _preparation = preparation;
            _cancelRequested = false;
        }

        try
        {
            MaintenanceShutdownResult result = await prepare(preparation.Token).ConfigureAwait(false);
            lock (_sync)
            {
                if (_cancelRequested)
                    throw new OperationCanceledException("Maintenance reservation was cancelled.", preparation.Token);
                preparation.Token.ThrowIfCancellationRequested();
                _preparedResult = result;
                _isMaintenanceShutdownRequested = true;
            }
            return result;
        }
        finally
        {
            lock (_sync)
            {
                _preparation = null;
            }
            preparation.Dispose();
        }
    }

    public void CancelMaintenance()
    {
        CancellationTokenSource? preparation;
        lock (_sync)
        {
            _isMaintenanceShutdownRequested = false;
            _preparedResult = null;
            _cancelRequested = true;
            preparation = _preparation;
        }
        // Cancellation must not remove WFP filters or modify user settings.
        try { preparation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private sealed class Operation(MaintenanceShutdownCoordinator owner) : IDisposable
    {
        private MaintenanceShutdownCoordinator? _owner = owner;

        public void Dispose()
        {
            MaintenanceShutdownCoordinator? current = Interlocked.Exchange(ref _owner, null);
            if (current is null) return;
            lock (current._sync)
            {
                current._activeOperations--;
            }
        }
    }
}
