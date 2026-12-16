using System.Globalization;
using System.Text;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.Infrastructure.Turso;

public sealed class TursoHistoryRepository : IHistoryRepository
{
    private readonly ITursoPipelineClient _client;
    private readonly ITursoConnectionProvider _connectionProvider;
    private readonly IDeviceRepository _deviceRepository;

    public TursoHistoryRepository(
        ITursoPipelineClient client,
        ITursoConnectionProvider connectionProvider,
        IDeviceRepository deviceRepository)
    {
        _client = client;
        _connectionProvider = connectionProvider;
        _deviceRepository = deviceRepository;
    }

    public async Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null)
    {
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        await TursoSchemaMigrator.InitializeAsync(_client, uri, token, ct, migrationProgress);
    }

    public async Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var limit = Math.Clamp(query.Limit, 1, 500);
        var whereSql = new StringBuilder(query.Trash ? "WHERE deleted_at IS NOT NULL AND is_recoverable = 1" : "WHERE deleted_at IS NULL");
        var filterArgs = new List<TursoArg>();

        if (query.Trash && query.DeletedFromUtcUs.HasValue)
        {
            whereSql.Append(" AND deleted_at >= ?");
            filterArgs.Add(TursoArg.Integer(query.DeletedFromUtcUs.Value));
        }
        if (query.Trash && query.DeletedBeforeUtcUs.HasValue)
        {
            whereSql.Append(" AND deleted_at < ?");
            filterArgs.Add(TursoArg.Integer(query.DeletedBeforeUtcUs.Value));
        }

        if (!string.IsNullOrWhiteSpace(query.DeviceId))
        {
            whereSql.Append(" AND device_id = ?");
            filterArgs.Add(TursoArg.Text(query.DeviceId));
        }

        if (!string.IsNullOrWhiteSpace(query.Browser))
        {
            whereSql.Append(" AND browser = ?");
            filterArgs.Add(TursoArg.Text(query.Browser));
        }

        if (!string.IsNullOrWhiteSpace(query.ProfileId))
        {
            whereSql.Append(" AND profile_id = ?");
            filterArgs.Add(TursoArg.Text(query.ProfileId));
        }

        if (!string.IsNullOrWhiteSpace(query.Domain))
        {
            whereSql.Append(" AND domain = ?");
            filterArgs.Add(TursoArg.Text(query.Domain.ToLowerInvariant()));
        }

        if (query.FromUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at >= ?");
            filterArgs.Add(TursoArg.Integer(query.FromUtcUs.Value));
        }

        if (query.ToUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at <= ?");
            filterArgs.Add(TursoArg.Integer(query.ToUtcUs.Value));
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var pattern = $"%{QuerySanitizer.EscapeLikePattern(query.SearchText.Trim())}%";
            switch (query.SearchField)
            {
                case SearchFieldKind.Title:
                    whereSql.Append(" AND title LIKE ? ESCAPE '\\'");
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
                case SearchFieldKind.Url:
                    whereSql.Append(" AND url LIKE ? ESCAPE '\\'");
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
                case SearchFieldKind.Domain:
                    whereSql.Append(" AND domain LIKE ? ESCAPE '\\'");
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
                default:
                    whereSql.Append(" AND (url LIKE ? ESCAPE '\\' OR title LIKE ? ESCAPE '\\' OR domain LIKE ? ESCAPE '\\')");
                    filterArgs.Add(TursoArg.Text(pattern));
                    filterArgs.Add(TursoArg.Text(pattern));
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
            }
        }

        var pageSql = new StringBuilder("""
            SELECT id, device_id, browser, profile_id, database_generation, visit_id,
                   raw_visit_time, visited_at, url, title, domain, duration_us,
                   source_type, created_at, deleted_at, collector_version
            FROM visits
            """);
        pageSql.Append(' ').Append(whereSql);
        var pageArgs = new List<TursoArg>(filterArgs);

        if (query.Cursor is not null)
        {
            pageSql.Append(" AND (visited_at < ? OR (visited_at = ? AND id < ?))");
            pageArgs.Add(TursoArg.Integer(query.Cursor.VisitedAtUtcUs));
            pageArgs.Add(TursoArg.Integer(query.Cursor.VisitedAtUtcUs));
            pageArgs.Add(TursoArg.Text(query.Cursor.Id));
        }

        pageSql.Append(" ORDER BY visited_at DESC, id DESC LIMIT ?");
        pageArgs.Add(TursoArg.Integer(limit + 1));

        var statements = new List<TursoStatement>
        {
            new(pageSql.ToString(), pageArgs)
        };

        if (query.Cursor is null)
        {
            var tzOffsetMinutes = query.TimezoneOffsetMinutes ?? (int)DateTimeOffset.Now.Offset.TotalMinutes;
            var offsetUs = tzOffsetMinutes * 60_000_000L;
            var groupArgs = new List<TursoArg>(filterArgs.Count + 1) { TursoArg.Integer(offsetUs) };
            groupArgs.AddRange(filterArgs);
            statements.Add(new TursoStatement(
                $"SELECT (visited_at + ?) / 86400000000 AS local_day, COUNT(*) FROM visits {whereSql} GROUP BY local_day",
                groupArgs));
        }

        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            statements,
            ct);

        var rows = results.FirstOrDefault()?.Rows ?? [];
        var hasMore = rows.Count > limit;
        var pageRows = hasMore ? rows.Take(limit).ToList() : rows;
        var visits = pageRows.Select(MapVisit).ToList();

        long? totalCount = null;
        Dictionary<DateOnly, long>? dailyCounts = null;
        if (query.Cursor is null && results.Count > 1)
        {
            dailyCounts = new Dictionary<DateOnly, long>();
            long sum = 0;
            foreach (var countRow in results[1].Rows)
            {
                if (countRow.Count >= 2 &&
                    long.TryParse(countRow[0], out var localDay) &&
                    long.TryParse(countRow[1], out var cnt))
                {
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

    /// <summary>
    /// Atomically inserts a batch of visits (ON CONFLICT DO NOTHING so soft-deleted records
    /// are never resurrected) and updates the device's collector checkpoint JSON in one transaction.
    /// </summary>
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

        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var device = await _deviceRepository.GetAsync(deviceId, ct)
            ?? throw new InvalidOperationException($"Device '{deviceId}' is not registered in Turso.");

        var mergedCollectors = CollectorCheckpointMerger.MergeProfileState(
            device.CollectorsJson,
            browser,
            profileId,
            updatedState);

        var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
        var statements = new List<TursoStatement>(visits.Count + 1);

        foreach (var v in visits)
        {
            statements.Add(new TursoStatement(
                """
                INSERT INTO visits (
                    id, device_id, browser, profile_id, database_generation, visit_id,
                    raw_visit_time, visited_at, url, title, domain, duration_us,
                    source_type, created_at, deleted_at, visit_fingerprint, collector_version
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, NULL, ?, ?)
                ON CONFLICT DO NOTHING
                """,
                [
                    TursoArg.Text(v.Id),
                    TursoArg.Text(v.DeviceId),
                    TursoArg.Text(v.Browser),
                    TursoArg.Text(v.ProfileId),
                    TursoArg.Text(v.DatabaseGeneration),
                    TursoArg.Integer(v.VisitId),
                    TursoArg.Text(v.RawVisitTime),
                    TursoArg.Integer(v.VisitedAtUtcUs),
                    TursoArg.Text(v.Url),
                    TursoArg.Text(v.Title),
                    TursoArg.Text(v.Domain),
                    TursoArg.Integer(v.DurationUs),
                    TursoArg.Text(v.SourceType.ToString().ToLowerInvariant()),
                    TursoArg.Integer(v.CreatedAtUtcUs),
                    TursoArg.Text(VisitFingerprint.Generate(v)),
                    TursoArg.Text(v.CollectorVersion)
                ]));
        }

        statements.Add(new TursoStatement(
            "UPDATE devices SET collectors = ?, updated_at = ?, last_seen_at = ? WHERE id = ?",
            [
                TursoArg.Text(mergedCollectors),
                TursoArg.Integer(nowUtcUs),
                TursoArg.Integer(nowUtcUs),
                TursoArg.Text(deviceId)
            ]));

        await _client.ExecuteTransactionAsync(uri, token, statements, ct);
    }

    /// <summary>
    /// Moves visits to the recoverable trash while keeping their content.
    /// </summary>
    public async Task<int> SoftDeleteAsync(IReadOnlyList<string> visitIds, long deletedAtUtcUs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visitIds);
        if (visitIds.Count == 0)
            return 0;

        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var statements = visitIds.Select(id => new TursoStatement(
            """
            UPDATE visits
            SET deleted_at = ?, is_recoverable = 1
            WHERE id = ? AND deleted_at IS NULL
            """,
            [TursoArg.Integer(deletedAtUtcUs), TursoArg.Text(id)])).ToList();

        await _client.ExecuteTransactionAsync(uri, token, statements, ct);
        return visitIds.Count;
    }

    public Task<int> RestoreAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default) =>
        UpdateTrashAsync(visitIds, "UPDATE visits SET deleted_at = NULL, is_recoverable = 0 WHERE id = ? AND deleted_at IS NOT NULL AND is_recoverable = 1", ct);

    public Task<int> DeletePermanentlyAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default) =>
        UpdateTrashAsync(visitIds, "UPDATE visits SET url = NULL, title = NULL, domain = NULL, duration_us = NULL, is_recoverable = 0 WHERE id = ? AND deleted_at IS NOT NULL AND is_recoverable = 1", ct);

    public async Task<int> EmptyTrashAsync(CancellationToken ct = default)
    {
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    "UPDATE visits SET url = NULL, title = NULL, domain = NULL, duration_us = NULL, is_recoverable = 0 WHERE deleted_at IS NOT NULL AND is_recoverable = 1")
            ],
            ct);
        return (int)(results.FirstOrDefault()?.AffectedRowCount ?? 0);
    }

    private async Task<int> UpdateTrashAsync(IReadOnlyList<string> visitIds, string sql, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(visitIds);
        if (visitIds.Count == 0) return 0;
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        await _client.ExecuteTransactionAsync(uri, token, visitIds.Select(id => new TursoStatement(sql, [TursoArg.Text(id)])).ToList(), ct);
        return visitIds.Count;
    }

    public async Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default)
    {
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    "SELECT DISTINCT browser FROM visits WHERE deleted_at IS NULL ORDER BY browser ASC")
            ],
            ct);

        var rows = results.FirstOrDefault()?.Rows ?? [];
        return rows
            .Select(r => r.FirstOrDefault())
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b!)
            .ToList();
    }

    private static Visit MapVisit(IReadOnlyList<string?> row)
    {
        var sourceType = row[12]?.ToLowerInvariant() switch
        {
            "local" => VisitSourceType.Local,
            "synced" => VisitSourceType.Synced,
            _ => VisitSourceType.Unknown
        };

        return new Visit(
            Id: row[0] ?? string.Empty,
            DeviceId: row[1] ?? string.Empty,
            Browser: row[2] ?? string.Empty,
            ProfileId: row[3] ?? string.Empty,
            DatabaseGeneration: row[4] ?? string.Empty,
            VisitId: ParseLong(row[5]),
            RawVisitTime: row[6] ?? string.Empty,
            VisitedAtUtcUs: ParseLong(row[7]),
            Url: row[8],
            Title: row[9],
            Domain: row[10],
            DurationUs: ParseNullableLong(row[11]),
            SourceType: sourceType,
            CreatedAtUtcUs: ParseLong(row[13]),
            DeletedAtUtcUs: ParseNullableLong(row[14]),
            CollectorVersion: row.Count > 15 ? row[15] : null);
    }

    private static long ParseLong(string? val)
        => long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0L;

    private static long? ParseNullableLong(string? val)
        => long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
}
