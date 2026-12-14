using HistoryManager.Collectors.Chromium;
using HistoryManager.Collectors.Firefox;
using HistoryManager.Collectors.Safari;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HistoryManager.Collectors;

internal static class SnapshotHelper
{
    public static Task<long> CountRemainingAsync(string sourcePath, string sql, long afterVisitId, ILogger logger, CancellationToken ct) =>
        ReadAsync<long>(sourcePath, logger, ct, async conn =>
        {
            await using var command = conn.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$afterId", afterVisitId);
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
        });

    public static async Task<T> ReadAsync<T>(string sourcePath, ILogger logger, CancellationToken ct, Func<SqliteConnection, Task<T>> query)
    {
        async Task<T> ReadFileAsync(string path)
        {
            ct.ThrowIfCancellationRequested();
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                DefaultTimeout = 1,
                Pooling = false
            }.ToString());
            await conn.OpenAsync(ct);
            // Keep schema probes and rows on one committed view, including WAL.
            // Closing this unpooled connection ends the read transaction on every exit.
            await using var begin = conn.CreateCommand();
            begin.CommandText = "BEGIN DEFERRED";
            await begin.ExecuteNonQueryAsync(ct);
            return await query(conn);
        }

        try { return await ReadFileAsync(sourcePath); }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 8 or 10 or 14)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogDebug("Direct history read unavailable (SQLite {Code}); using snapshot.", ex.SqliteErrorCode);
        }

        var path = Path.Combine(Path.GetTempPath(), $"hm_snap_{Guid.NewGuid():N}.sqlite");
        try
        {
            await CreateSnapshotAsync(sourcePath, path, ct);
            return await ReadFileAsync(path);
        }
        finally { CleanupSnapshot(path, logger); }
    }

    public static async Task CreateSnapshotAsync(string sourcePath, string destPath, CancellationToken ct)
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
            sourceConn.BackupDatabase(destConn);
        }
        catch (SqliteException)
        {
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

    public static async Task<HashSet<string>> GetTableColumnsAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(1))
                cols.Add(reader.GetString(1));
        }
        return cols;
    }

    public static void CleanupSnapshot(string path, ILogger logger)
    {
        foreach (var f in new[] { path, path + "-wal", path + "-shm" })
        {
            try { if (File.Exists(f)) File.Delete(f); }
            catch (Exception ex) { logger.LogDebug(ex, "Failed to clean up temp snapshot."); }
        }
    }
}

public sealed class MultiBrowserDiscovery : IBrowserDiscovery
{
    private readonly IReadOnlyList<IBrowserDiscovery> _discoverers;

    public MultiBrowserDiscovery()
        : this([new ChromiumBrowserDiscovery(), new FirefoxBrowserDiscovery(), new SafariBrowserDiscovery()])
    {
    }

    public MultiBrowserDiscovery(IReadOnlyList<IBrowserDiscovery> discoverers)
    {
        _discoverers = discoverers;
    }

    public async Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default)
    {
        var all = new List<BrowserProfileInfo>();
        foreach (var d in _discoverers)
        {
            var found = await d.DiscoverProfilesAsync(ct);
            all.AddRange(found);
        }
        return all;
    }
}

public static class BrowserCollectorFactory
{
    public static IHistoryCollector Create(string browserName)
    {
        return browserName.ToLowerInvariant() switch
        {
            "firefox" => new FirefoxHistoryCollector(NullLogger<FirefoxHistoryCollector>.Instance),
            "safari" => new SafariHistoryCollector(NullLogger<SafariHistoryCollector>.Instance),
            _ => new ChromiumHistoryCollector(browserName.ToLowerInvariant(), NullLogger<ChromiumHistoryCollector>.Instance)
        };
    }
}
