using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using MySqlConnector;

namespace HistoryManager.Infrastructure.MySql;

public sealed class MySqlDeviceRepository : IDeviceRepository
{
    private readonly IMySqlConnectionProvider _connectionProvider;

    public MySqlDeviceRepository(IMySqlConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider;
    }

    public async Task<Device?> GetAsync(string deviceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            """
            SELECT id, name, platform, collectors, schema_version, created_at, updated_at, last_seen_at, disabled_at
            FROM devices
            WHERE id = @id
            LIMIT 1
            """,
            conn);
        cmd.Parameters.AddWithValue("@id", deviceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MapDevice(reader) : null;
    }

    public async Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default)
    {
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            """
            SELECT id, name, platform, collectors, schema_version, created_at, updated_at, last_seen_at, disabled_at
            FROM devices
            ORDER BY created_at ASC
            """,
            conn);

        var list = new List<Device>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(MapDevice(reader));
        }
        return list;
    }

    public async Task UpsertAsync(Device device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        var platformStr = device.Platform == PlatformKind.MacOS ? "macos" : "windows";

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            """
            INSERT INTO devices (id, name, platform, collectors, schema_version, created_at, updated_at, last_seen_at, disabled_at)
            VALUES (@id, @name, @platform, @collectors, @schemaVersion, @createdAt, @updatedAt, @lastSeenAt, @disabledAt)
            ON DUPLICATE KEY UPDATE
                name = VALUES(name),
                updated_at = VALUES(updated_at),
                last_seen_at = COALESCE(VALUES(last_seen_at), last_seen_at)
            """,
            conn);
        cmd.Parameters.AddWithValue("@id", device.Id);
        cmd.Parameters.AddWithValue("@name", device.Name);
        cmd.Parameters.AddWithValue("@platform", platformStr);
        cmd.Parameters.AddWithValue("@collectors", string.IsNullOrWhiteSpace(device.CollectorsJson) ? "{}" : device.CollectorsJson);
        cmd.Parameters.AddWithValue("@schemaVersion", device.SchemaVersion);
        cmd.Parameters.AddWithValue("@createdAt", device.CreatedAtUtcUs);
        cmd.Parameters.AddWithValue("@updatedAt", device.UpdatedAtUtcUs);
        cmd.Parameters.AddWithValue("@lastSeenAt", device.LastSeenAtUtcUs.HasValue ? device.LastSeenAtUtcUs.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@disabledAt", device.DisabledAtUtcUs.HasValue ? device.DisabledAtUtcUs.Value : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task RenameAsync(string deviceId, string newName, long updatedAtUtcUs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            "UPDATE devices SET name = @name, updated_at = @updatedAt WHERE id = @id",
            conn);
        cmd.Parameters.AddWithValue("@name", newName.Trim());
        cmd.Parameters.AddWithValue("@updatedAt", updatedAtUtcUs);
        cmd.Parameters.AddWithValue("@id", deviceId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task SetDisabledAsync(string deviceId, long? disabledAtUtcUs, long updatedAtUtcUs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            "UPDATE devices SET disabled_at = @disabledAt, updated_at = @updatedAt WHERE id = @id",
            conn);
        cmd.Parameters.AddWithValue("@disabledAt", disabledAtUtcUs.HasValue ? disabledAtUtcUs.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@updatedAt", updatedAtUtcUs);
        cmd.Parameters.AddWithValue("@id", deviceId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task TouchLastSeenAsync(string deviceId, long lastSeenAtUtcUs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            "UPDATE devices SET last_seen_at = @lastSeenAt WHERE id = @id",
            conn);
        cmd.Parameters.AddWithValue("@lastSeenAt", lastSeenAtUtcUs);
        cmd.Parameters.AddWithValue("@id", deviceId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteDisabledEmptyDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            """
            DELETE FROM devices
            WHERE id = @id
              AND disabled_at IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM visits WHERE device_id = @id2)
            """,
            conn);
        cmd.Parameters.AddWithValue("@id", deviceId);
        cmd.Parameters.AddWithValue("@id2", deviceId);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    internal static Device MapDevice(MySqlDataReader reader)
    {
        var platform = string.Equals(reader.GetString(2), "macos", StringComparison.OrdinalIgnoreCase)
            ? PlatformKind.MacOS
            : PlatformKind.Windows;

        return new Device(
            Id: reader.GetString(0),
            Name: reader.GetString(1),
            Platform: platform,
            CollectorsJson: reader.IsDBNull(3) ? "{}" : reader.GetString(3),
            SchemaVersion: reader.GetInt32(4),
            CreatedAtUtcUs: reader.GetInt64(5),
            UpdatedAtUtcUs: reader.GetInt64(6),
            LastSeenAtUtcUs: reader.IsDBNull(7) ? null : reader.GetInt64(7),
            DisabledAtUtcUs: reader.IsDBNull(8) ? null : reader.GetInt64(8));
    }
}
