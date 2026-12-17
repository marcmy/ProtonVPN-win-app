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

using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Configurations.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.ConnectLogs;

namespace ProtonVPN.Client.Logic.Connection;

// Separate from the short-lived installer maintenance reservation. A power outage may last days.
public sealed class InterruptedConnectionStorage : MaintenanceReconnectStorage, IInterruptedConnectionStorage
{
    private readonly ILogger _logger;
    private readonly ISettings _settings;

    public InterruptedConnectionStorage(ILogger logger, IStaticConfiguration staticConfiguration, ISettings settings)
        : base(logger, staticConfiguration, settings, () => DateTime.UtcNow, null, "InterruptedConnection")
    {
        _logger = logger;
        _settings = settings;
    }

    // A cancellation marker is independent of the record's delete/replace sharing mode.
    // Publish the new snapshot before removing the marker, never the other way around.
    public override void Save(MaintenanceReconnectState state)
    {
        lock (FileLock)
        {
            base.Save(state);
            File.Delete(GetFilePath() + ".cancelled");
        }
    }

    public override MaintenanceReconnectState? Load()
    {
        lock (FileLock)
        {
            string? path = GetFilePath();
            if (path is null) return null;

            try
            {
                File.GetAttributes(path + ".cancelled");
                return null;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex)
            {
                _logger.Warn<ConnectLog>("Cannot verify interrupted connection cancellation; skipping resume.", ex);
                return null;
            }

            return base.Load();
        }
    }

    public override void Clear()
    {
        lock (FileLock)
        {
            string? path = GetFilePath();
            if (path is null) return;

            // First try deleting the snapshot. If sharing or permissions prevent that,
            // write a separate durable cancellation marker that Load checks before the record.
            try
            {
                File.Delete(path);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception deleteError)
            {
                try
                {
                    using FileStream marker = new(path + ".cancelled", FileMode.OpenOrCreate,
                        FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
                    marker.WriteByte(1);
                    marker.Flush(flushToDisk: true);
                    _logger.Warn<ConnectLog>("Interrupted connection record could not be deleted; cancellation marker persisted.", deleteError);
                }
                catch (Exception markerError)
                {
                    // Never prevent an intentional VPN disconnect because storage failed.
                    // Disable future resumes as an independent fallback and surface the failure in logs.
                    _settings.IsResumeInterruptedConnectionEnabled = false;
                    _logger.Error<ConnectLog>("Could not invalidate interrupted connection state; disabled resume setting.",
                        new AggregateException(deleteError, markerError));
                }
            }
        }
    }
}
