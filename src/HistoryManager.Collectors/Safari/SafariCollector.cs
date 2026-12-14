using System.Globalization;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace HistoryManager.Collectors.Safari;

/// <summary>
/// Discovers Safari History.db on macOS (~/Library/Safari/History.db).
/// Requires Full Disk Access; reports inaccessible without bypassing OS restrictions.
/// </summary>
public sealed class SafariBrowserDiscovery : IBrowserDiscovery
{
    private readonly string? _historyPathOverride;

    public SafariBrowserDiscovery(string? historyPathOverride = null)
    {
        _historyPathOverride = historyPathOverride;
    }

    public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default)
    {
        var results = new List<BrowserProfileInfo>();
        if (_historyPathOverride is null && !OperatingSystem.IsMacOS())
            return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);

        var path = _historyPathOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Safari", "History.db");

        var accessible = true;
        string? reason = null;
        try
        {
            // First enumerate ~/Library/Safari (POSIX opendir) to trigger macOS TCC's
            // Full Disk Access check so the OS registers HistoryManager.app in the list.
            var safariDir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(safariDir))
            {
                using var enumerator = Directory.EnumerateFileSystemEntries(safariDir).GetEnumerator();
                _ = enumerator.MoveNext();
            }

            // Do NOT gate with File.Exists(path) first: on macOS without Full Disk Access,
            // File.Exists() swallows EPERM and returns false.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);
        }
        catch (DirectoryNotFoundException)
        {
            return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);
        }
        catch (UnauthorizedAccessException)
        {
            accessible = false;
            reason = "需要 macOS 完全磁盘访问权限才能读取 Safari 历史";
        }
        catch (IOException)
        {
            // Safari running lock; readable via snapshot
            accessible = true;
        }

        results.Add(new BrowserProfileInfo(
            Browser: "safari",
            ProfileId: "Default",
            DisplayName: "Safari",
            HistoryFilePath: path,
            IsAccessible: accessible,
            InaccessibleReason: reason));

        return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);
    }
}

/// <summary>
/// Read-only Safari History.db collector (macOS).
/// Converts Core Data 2001-epoch seconds (+978307200) to Unix UTC microseconds while preserving raw float string.
/// </summary>
public sealed class SafariHistoryCollector : IHistoryCollector, IHistoryCollectionEstimator
{
    private readonly ILogger<SafariHistoryCollector> _logger;

    public string BrowserName => "safari";

    public Task<long> CountRemainingAsync(BrowserProfileInfo profile, long afterVisitId, CancellationToken ct = default) =>
        SnapshotHelper.CountRemainingAsync(profile.HistoryFilePath, "SELECT COUNT(*) FROM history_visits v INNER JOIN history_items i ON v.history_item = i.id WHERE v.id > $afterId", afterVisitId, _logger, ct);

    public SafariHistoryCollector(ILogger<SafariHistoryCollector> logger)
    {
        _logger = logger;
    }

    public async Task<CollectionBatchResult> CollectIncrementalAsync(
        string deviceId,
        BrowserProfileInfo profile,
        string databaseGeneration,
        long afterVisitId,
        int batchLimit,
        CancellationToken ct = default)
    {
        if (batchLimit <= 0) batchLimit = 200;
        var tempPath = Path.Combine(Path.GetTempPath(), $"hm_safari_{Guid.NewGuid():N}.sqlite");

        try
        {
            await SnapshotHelper.CreateSnapshotAsync(profile.HistoryFilePath, tempPath, ct);

            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await conn.OpenAsync(ct);

            var visitsCols = await SnapshotHelper.GetTableColumnsAsync(conn, "history_visits", ct);
            var itemsCols = await SnapshotHelper.GetTableColumnsAsync(conn, "history_items", ct);

            if (!visitsCols.Contains("id") || !visitsCols.Contains("history_item") || !visitsCols.Contains("visit_time") ||
                !itemsCols.Contains("id") || !itemsCols.Contains("url"))
            {
                return new CollectionBatchResult([], 0, 0, afterVisitId, null, false,
                    "Safari History.db schema is missing required columns.");
            }

            var selectTitle = visitsCols.Contains("title") ? "v.title" : "NULL AS title";
            var selectOrigin = visitsCols.Contains("origin") ? "v.origin" : "0 AS origin";

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT v.id, v.visit_time, i.url, {selectTitle}, {selectOrigin}
                FROM history_visits v
                INNER JOIN history_items i ON v.history_item = i.id
                WHERE v.id > $afterId
                ORDER BY v.id ASC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$afterId", afterVisitId);
            cmd.Parameters.AddWithValue("$limit", batchLimit);

            var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            var visits = new List<Visit>();
            var skippedSynced = 0;
            var maxId = afterVisitId;
            CollectorAnchor? anchor = null;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var visitId = reader.GetInt64(0);
                var rawSeconds = reader.IsDBNull(1) ? 0.0 : reader.GetDouble(1);
                var url = reader.IsDBNull(2) ? null : reader.GetString(2);
                var title = reader.IsDBNull(3) ? null : reader.GetString(3);
                var origin = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);

                var rawStr = rawSeconds.ToString("R", CultureInfo.InvariantCulture);
                if (visitId > maxId)
                {
                    maxId = visitId;
                    anchor = new CollectorAnchor(visitId, rawStr);
                }

                // In Safari History.db, origin == 0 is local, non-zero (e.g. 1) is iCloud synced.
                if (origin != 0)
                {
                    skippedSynced++;
                    continue;
                }

                var id = VisitIdGenerator.Generate(deviceId, "safari", profile.ProfileId, databaseGeneration, visitId);
                visits.Add(new Visit(
                    Id: id,
                    DeviceId: deviceId,
                    Browser: "safari",
                    ProfileId: profile.ProfileId,
                    DatabaseGeneration: databaseGeneration,
                    VisitId: visitId,
                    RawVisitTime: rawStr,
                    VisitedAtUtcUs: TimestampConverter.FromSafariSeconds(rawSeconds),
                    Url: url,
                    Title: title,
                    Domain: QuerySanitizer.ExtractDomain(url),
                    DurationUs: null,
                    SourceType: VisitSourceType.Local,
                    CreatedAtUtcUs: nowUtcUs,
                    DeletedAtUtcUs: null));
            }

            return new CollectionBatchResult(visits, skippedSynced, 0, maxId, anchor, true);
        }
        finally
        {
            SnapshotHelper.CleanupSnapshot(tempPath, _logger);
        }
    }
}
