using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Infrastructure.Turso;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HistoryManager.Tests;

public class TrashIntegrationTests
{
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

    private sealed class SqliteClient(SqliteConnection db) : ITursoPipelineClient
    {
        public bool FailAfterFirst { get; set; }
        private SqliteCommand Command(TursoStatement statement)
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
        public async Task<IReadOnlyList<TursoExecuteResult>> ExecutePipelineAsync(Uri uri, string token, IReadOnlyList<TursoStatement> statements, CancellationToken ct = default)
        {
            var results = new List<TursoExecuteResult>();
            foreach (var statement in statements)
            {
                await using var command = Command(statement);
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
                await using var command = Command(statement);
                command.Transaction = (SqliteTransaction)transaction;
                await command.ExecuteNonQueryAsync(ct);
                completed++;
            }
            await transaction.CommitAsync(ct);
        }
    }
}
