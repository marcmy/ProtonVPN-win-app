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
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProtonVPN.Configurations.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.FirewallLogs;

namespace ProtonVPN.Service.KillSwitch;

public class KillSwitchStateStorage : IKillSwitchStateStorage
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ILogger _logger;
    private readonly string _filePath;
    private readonly object _fileLock = new();

    public KillSwitchStateStorage(ILogger logger, IStaticConfiguration staticConfiguration)
        : this(logger, staticConfiguration.KillSwitchStateFilePath)
    {
    }

    public KillSwitchStateStorage(ILogger logger, string filePath)
    {
        _logger = logger;
        _filePath = filePath;
    }

    public StandardKillSwitchState Load()
    {
        lock (_fileLock)
        {
            if (string.IsNullOrWhiteSpace(_filePath))
            {
                return StandardKillSwitchState.Armed;
            }

            try
            {
                string json = File.ReadAllText(_filePath, Encoding.UTF8);
                PersistedKillSwitchState? model = JsonSerializer.Deserialize<PersistedKillSwitchState>(json, _jsonOptions);
                if (model?.State is not StandardKillSwitchState state || !Enum.IsDefined(state))
                {
                    _logger.Error<FirewallLog>(
                        $"Kill switch state file '{_filePath}' contained invalid state data. Failing closed to Armed.");
                    return StandardKillSwitchState.Armed;
                }

                return state;
            }
            catch (FileNotFoundException)
            {
                return StandardKillSwitchState.Disarmed;
            }
            catch (DirectoryNotFoundException)
            {
                return StandardKillSwitchState.Disarmed;
            }
            catch (Exception ex)
            {
                _logger.Error<FirewallLog>(
                    $"Failed to read kill switch state file '{_filePath}'. Failing closed to Armed.", ex);
                return StandardKillSwitchState.Armed;
            }
        }
    }

    public void Save(StandardKillSwitchState state)
    {
        lock (_fileLock)
        {
            if (string.IsNullOrWhiteSpace(_filePath))
            {
                return;
            }

            try
            {
                string? directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
                PersistedKillSwitchState payload = new()
                {
                    State = state,
                    UpdatedAtUtc = DateTime.UtcNow,
                };
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, _jsonOptions);

                using (FileStream stream = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.Error<FirewallLog>($"Failed to persist kill switch state '{state}' to '{_filePath}'.", ex);
                throw;
            }
        }
    }

    private sealed class PersistedKillSwitchState
    {
        public StandardKillSwitchState? State { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }
}
