using MySqlConnector;

namespace HistoryManager.Infrastructure.MySql;

/// <summary>
/// MySQL 幂等建表与增量列迁移（兼容 MySQL 5.7 / 8.0 / 8.4 / MariaDB）。
/// </summary>
public static class MySqlSchemaMigrator
{
    private static readonly IReadOnlyList<string> TableStatements =
    [
        """
        CREATE TABLE IF NOT EXISTS devices (
            seq_id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
            id VARCHAR(128) NOT NULL,
            name VARCHAR(255) NOT NULL,
            platform VARCHAR(16) NOT NULL,
            collectors LONGTEXT NOT NULL,
            schema_version INT NOT NULL DEFAULT 1,
            created_at BIGINT NOT NULL,
            updated_at BIGINT NOT NULL,
            last_seen_at BIGINT NULL,
            disabled_at BIGINT NULL,
            UNIQUE KEY uq_devices_id (id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS visits (
            seq_id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
            id VARCHAR(128) NOT NULL,
            device_id VARCHAR(128) NOT NULL,
            browser VARCHAR(64) NOT NULL,
            profile_id VARCHAR(255) NOT NULL,
            database_generation VARCHAR(128) NOT NULL,
            visit_id BIGINT NOT NULL,
            raw_visit_time VARCHAR(64) NOT NULL,
            visited_at BIGINT NOT NULL,
            url TEXT NULL,
            title TEXT NULL,
            domain VARCHAR(255) NULL,
            duration_us BIGINT NULL,
            source_type VARCHAR(32) NOT NULL DEFAULT 'local',
            created_at BIGINT NOT NULL,
            deleted_at BIGINT NULL,
            is_recoverable TINYINT NOT NULL DEFAULT 0,
            collector_version VARCHAR(64) NULL,
            UNIQUE KEY uq_visits_id (id),
            UNIQUE KEY uq_visits_source (device_id, browser, profile_id(128), database_generation, visit_id),
            KEY idx_visits_device_time (device_id, deleted_at, visited_at, id),
            KEY idx_visits_time (deleted_at, visited_at, id),
            KEY idx_visits_domain (domain(191), deleted_at, visited_at),
            KEY idx_visits_trash (deleted_at, is_recoverable, visited_at),
            CONSTRAINT fk_visits_device FOREIGN KEY (device_id) REFERENCES devices(id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS favorite_groups (
            seq_id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
            id VARCHAR(128) NOT NULL,
            name VARCHAR(255) NOT NULL,
            is_default TINYINT NOT NULL DEFAULT 0,
            created_at BIGINT NOT NULL,
            updated_at BIGINT NOT NULL,
            UNIQUE KEY uq_favorite_groups_id (id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        INSERT IGNORE INTO favorite_groups (id, name, is_default, created_at, updated_at)
        VALUES ('default', '默认分组', 1, 0, 0)
        """,
        """
        CREATE TABLE IF NOT EXISTS favorites (
            seq_id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
            id VARCHAR(128) NOT NULL,
            visit_id VARCHAR(128) NULL,
            group_id VARCHAR(128) NOT NULL DEFAULT 'default',
            custom_title TEXT NOT NULL,
            original_title TEXT NULL,
            url TEXT NOT NULL,
            domain VARCHAR(255) NULL,
            browser VARCHAR(64) NOT NULL,
            profile_id VARCHAR(255) NOT NULL,
            device_id VARCHAR(128) NOT NULL,
            visited_at BIGINT NOT NULL,
            favorited_at BIGINT NOT NULL,
            updated_at BIGINT NOT NULL,
            UNIQUE KEY uq_favorites_id (id),
            KEY idx_favorites_favorited_at (favorited_at, id),
            KEY idx_favorites_group_time (group_id, favorited_at, id),
            KEY idx_favorites_visit_id (visit_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """
    ];

    public static async Task InitializeAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        foreach (var sql in TableStatements)
        {
            await using var cmd = new MySqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // 兼容早期未包含自增主键 seq_id 的表，平滑迁移为 seq_id 自增主键 + id 唯一索引
        await EnsureAutoIncrementPrimaryKeyAsync(conn, "devices", "uq_devices_id", ct).ConfigureAwait(false);
        await EnsureAutoIncrementPrimaryKeyAsync(conn, "visits", "uq_visits_id", ct).ConfigureAwait(false);
        await EnsureAutoIncrementPrimaryKeyAsync(conn, "favorite_groups", "uq_favorite_groups_id", ct).ConfigureAwait(false);
        await EnsureAutoIncrementPrimaryKeyAsync(conn, "favorites", "uq_favorites_id", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, "visits", "collector_version", "ALTER TABLE visits ADD COLUMN collector_version VARCHAR(64) NULL", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, "visits", "is_recoverable", "ALTER TABLE visits ADD COLUMN is_recoverable TINYINT NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
    }

    private static async Task EnsureAutoIncrementPrimaryKeyAsync(
        MySqlConnection conn,
        string tableName,
        string uniqueIndexName,
        CancellationToken ct)
    {
        if (await HasColumnAsync(conn, tableName, "seq_id", ct).ConfigureAwait(false))
            return;

        // 先为原业务 id 补上唯一索引，避免外键（如 fk_visits_device）依赖原主键时报错
        if (!await HasIndexAsync(conn, tableName, uniqueIndexName, ct).ConfigureAwait(false))
        {
            await using var idxCmd = new MySqlCommand(
                $"ALTER TABLE `{tableName}` ADD UNIQUE KEY `{uniqueIndexName}` (`id`)",
                conn);
            await idxCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var pkCmd = new MySqlCommand(
                $"ALTER TABLE `{tableName}` DROP PRIMARY KEY, ADD COLUMN `seq_id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY FIRST",
                conn);
            await pkCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (!await HasColumnAsync(conn, tableName, "seq_id", ct).ConfigureAwait(false))
                throw;
        }
    }

    private static async Task<bool> HasIndexAsync(
        MySqlConnection conn,
        string tableName,
        string indexName,
        CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(
            """
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = @table
              AND INDEX_NAME = @idx
            """,
            conn);
        cmd.Parameters.AddWithValue("@table", tableName);
        cmd.Parameters.AddWithValue("@idx", indexName);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(result) > 0;
    }

    private static async Task EnsureColumnAsync(
        MySqlConnection conn,
        string tableName,
        string columnName,
        string alterSql,
        CancellationToken ct)
    {
        if (await HasColumnAsync(conn, tableName, columnName, ct).ConfigureAwait(false))
            return;

        try
        {
            await using var alterCmd = new MySqlCommand(alterSql, conn);
            await alterCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (!await HasColumnAsync(conn, tableName, columnName, ct).ConfigureAwait(false))
                throw;
        }
    }

    private static async Task<bool> HasColumnAsync(
        MySqlConnection conn,
        string tableName,
        string columnName,
        CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(
            """
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = @table
              AND COLUMN_NAME = @col
            """,
            conn);
        cmd.Parameters.AddWithValue("@table", tableName);
        cmd.Parameters.AddWithValue("@col", columnName);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(result) > 0;
    }
}
