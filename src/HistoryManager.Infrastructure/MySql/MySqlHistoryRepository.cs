using System.Text;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using MySqlConnector;

namespace HistoryManager.Infrastructure.MySql;

public sealed class MySqlHistoryRepository : IHistoryRepository
{
    private readonly IMySqlConnectionProvider _connectionProvider;

    public MySqlHistoryRepository(IMySqlConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider;
    }

    public async Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null)
    {
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await MySqlSchemaMigrator.InitializeAsync(cs, ct, migrationProgress).ConfigureAwait(false);
    }

    public async Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        var limit = Math.Clamp(query.Limit, 1, 500);
        var whereSql = new StringBuilder(query.Trash ? "WHERE deleted_at IS NOT NULL AND is_recoverable = 1" : "WHERE deleted_at IS NULL");
        var filterParams = new List<(string Name, object Value)>();

        if (query.Trash && query.DeletedFromUtcUs.HasValue)
        {
            whereSql.Append(" AND deleted_at >= @deletedFrom");
            filterParams.Add(("@deletedFrom", query.DeletedFromUtcUs.Value));
        }
        if (query.Trash && query.DeletedBeforeUtcUs.HasValue)
        {
            whereSql.Append(" AND deleted_at < @deletedBefore");
            filterParams.Add(("@deletedBefore", query.DeletedBeforeUtcUs.Value));
        }
        if (!string.IsNullOrWhiteSpace(query.DeviceId))
        {
            whereSql.Append(" AND device_id = @deviceId");
            filterParams.Add(("@deviceId", query.DeviceId));
        }
        if (!string.IsNullOrWhiteSpace(query.Browser))
        {
            whereSql.Append(" AND browser = @browser");
            filterParams.Add(("@browser", query.Browser));
        }
        if (!string.IsNullOrWhiteSpace(query.ProfileId))
        {
            whereSql.Append(" AND profile_id = @profileId");
            filterParams.Add(("@profileId", query.ProfileId));
        }
        if (!string.IsNullOrWhiteSpace(query.Domain))
        {
            whereSql.Append(" AND domain = @domain");
            filterParams.Add(("@domain", query.Domain.ToLowerInvariant()));
        }
        if (query.FromUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at >= @fromUs");
            filterParams.Add(("@fromUs", query.FromUtcUs.Value));
        }
        if (query.ToUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at <= @toUs");
            filterParams.Add(("@toUs", query.ToUtcUs.Value));
        }
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var pattern = $"%{EscapeLike(query.SearchText.Trim())}%";
            filterParams.Add(("@pattern", pattern));
            switch (query.SearchField)
            {
                case SearchFieldKind.Title:
                    whereSql.Append(" AND title LIKE @pattern ESCAPE '!'");
                    break;
                case SearchFieldKind.Url:
                    whereSql.Append(" AND url LIKE @pattern ESCAPE '!'");
                    break;
                case SearchFieldKind.Domain:
                    whereSql.Append(" AND domain LIKE @pattern ESCAPE '!'");
                    break;
                default:
                    whereSql.Append(" AND (url LIKE @pattern ESCAPE '!' OR title LIKE @pattern ESCAPE '!' OR domain LIKE @pattern ESCAPE '!')");
                    break;
            }
        }

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        var pageSql = new StringBuilder("""
            SELECT id, device_id, browser, profile_id, database_generation, visit_id,
                   raw_visit_time, visited_at, url, title, domain, duration_us,
                   source_type, created_at, deleted_at, collector_version
            FROM visits
            """);
        pageSql.Append(' ').Append(whereSql);
        if (query.Cursor is not null)
        {
            pageSql.Append(" AND (visited_at < @cursorTime OR (visited_at = @cursorTime AND id < @cursorId))");
        }
        pageSql.Append(" ORDER BY visited_at DESC, id DESC LIMIT @limitPlusOne");

        var rows = new List<Visit>();
        await using (var cmd = new MySqlCommand(pageSql.ToString(), conn))
        {
            foreach (var (name, value) in filterParams)
                cmd.Parameters.AddWithValue(name, value);
            if (query.Cursor is not null)
            {
                cmd.Parameters.AddWithValue("@cursorTime", query.Cursor.VisitedAtUtcUs);
                cmd.Parameters.AddWithValue("@cursorId", query.Cursor.Id);
            }
            cmd.Parameters.AddWithValue("@limitPlusOne", limit + 1);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(MapVisit(reader));
            }
        }

        var hasMore = rows.Count > limit;
        var visits = hasMore ? rows.Take(limit).ToList() : rows;

        long? totalCount = null;
        Dictionary<DateOnly, long>? dailyCounts = null;
        if (query.Cursor is null)
        {
            var tzOffsetMinutes = query.TimezoneOffsetMinutes ?? (int)DateTimeOffset.Now.Offset.TotalMinutes;
            var offsetUs = tzOffsetMinutes * 60_000_000L;
            var groupSql = $"SELECT FLOOR((visited_at + @offsetUs) / 86400000000) AS local_day, COUNT(*) FROM visits {whereSql} GROUP BY local_day";
            await using var countCmd = new MySqlCommand(groupSql, conn);
            countCmd.Parameters.AddWithValue("@offsetUs", offsetUs);
            foreach (var (name, value) in filterParams)
                countCmd.Parameters.AddWithValue(name, value);

            dailyCounts = new Dictionary<DateOnly, long>();
            long sum = 0;
            await using var reader = await countCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                {
                    var localDay = Convert.ToInt64(reader.GetValue(0));
                    var cnt = reader.GetInt64(1);
                    var date = DateOnly.FromDateTime(DateTime.UnixEpoch.AddDays(localDay));
                    dailyCounts[date] = cnt;
                    sum += cnt;
                }
            }
            totalCount = sum;
        }

        HistoryCursor? nextCursor = hasMore && visits.Count > 0
            ? new HistoryCursor(visits[^1].VisitedAtUtcUs, visits[^1].Id)
            : null;

        return new PagedResult<Visit>(visits, nextCursor, hasMore, totalCount, dailyCounts);
    }

    public async Task CommitCollectorBatchAsync(
        string deviceId,
        string browser,
        string profileId,
        CollectorProfileState updatedState,
        IReadOnlyList<Visit> visits,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(browser);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(updatedState);
        ArgumentNullException.ThrowIfNull(visits);

        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        string existingCollectorsJson;
        await using (var getDeviceCmd = new MySqlCommand(
            "SELECT collectors FROM devices WHERE id = @id LIMIT 1 FOR UPDATE", conn, tx))
        {
            getDeviceCmd.Parameters.AddWithValue("@id", deviceId);
            var obj = await getDeviceCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (obj is null || obj == DBNull.Value)
                throw new InvalidOperationException($"设备 '{deviceId}' 尚未在 MySQL 中注册。");
            existingCollectorsJson = Convert.ToString(obj) ?? "{}";
        }

        const int chunkSize = 100;
        for (var offset = 0; offset < visits.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, visits.Count - offset);
            var sql = new StringBuilder("""
                INSERT IGNORE INTO visits (
                    id, device_id, browser, profile_id, database_generation, visit_id,
                    raw_visit_time, visited_at, url, title, domain, duration_us,
                    source_type, created_at, deleted_at, visit_fingerprint, collector_version
                ) VALUES 
                """);
            await using var insertCmd = new MySqlCommand { Connection = conn, Transaction = tx };
            for (var i = 0; i < count; i++)
            {
                if (i > 0) sql.Append(',');
                var v = visits[offset + i];
                sql.Append($"(@id{i},@dev{i},@br{i},@pr{i},@gen{i},@vid{i},@rt{i},@vt{i},@url{i},@ti{i},@dom{i},@dur{i},@st{i},@ct{i},NULL,@fp{i},@cv{i})");
                insertCmd.Parameters.AddWithValue($"@id{i}", v.Id);
                insertCmd.Parameters.AddWithValue($"@dev{i}", v.DeviceId);
                insertCmd.Parameters.AddWithValue($"@br{i}", v.Browser);
                insertCmd.Parameters.AddWithValue($"@pr{i}", v.ProfileId);
                insertCmd.Parameters.AddWithValue($"@gen{i}", v.DatabaseGeneration);
                insertCmd.Parameters.AddWithValue($"@vid{i}", v.VisitId);
                insertCmd.Parameters.AddWithValue($"@rt{i}", v.RawVisitTime);
                insertCmd.Parameters.AddWithValue($"@vt{i}", v.VisitedAtUtcUs);
                insertCmd.Parameters.AddWithValue($"@url{i}", (object?)v.Url ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue($"@ti{i}", (object?)v.Title ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue($"@dom{i}", (object?)v.Domain ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue($"@dur{i}", v.DurationUs.HasValue ? v.DurationUs.Value : DBNull.Value);
                insertCmd.Parameters.AddWithValue($"@st{i}", v.SourceType.ToString().ToLowerInvariant());
                insertCmd.Parameters.AddWithValue($"@ct{i}", v.CreatedAtUtcUs);
                insertCmd.Parameters.AddWithValue($"@fp{i}", VisitFingerprint.Generate(v));
                insertCmd.Parameters.AddWithValue($"@cv{i}", (object?)v.CollectorVersion ?? DBNull.Value);
            }
            insertCmd.CommandText = sql.ToString();
            await insertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var mergedCollectors = CollectorCheckpointMerger.MergeProfileState(
            existingCollectorsJson,
            browser,
            profileId,
            updatedState);
        var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);

        await using (var updateCmd = new MySqlCommand(
            "UPDATE devices SET collectors = @collectors, updated_at = @now, last_seen_at = @now WHERE id = @id",
            conn, tx))
        {
            updateCmd.Parameters.AddWithValue("@collectors", mergedCollectors);
            updateCmd.Parameters.AddWithValue("@now", nowUtcUs);
            updateCmd.Parameters.AddWithValue("@id", deviceId);
            await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> SoftDeleteAsync(IReadOnlyList<string> visitIds, long deletedAtUtcUs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visitIds);
        if (visitIds.Count == 0) return 0;

        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        var affected = 0;
        await using (var cmd = new MySqlCommand(
            "UPDATE visits SET deleted_at = @deletedAt, is_recoverable = 1 WHERE id = @id AND deleted_at IS NULL",
            conn, tx))
        {
            var deletedParam = cmd.Parameters.Add("@deletedAt", MySqlDbType.Int64);
            var idParam = cmd.Parameters.Add("@id", MySqlDbType.VarChar, 128);
            deletedParam.Value = deletedAtUtcUs;
            foreach (var id in visitIds)
            {
                idParam.Value = id;
                affected += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return affected;
    }

    public Task<int> RestoreAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default) =>
        UpdateTrashAsync(visitIds, "UPDATE visits SET deleted_at = NULL, is_recoverable = 0 WHERE id = @id AND deleted_at IS NOT NULL AND is_recoverable = 1", ct);

    public Task<int> DeletePermanentlyAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default) =>
        UpdateTrashAsync(visitIds, "UPDATE visits SET url = NULL, title = NULL, domain = NULL, duration_us = NULL, is_recoverable = 0 WHERE id = @id AND deleted_at IS NOT NULL AND is_recoverable = 1", ct);

    public async Task<int> EmptyTrashAsync(CancellationToken ct = default)
    {
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            "UPDATE visits SET url = NULL, title = NULL, domain = NULL, duration_us = NULL, is_recoverable = 0 WHERE deleted_at IS NOT NULL AND is_recoverable = 1",
            conn);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> UpdateTrashAsync(IReadOnlyList<string> visitIds, string sql, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(visitIds);
        if (visitIds.Count == 0) return 0;

        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        var affected = 0;
        await using (var cmd = new MySqlCommand(sql, conn, tx))
        {
            var idParam = cmd.Parameters.Add("@id", MySqlDbType.VarChar, 128);
            foreach (var id in visitIds)
            {
                idParam.Value = id;
                affected += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return affected;
    }

    public async Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default)
    {
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            "SELECT DISTINCT browser FROM visits WHERE deleted_at IS NULL ORDER BY browser ASC",
            conn);

        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                var browser = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(browser))
                    list.Add(browser);
            }
        }
        return list;
    }

    private static Visit MapVisit(MySqlDataReader reader)
    {
        var sourceType = (reader.IsDBNull(12) ? null : reader.GetString(12))?.ToLowerInvariant() switch
        {
            "local" => VisitSourceType.Local,
            "synced" => VisitSourceType.Synced,
            _ => VisitSourceType.Unknown
        };

        return new Visit(
            Id: reader.GetString(0),
            DeviceId: reader.GetString(1),
            Browser: reader.GetString(2),
            ProfileId: reader.GetString(3),
            DatabaseGeneration: reader.GetString(4),
            VisitId: reader.GetInt64(5),
            RawVisitTime: reader.GetString(6),
            VisitedAtUtcUs: reader.GetInt64(7),
            Url: reader.IsDBNull(8) ? null : reader.GetString(8),
            Title: reader.IsDBNull(9) ? null : reader.GetString(9),
            Domain: reader.IsDBNull(10) ? null : reader.GetString(10),
            DurationUs: reader.IsDBNull(11) ? null : reader.GetInt64(11),
            SourceType: sourceType,
            CreatedAtUtcUs: reader.GetInt64(13),
            DeletedAtUtcUs: reader.IsDBNull(14) ? null : reader.GetInt64(14),
            CollectorVersion: reader.IsDBNull(15) ? null : reader.GetString(15));
    }

    internal static string EscapeLike(string input) =>
        input.Replace("!", "!!", StringComparison.Ordinal)
             .Replace("%", "!%", StringComparison.Ordinal)
             .Replace("_", "!_", StringComparison.Ordinal);
}
