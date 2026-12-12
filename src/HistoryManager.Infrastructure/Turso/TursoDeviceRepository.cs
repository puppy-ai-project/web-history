using System.Globalization;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;

namespace HistoryManager.Infrastructure.Turso;

public interface ITursoConnectionProvider
{
    Task<(Uri PipelineUri, string AuthToken)> GetConnectionAsync(CancellationToken ct = default);
}

public sealed class SavedTursoConnectionProvider : ITursoConnectionProvider
{
    public const string TursoTokenSecretKey = "turso_auth_token";

    private readonly IConnectionSettingsStore _settingsStore;
    private readonly ICredentialStore _credentialStore;

    public SavedTursoConnectionProvider(
        IConnectionSettingsStore settingsStore,
        ICredentialStore credentialStore)
    {
        _settingsStore = settingsStore;
        _credentialStore = credentialStore;
    }

    public async Task<(Uri PipelineUri, string AuthToken)> GetConnectionAsync(CancellationToken ct = default)
    {
        var settings = await _settingsStore.LoadAsync(ct);
        if (string.IsNullOrWhiteSpace(settings.TursoUrl))
            throw new InvalidOperationException("尚未配置 Turso 数据库 URL。");

        var token = await _credentialStore.GetSecretAsync(TursoTokenSecretKey, ct);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("尚未配置 Turso Auth Token。");

        return (TursoUriValidator.NormalizeToPipelineUri(settings.TursoUrl), token.Trim());
    }
}

public sealed class TursoDeviceRepository : IDeviceRepository
{
    private readonly ITursoPipelineClient _client;
    private readonly ITursoConnectionProvider _connectionProvider;

    public TursoDeviceRepository(
        ITursoPipelineClient client,
        ITursoConnectionProvider connectionProvider)
    {
        _client = client;
        _connectionProvider = connectionProvider;
    }

    public async Task<Device?> GetAsync(string deviceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    """
                    SELECT id, name, platform, collectors, schema_version, created_at, updated_at, last_seen_at, disabled_at
                    FROM devices
                    WHERE id = ?
                    LIMIT 1
                    """,
                    [TursoArg.Text(deviceId)])
            ],
            ct);

        var row = results.FirstOrDefault()?.Rows.FirstOrDefault();
        return row is null ? null : MapDevice(row);
    }

    public async Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default)
    {
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    """
                    SELECT id, name, platform, collectors, schema_version, created_at, updated_at, last_seen_at, disabled_at
                    FROM devices
                    ORDER BY created_at ASC
                    """)
            ],
            ct);

        var rows = results.FirstOrDefault()?.Rows ?? [];
        return rows.Select(MapDevice).ToList();
    }

    public async Task UpsertAsync(Device device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var platformStr = device.Platform == PlatformKind.MacOS ? "macos" : "windows";
        await _client.ExecuteTransactionAsync(
            uri,
            token,
            [
                new TursoStatement(
                    """
                    INSERT INTO devices (id, name, platform, collectors, schema_version, created_at, updated_at, last_seen_at, disabled_at)
                    VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                    ON CONFLICT(id) DO UPDATE SET
                        name = excluded.name,
                        updated_at = excluded.updated_at,
                        last_seen_at = COALESCE(excluded.last_seen_at, devices.last_seen_at)
                    """,
                    [
                        TursoArg.Text(device.Id),
                        TursoArg.Text(device.Name),
                        TursoArg.Text(platformStr),
                        TursoArg.Text(string.IsNullOrWhiteSpace(device.CollectorsJson) ? "{}" : device.CollectorsJson),
                        TursoArg.Integer(device.SchemaVersion),
                        TursoArg.Integer(device.CreatedAtUtcUs),
                        TursoArg.Integer(device.UpdatedAtUtcUs),
                        TursoArg.Integer(device.LastSeenAtUtcUs),
                        TursoArg.Integer(device.DisabledAtUtcUs)
                    ])
            ],
            ct);
    }

    public async Task RenameAsync(string deviceId, string newName, long updatedAtUtcUs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        await _client.ExecuteTransactionAsync(
            uri,
            token,
            [
                new TursoStatement(
                    "UPDATE devices SET name = ?, updated_at = ? WHERE id = ?",
                    [TursoArg.Text(newName.Trim()), TursoArg.Integer(updatedAtUtcUs), TursoArg.Text(deviceId)])
            ],
            ct);
    }

    public async Task SetDisabledAsync(string deviceId, long? disabledAtUtcUs, long updatedAtUtcUs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        await _client.ExecuteTransactionAsync(
            uri,
            token,
            [
                new TursoStatement(
                    "UPDATE devices SET disabled_at = ?, updated_at = ? WHERE id = ?",
                    [TursoArg.Integer(disabledAtUtcUs), TursoArg.Integer(updatedAtUtcUs), TursoArg.Text(deviceId)])
            ],
            ct);
    }

    public async Task TouchLastSeenAsync(string deviceId, long lastSeenAtUtcUs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    "UPDATE devices SET last_seen_at = ? WHERE id = ?",
                    [TursoArg.Integer(lastSeenAtUtcUs), TursoArg.Text(deviceId)])
            ],
            ct);
    }

    public async Task<bool> DeleteDisabledEmptyDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    """
                    DELETE FROM devices
                    WHERE id = ?
                      AND disabled_at IS NOT NULL
                      AND NOT EXISTS (SELECT 1 FROM visits WHERE device_id = ?)
                    """,
                    [TursoArg.Text(deviceId), TursoArg.Text(deviceId)])
            ],
            ct);

        return (results.FirstOrDefault()?.AffectedRowCount ?? 0) > 0;
    }

    internal static Device MapDevice(IReadOnlyList<string?> row)
    {
        var platform = string.Equals(row[2], "macos", StringComparison.OrdinalIgnoreCase)
            ? PlatformKind.MacOS
            : PlatformKind.Windows;

        return new Device(
            Id: row[0] ?? string.Empty,
            Name: row[1] ?? string.Empty,
            Platform: platform,
            CollectorsJson: row[3] ?? "{}",
            SchemaVersion: ParseInt(row[4], 1),
            CreatedAtUtcUs: ParseLong(row[5], 0),
            UpdatedAtUtcUs: ParseLong(row[6], 0),
            LastSeenAtUtcUs: ParseNullableLong(row[7]),
            DisabledAtUtcUs: ParseNullableLong(row[8]));
    }

    private static int ParseInt(string? val, int fallback)
        => int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static long ParseLong(string? val, long fallback)
        => long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static long? ParseNullableLong(string? val)
        => long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
}
