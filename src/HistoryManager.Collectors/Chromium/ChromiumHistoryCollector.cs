using System.Globalization;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace HistoryManager.Collectors.Chromium;

/// <summary>
/// Read-only Chromium history collector (Chrome / Edge / Brave).
/// - Reads a short WAL-aware transaction with snapshot fallback
/// - Never modifies the browser database or copies only the main file while ignoring WAL
/// - Probes schema with PRAGMA table_info before querying
/// - Classifies visit source conservatively via ChromiumSourceClassifier
/// </summary>
public sealed class ChromiumHistoryCollector : IHistoryCollector, IHistoryCollectionEstimator
{
    private readonly ILogger<ChromiumHistoryCollector> _logger;

    public string BrowserName { get; }

    public Task<long> CountRemainingAsync(BrowserProfileInfo profile, long afterVisitId, CancellationToken ct = default) =>
        SnapshotHelper.CountRemainingAsync(profile.HistoryFilePath, "SELECT COUNT(*) FROM visits v INNER JOIN urls u ON v.url = u.id WHERE v.id > $afterId", afterVisitId, _logger, ct);

    public ChromiumHistoryCollector(string browserName, ILogger<ChromiumHistoryCollector> logger)
    {
        BrowserName = browserName;
        _logger = logger;
    }

    public async Task<CollectionBatchResult> CollectIncrementalAsync(
        string deviceId,
        BrowserProfileInfo profile,
        string databaseGeneration,
        long afterVisitId,
        int batchLimit,
        CancellationToken ct = default, CollectorAnchor? previousAnchor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseGeneration);

        if (batchLimit <= 0) batchLimit = 200;

        return await SnapshotHelper.ReadAsync<CollectionBatchResult>(profile.HistoryFilePath, _logger, ct, async conn =>
        {
            var visitsColumns = await SnapshotHelper.GetTableColumnsAsync(conn, "visits", ct);
            var urlsColumns = await SnapshotHelper.GetTableColumnsAsync(conn, "urls", ct);

            if (!visitsColumns.Contains("id") ||
                !visitsColumns.Contains("url") ||
                !visitsColumns.Contains("visit_time") ||
                !urlsColumns.Contains("id") ||
                !urlsColumns.Contains("url"))
            {
                return new CollectionBatchResult(
                    LocalVisits: [],
                    SkippedNonLocalCount: 0,
                    SkippedUnknownSourceCount: 0,
                    ScannedMaxVisitId: afterVisitId,
                    LatestAnchor: null,
                    SchemaCompatible: false,
                    WarningMessage: $"Chromium History schema is missing required columns in {profile.Browser}/{profile.ProfileId}.");
            }

            var hasTitle = urlsColumns.Contains("title");
            var hasDuration = visitsColumns.Contains("visit_duration");
            var hasOriginatorGuid = visitsColumns.Contains("originator_cache_guid");
            var visitSourceCols = await SnapshotHelper.GetTableColumnsAsync(conn, "visit_source", ct);
            var hasVisitSourceTable = visitSourceCols.Contains("id") && visitSourceCols.Contains("source");

            var selectTitle = hasTitle ? "u.title" : "NULL AS title";
            var selectDuration = hasDuration ? "v.visit_duration" : "NULL AS visit_duration";
            var selectOriginator = hasOriginatorGuid ? "v.originator_cache_guid" : "NULL AS originator_cache_guid";
            var selectSource = hasVisitSourceTable ? "vs.source" : "NULL AS source";
            var joinSource = hasVisitSourceTable ? "LEFT JOIN visit_source vs ON vs.id = v.id" : string.Empty;

            var created = HistoryCheckpoint.CreationTime(profile.HistoryFilePath);
            var reset = await HistoryCheckpoint.Chromium.IsResetAsync(conn, previousAnchor?.Id ?? afterVisitId, previousAnchor, created, ct);
            var generation = reset ? Guid.NewGuid().ToString("D") : databaseGeneration;
            var cursor = reset ? 0L : afterVisitId;

            var sql = $"""
                SELECT v.id, v.visit_time, u.url, {selectTitle}, {selectDuration}, {selectOriginator}, {selectSource}
                FROM visits v
                INNER JOIN urls u ON v.url = u.id
                {joinSource}
                WHERE v.id > $afterId
                ORDER BY v.id ASC
                LIMIT $limit
                """;

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$afterId", cursor);
            cmd.Parameters.AddWithValue("$limit", batchLimit);

            var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            var localVisits = new List<Visit>();
            var skippedSynced = 0;
            var skippedUnknown = 0;
            var maxId = cursor;
            string? lastTime = null, lastUrl = null;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var visitId = reader.GetInt64(0);
                var rawVisitTime = reader.GetInt64(1);
                var url = reader.IsDBNull(2) ? null : reader.GetString(2);
                var title = reader.IsDBNull(3) ? null : reader.GetString(3);
                long? durationUs = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                var originatorGuid = reader.IsDBNull(5) ? null : reader.GetString(5);
                int? visitSource = reader.IsDBNull(6) ? null : reader.GetInt32(6);

                var rawTimeStr = rawVisitTime.ToString(CultureInfo.InvariantCulture);
                if (visitId > maxId)
                {
                    maxId = visitId;
                    lastTime = rawTimeStr;
                    lastUrl = url;
                }

                var sourceType = ChromiumSourceClassifier.Classify(
                    hasOriginatorGuid,
                    originatorGuid,
                    hasVisitSourceTable,
                    visitSource);

                if (sourceType == VisitSourceType.Synced)
                {
                    skippedSynced++;
                    continue;
                }

                if (sourceType == VisitSourceType.Unknown)
                {
                    skippedUnknown++;
                    continue;
                }

                var visitedAtUtcUs = TimestampConverter.FromChromiumMicroseconds(rawVisitTime);
                var id = VisitIdGenerator.Generate(deviceId, profile.Browser, profile.ProfileId, generation, visitId);

                localVisits.Add(new Visit(
                    Id: id,
                    DeviceId: deviceId,
                    Browser: profile.Browser,
                    ProfileId: profile.ProfileId,
                    DatabaseGeneration: generation,
                    VisitId: visitId,
                    RawVisitTime: rawTimeStr,
                    VisitedAtUtcUs: visitedAtUtcUs,
                    Url: url,
                    Title: BrowserTitle.Clean(title),
                    Domain: QuerySanitizer.ExtractDomain(url),
                    DurationUs: durationUs,
                    SourceType: sourceType,
                    CreatedAtUtcUs: nowUtcUs,
                    DeletedAtUtcUs: null));
            }

            string? warning = skippedUnknown > 0
                ? $"Skipped {skippedUnknown} visit(s) with unverified source metadata."
                : null;

            var latestAnchor = lastTime is null ? null : HistoryCheckpoint.Create(maxId, lastTime, lastUrl, created);
            return new CollectionBatchResult(
                LocalVisits: localVisits,
                SkippedNonLocalCount: skippedSynced,
                SkippedUnknownSourceCount: skippedUnknown,
                ScannedMaxVisitId: maxId,
                LatestAnchor: latestAnchor,
                SchemaCompatible: true,
                WarningMessage: warning,
                ResetGeneration: reset ? generation : null);
        });
    }
}
