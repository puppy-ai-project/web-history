using HistoryManager.Collectors.Chromium;
using HistoryManager.Infrastructure.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Infrastructure.Turso;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HistoryManager.Tests;

public class TrashIntegrationTests
{
    [Fact]
    public async Task ReusedTailIdRescansWithoutDuplicatingRetainedVisitsAndResumesIncrementally()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm_reuse_{Guid.NewGuid():N}.sqlite");
        try
        {
            await ChromiumCollectorTests.CreateChromiumFixtureAsync(path);
            await using var browser = new SqliteConnection($"Data Source={path};Pooling=False");
            await browser.OpenAsync();
            await using var edit = browser.CreateCommand();
            await using var db = new SqliteConnection("Data Source=:memory:");
            await db.OpenAsync();
            var client = new SqliteClient(db);
            var connection = new Connection();
            var devices = new TursoDeviceRepository(client, connection);
            var repo = new TursoHistoryRepository(client, connection, devices);
            await repo.InitializeSchemaAsync();
            await using var check = db.CreateCommand();
            check.CommandText = "INSERT INTO devices (id,name,platform,created_at,updated_at) VALUES ('d','test','macos',1,1)";
            await check.ExecuteNonQueryAsync();
            var sync = new HistorySyncOrchestrator(devices, repo, new CollectorVersionTests.MemoryQueue(),
                NullLogger<HistorySyncOrchestrator>.Instance);
            var profile = new BrowserProfileInfo("chrome", "p", "test", path, true);
            var collector = new ChromiumHistoryCollector("chrome", NullLogger<ChromiumHistoryCollector>.Instance);
            async Task<long> Scan() => (await sync.SyncProfileAsync("d", profile, collector, batchSize: 2)).FinalLastVisitId;
            Assert.Equal(3, await Scan());
            check.CommandText = "SELECT count(*) FROM visits";
            Assert.Equal(2L, await check.ExecuteScalarAsync());

            // Reuse the tail ID and overtake the saved cursor between two scans.
            edit.CommandText = """
                DELETE FROM visits WHERE id=3;
                INSERT INTO visits VALUES (3,10,13380163330000000,0,''),(4,10,13380163340000000,0,'');
                """;
            await edit.ExecuteNonQueryAsync();
            Assert.Equal(4, await Scan());
            Assert.Equal(4L, await check.ExecuteScalarAsync());
            check.CommandText = "SELECT count(*) FROM visits WHERE visit_id=1";
            Assert.Equal(1L, await check.ExecuteScalarAsync());
            check.CommandText = "SELECT count(DISTINCT database_generation) FROM visits WHERE visit_id=3";
            Assert.Equal(2L, await check.ExecuteScalarAsync());
            var checkpoint = (await devices.GetAsync("d"))!.CollectorsJson;
            Assert.Equal(4, await Scan());
            Assert.Equal(checkpoint, (await devices.GetAsync("d"))!.CollectorsJson);
            edit.CommandText = "INSERT INTO visits VALUES (5,10,13380163350000000,0,'')";
            await edit.ExecuteNonQueryAsync();
            Assert.Equal(5, await Scan());
            check.CommandText = "SELECT count(*) FROM visits";
            Assert.Equal(5L, await check.ExecuteScalarAsync());
            check.CommandText = "SELECT count(DISTINCT database_generation) FROM visits";
            Assert.Equal(2L, await check.ExecuteScalarAsync());
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task LegacyRowsAndTrashDeduplicateAcrossGenerationsAndBatches()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        var client = new SqliteClient(db);
        var connection = new Connection();
        var devices = new TursoDeviceRepository(client, connection);
        var repo = new TursoHistoryRepository(client, connection, devices);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = TursoSchema.InitializeStatements[0];
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = TursoSchema.InitializeStatements[1].Replace("visit_fingerprint TEXT,", "");
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = """
            INSERT INTO devices (id,name,platform,created_at,updated_at) VALUES ('d','test','macos',1,1);
            WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<405)
            INSERT INTO visits (id,device_id,browser,profile_id,database_generation,visit_id,raw_visit_time,visited_at,url,created_at)
            SELECT 'old'||n,'d','chrome','p','g',n,CAST(n AS TEXT),n,'https://example.com',1 FROM numbers;
            INSERT INTO visits (id,device_id,browser,profile_id,database_generation,visit_id,raw_visit_time,visited_at,url,created_at)
            VALUES ('copy','d','chrome','p','other',10,'10',10,'https://example.com',1);
            UPDATE visits SET deleted_at=10, is_recoverable=1 WHERE id='old1';
            """;
        await cmd.ExecuteNonQueryAsync();
        client.FailOnBackfill = 2;
        var updates = new List<(long, long)>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.InitializeSchemaAsync(
            migrationProgress: (done, total) => updates.Add((done, total))));
        Assert.Equal((0L, 406L), Assert.Single(updates));
        cmd.CommandText = "SELECT count(*) FROM hm_migrations WHERE name='visit_fingerprint_v1'";
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
        await repo.InitializeSchemaAsync(migrationProgress: (done, total) => updates.Add((done, total)));
        Assert.True(updates[^1].Item1 > 0);
        Assert.Equal(updates[^1].Item2, updates[^1].Item1);
        Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        var reads = client.BackfillReads;
        await repo.InitializeSchemaAsync();
        Assert.Equal(reads, client.BackfillReads);
        cmd.CommandText = "SELECT count(DISTINCT visit_fingerprint) FROM visits";
        Assert.Equal(405L, await cmd.ExecuteScalarAsync());
        cmd.CommandText = "SELECT count(*) FROM visits";
        Assert.Equal(406L, await cmd.ExecuteScalarAsync());

        var visit = new Visit("new", "d", "chrome", "p", "reset", 99, "1", 1, "https://example.com",
            "new title", "example.com", null, VisitSourceType.Local, 2, null);
        var state = new CollectorProfileState("p", "reset", 101, 2, true, null);
        await repo.CommitCollectorBatchAsync("d", "chrome", "p", state, [
            visit, visit with { Id = "again", VisitId = 100, RawVisitTime = "2" },
            visit with { Id = "fresh", VisitId = 101, RawVisitTime = "406" }]);
        Assert.Equal(407L, await cmd.ExecuteScalarAsync());
        Assert.Contains("reset", (await devices.GetAsync("d"))!.CollectorsJson);
        cmd.CommandText = "SELECT id FROM visits WHERE is_recoverable=1";
        Assert.Equal("old1", await cmd.ExecuteScalarAsync());
        await repo.DeletePermanentlyAsync(["old1"]);
        await repo.CommitCollectorBatchAsync("d", "chrome", "p", state, [visit]);
        cmd.CommandText = "SELECT count(*) FROM visits";
        Assert.Equal(407L, await cmd.ExecuteScalarAsync());
        cmd.CommandText = "SELECT id FROM visits WHERE raw_visit_time='406'";
        Assert.Equal("fresh", await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task FailedBatchMoveDoesNotPartiallyDelete()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        var client = new SqliteClient(db);
        var connection = new Connection();
        var repo = new TursoHistoryRepository(client, connection, new TursoDeviceRepository(client, connection));
        await repo.InitializeSchemaAsync();
        await using (var seed = db.CreateCommand())
        {
            seed.CommandText = "INSERT INTO devices (id,name,platform,created_at,updated_at) VALUES ('d','test','macos',1,1); INSERT INTO visits (id,device_id,browser,profile_id,database_generation,visit_id,raw_visit_time,visited_at,created_at) VALUES ('a','d','chrome','p','g',1,'1',1,1),('b','d','chrome','p','g',2,'2',2,1)";
            await seed.ExecuteNonQueryAsync();
        }
        client.FailAfterFirst = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SoftDeleteAsync(["a", "b"], 10));
        await using var check = db.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM visits WHERE deleted_at IS NOT NULL";
        Assert.Equal(0L, await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task TrashCanRestoreAndPermanentDeletionRetainsTombstoneAgainstRescan()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        var client = new SqliteClient(db);
        var connection = new Connection();
        var repo = new TursoHistoryRepository(client, connection, new TursoDeviceRepository(client, connection));
        await repo.InitializeSchemaAsync();
        await using (var seed = db.CreateCommand())
        {
            seed.CommandText = "INSERT INTO devices (id,name,platform,created_at,updated_at) VALUES ('d','test','macos',1,1); INSERT INTO visits (id,device_id,browser,profile_id,database_generation,visit_id,raw_visit_time,visited_at,url,title,domain,created_at) VALUES ('v','d','chrome','p','g',1,'1',10,'https://example.com','Example','example.com',1)";
            await seed.ExecuteNonQueryAsync();
        }
        var pageQuery = new HistoryQuery(Cursor: new HistoryCursor(100, "z"), Trash: true);
        await repo.SoftDeleteAsync(["v"], 20);
        var trashed = await repo.QueryAsync(pageQuery);
        Assert.Equal("https://example.com", Assert.Single(trashed.Items).Url);
        Assert.Single((await repo.QueryAsync(pageQuery with { DeletedFromUtcUs = 20, DeletedBeforeUtcUs = 21 })).Items);
        Assert.Empty((await repo.QueryAsync(pageQuery with { DeletedBeforeUtcUs = 20 })).Items);
        Assert.Empty((await repo.QueryAsync(pageQuery with { DeletedFromUtcUs = 21 })).Items);
        Assert.Empty((await repo.QueryAsync(pageQuery with { Trash = false })).Items);
        await repo.RestoreAsync(["v"]);
        Assert.Empty((await repo.QueryAsync(pageQuery)).Items);
        Assert.Equal("Example", Assert.Single((await repo.QueryAsync(pageQuery with { Trash = false })).Items).Title);
        await repo.SoftDeleteAsync(["v"], 30);
        await repo.DeletePermanentlyAsync(["v"]);
        await repo.RestoreAsync(["v"]);
        Assert.Empty((await repo.QueryAsync(pageQuery)).Items);
        Assert.Empty((await repo.QueryAsync(pageQuery with { Trash = false })).Items);
        await using var retry = db.CreateCommand();
        retry.CommandText = "INSERT INTO visits (id,device_id,browser,profile_id,database_generation,visit_id,raw_visit_time,visited_at,url,created_at) VALUES ('v','d','chrome','p','g',1,'1',10,'https://example.com',1) ON CONFLICT DO NOTHING";
        Assert.Equal(0, await retry.ExecuteNonQueryAsync());
        retry.CommandText = "SELECT url IS NULL AND title IS NULL AND deleted_at IS NOT NULL AND is_recoverable = 0 FROM visits WHERE id = 'v'";
        Assert.Equal(1L, await retry.ExecuteScalarAsync());
    }

    private sealed class Connection : ITursoConnectionProvider
    {
        public Task<(Uri PipelineUri, string AuthToken)> GetConnectionAsync(CancellationToken ct = default) => Task.FromResult((new Uri("https://example.invalid"), "test"));
    }

    internal static SqliteCommand CreateCommand(SqliteConnection db, TursoStatement statement)
    {
        var command = db.CreateCommand();
        var index = 0;
        var sql = new System.Text.StringBuilder();
        foreach (var c in statement.Sql)
        {
            if (c == '?')
            {
                var parameter = "$p" + index;
                sql.Append(parameter);
                var arg = statement.Args![index++];
                command.Parameters.AddWithValue(parameter, arg.Type == "integer" ? long.Parse((string)arg.Value!) : arg.Value ?? DBNull.Value);
            }
            else sql.Append(c);
        }
        command.CommandText = sql.ToString();
        return command;
    }

    private sealed class SqliteClient(SqliteConnection db) : ITursoPipelineClient
    {
        public int BackfillReads { get; private set; }
        public int FailOnBackfill { get; set; }
        public bool FailAfterFirst { get; set; }
        public async Task<IReadOnlyList<TursoExecuteResult>> ExecutePipelineAsync(Uri uri, string token, IReadOnlyList<TursoStatement> statements, CancellationToken ct = default)
        {
            var results = new List<TursoExecuteResult>();
            foreach (var statement in statements)
            {
                if (statement.Sql.StartsWith("SELECT id, device_id", StringComparison.Ordinal)
                    && statement.Sql.Contains("visit_fingerprint IS NULL") && ++BackfillReads == FailOnBackfill)
                    throw new InvalidOperationException("Interrupted backfill");
                await using var command = CreateCommand(db, statement);
                await using var reader = await command.ExecuteReaderAsync(ct);
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
                var rows = new List<IReadOnlyList<string?>>();
                while (await reader.ReadAsync(ct)) rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).ToArray());
                results.Add(new TursoExecuteResult(columns, rows, 0));
            }
            return results;
        }
        public async Task ExecuteTransactionAsync(Uri uri, string token, IReadOnlyList<TursoStatement> statements, CancellationToken ct = default)
        {
            await using var transaction = await db.BeginTransactionAsync(ct);
            var completed = 0;
            foreach (var statement in statements)
            {
                if (FailAfterFirst && completed == 1) throw new InvalidOperationException("Synthetic transaction failure");
                await using var command = CreateCommand(db, statement);
                command.Transaction = (SqliteTransaction)transaction;
                await command.ExecuteNonQueryAsync(ct);
                completed++;
            }
            await transaction.CommitAsync(ct);
        }
    }
}
