using System.Globalization;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace HistoryManager.Collectors.Chromium;

/// <summary>
/// Read-only Chromium history collector (Chrome / Edge / Brave).
/// - Uses SQLite BackupDatabase API to create a consistent WAL-safe temporary snapshot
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
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseGeneration);

        if (batchLimit <= 0) batchLimit = 200;

        var tempSnapshotPath = Path.Combine(
            Path.GetTempPath(),
            $"hm_snap_{Guid.NewGuid():N}.sqlite");

        try
        {
            await CreateConsistentSnapshotAsync(profile.HistoryFilePath, tempSnapshotPath, ct);

            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tempSnapshotPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());

            await conn.OpenAsync(ct);

            var visitsColumns = await GetTableColumnsAsync(conn, "visits", ct);
            var urlsColumns = await GetTableColumnsAsync(conn, "urls", ct);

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
            var visitSourceCols = await GetTableColumnsAsync(conn, "visit_source", ct);
            var hasVisitSourceTable = visitSourceCols.Contains("id") && visitSourceCols.Contains("source");

            var selectTitle = hasTitle ? "u.title" : "NULL AS title";
            var selectDuration = hasDuration ? "v.visit_duration" : "NULL AS visit_duration";
            var selectOriginator = hasOriginatorGuid ? "v.originator_cache_guid" : "NULL AS originator_cache_guid";
            var selectSource = hasVisitSourceTable ? "vs.source" : "NULL AS source";
            var joinSource = hasVisitSourceTable ? "LEFT JOIN visit_source vs ON vs.id = v.id" : string.Empty;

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
            cmd.Parameters.AddWithValue("$afterId", afterVisitId);
            cmd.Parameters.AddWithValue("$limit", batchLimit);

            var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            var localVisits = new List<Visit>();
            var skippedSynced = 0;
            var skippedUnknown = 0;
            var maxId = afterVisitId;
            CollectorAnchor? latestAnchor = null;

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
                    latestAnchor = new CollectorAnchor(visitId, rawTimeStr);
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
                var id = VisitIdGenerator.Generate(deviceId, profile.Browser, profile.ProfileId, databaseGeneration, visitId);

                localVisits.Add(new Visit(
                    Id: id,
                    DeviceId: deviceId,
                    Browser: profile.Browser,
                    ProfileId: profile.ProfileId,
                    DatabaseGeneration: databaseGeneration,
                    VisitId: visitId,
                    RawVisitTime: rawTimeStr,
                    VisitedAtUtcUs: visitedAtUtcUs,
                    Url: url,
                    Title: title,
                    Domain: QuerySanitizer.ExtractDomain(url),
                    DurationUs: durationUs,
                    SourceType: sourceType,
                    CreatedAtUtcUs: nowUtcUs,
                    DeletedAtUtcUs: null));
            }

            string? warning = skippedUnknown > 0
                ? $"Skipped {skippedUnknown} visit(s) with unverified source metadata."
                : null;

            return new CollectionBatchResult(
                LocalVisits: localVisits,
                SkippedNonLocalCount: skippedSynced,
                SkippedUnknownSourceCount: skippedUnknown,
                ScannedMaxVisitId: maxId,
                LatestAnchor: latestAnchor,
                SchemaCompatible: true,
                WarningMessage: warning);
        }
        finally
        {
            TryDeleteFile(tempSnapshotPath);
            TryDeleteFile(tempSnapshotPath + "-wal");
            TryDeleteFile(tempSnapshotPath + "-shm");
        }
    }

    private static async Task CreateConsistentSnapshotAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        try
        {
            var sourceCs = new SqliteConnectionStringBuilder
            {
                DataSource = sourcePath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 2,
                Pooling = false
            }.ToString();

            var destCs = new SqliteConnectionStringBuilder
            {
                DataSource = destPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            await using var sourceConn = new SqliteConnection(sourceCs);
            await using var destConn = new SqliteConnection(destCs);

            await sourceConn.OpenAsync(ct);
            await destConn.OpenAsync(ct);

            // SQLite Online Backup API safely captures WAL-committed pages without mutating source.
            sourceConn.BackupDatabase(destConn);
        }
        catch (SqliteException)
        {
            // Chrome on macOS/Windows often holds an exclusive lock (locking_mode=EXCLUSIVE).
            // Fall back to copying the main DB together with its -wal and -shm companion files
            // using FileShare.ReadWrite | FileShare.Delete (avoids .NET File.Copy's flock check).
            await CopyFileSharedAsync(sourcePath, destPath, ct);
            if (File.Exists(sourcePath + "-wal"))
                await CopyFileSharedAsync(sourcePath + "-wal", destPath + "-wal", ct);
            if (File.Exists(sourcePath + "-shm"))
                await CopyFileSharedAsync(sourcePath + "-shm", destPath + "-shm", ct);
        }
    }

    private static async Task CopyFileSharedAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        if (OperatingSystem.IsMacOS())
        {
            // On macOS, .NET FileStream still acquires advisory flock() which conflicts with Chrome's LOCK_EX.
            // /bin/cp uses POSIX open(O_RDONLY) without flock, safely reading the file while Chrome is running.
            var psi = new System.Diagnostics.ProcessStartInfo("/bin/cp")
            {
                UseShellExecute = false,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(sourcePath);
            psi.ArgumentList.Add(destPath);

            using var proc = System.Diagnostics.Process.Start(psi)
                ?? throw new IOException("Failed to start /bin/cp for snapshot.");
            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0)
            {
                var err = await proc.StandardError.ReadToEndAsync(ct);
                throw new IOException($"Snapshot copy failed: {err.Trim()}");
            }
            return;
        }

        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await src.CopyToAsync(dst, ct);
    }

    private static async Task<HashSet<string>> GetTableColumnsAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(1))
            {
                cols.Add(reader.GetString(1));
            }
        }
        return cols;
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to clean up temporary snapshot file.");
        }
    }
}
