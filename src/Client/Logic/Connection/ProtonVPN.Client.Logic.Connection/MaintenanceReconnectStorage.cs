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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProtonVPN.Client.Logic.Connection.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.Configurations.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.Logging.Contracts.Events.ConnectLogs;

namespace ProtonVPN.Client.Logic.Connection;

public class MaintenanceReconnectStorage : IMaintenanceReconnectStorage
{
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ILogger _logger;
    private readonly IStaticConfiguration _staticConfiguration;
    private readonly ISettings _settings;
    private readonly Func<DateTime> _utcNowProvider;
    private readonly TimeSpan? _maxAge;
    private readonly string _filePrefix;
    protected object FileLock { get; } = new();

    public MaintenanceReconnectStorage(
        ILogger logger,
        IStaticConfiguration staticConfiguration,
        ISettings settings)
        : this(logger, staticConfiguration, settings, () => DateTime.UtcNow, DefaultMaxAge)
    {
    }

    public MaintenanceReconnectStorage(
        ILogger logger,
        IStaticConfiguration staticConfiguration,
        ISettings settings,
        Func<DateTime> utcNowProvider,
        TimeSpan maxAge)
        : this(logger, staticConfiguration, settings, utcNowProvider, maxAge, "MaintenanceReconnect")
    {
    }

    protected MaintenanceReconnectStorage(ILogger logger, IStaticConfiguration staticConfiguration, ISettings settings,
        Func<DateTime> utcNowProvider, TimeSpan? maxAge, string filePrefix)
    {
        _logger = logger;
        _staticConfiguration = staticConfiguration;
        _settings = settings;
        _utcNowProvider = utcNowProvider;
        _maxAge = maxAge;
        _filePrefix = filePrefix;
    }

    public virtual void Save(MaintenanceReconnectState state)
    {
        lock (FileLock)
        {
            string? path = GetFilePath();
            if (string.IsNullOrEmpty(path))
            {
                throw new InvalidOperationException("Cannot persist maintenance reconnect state without a user-scoped storage path.");
            }

            string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                if (state.CreatedAtUtc == default)
                {
                    state.CreatedAtUtc = _utcNowProvider();
                }

                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state, _jsonOptions);
                using (FileStream stream = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, path, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.Error<ConnectLog>("Failed to save maintenance reconnect state.", ex);
                throw;
            }
            finally
            {
                DeleteFileQuietly(tempPath);
            }
        }
    }

    public virtual MaintenanceReconnectState? Load()
    {
        lock (FileLock)
        {
            string? path = GetFilePath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return null;
            }

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                MaintenanceReconnectState? state = JsonSerializer.Deserialize<MaintenanceReconnectState>(json, _jsonOptions);
                if (state is null)
                {
                    DeleteFileQuietly(path);
                    return null;
                }

                DateTime now = _utcNowProvider();
                if (state.CreatedAtUtc == default ||
                    (_maxAge.HasValue && (now - state.CreatedAtUtc > _maxAge.Value ||
                    state.CreatedAtUtc - now > TimeSpan.FromMinutes(5))))
                {
                    _logger.Info<ConnectLog>("Discarding expired maintenance reconnect state.");
                    DeleteFileQuietly(path);
                    return null;
                }

                return state;
            }
            catch (Exception ex)
            {
                _logger.Warn<ConnectLog>("Failed to read maintenance reconnect state; discarding corrupt file.", ex);
                DeleteFileQuietly(path);
                return null;
            }
        }
    }

    public virtual void Clear()
    {
        lock (FileLock)
        {
            string? path = GetFilePath();
            if (!string.IsNullOrEmpty(path))
            {
                DeleteFileQuietly(path);
            }
        }
    }

    protected string? GetFilePath()
    {
        string? userId = _settings.UserId;
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(_staticConfiguration.StorageFolder))
        {
            return null;
        }

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        string userHash = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
        return Path.Combine(_staticConfiguration.StorageFolder, $"{_filePrefix}.{userHash}.json");
    }

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
