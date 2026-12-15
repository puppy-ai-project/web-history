namespace HistoryManager.Infrastructure.Turso;

/// <summary>Additive schema initialization; old visits retain NULL collector_version.</summary>
public static class TursoSchemaMigrator
{
    public static async Task InitializeAsync(ITursoPipelineClient client, Uri uri, string token, CancellationToken ct = default)
    {
        // The pipeline executes in order, including when visits is created on first use.
        var statements = TursoSchema.InitializeStatements.Select(sql => new TursoStatement(sql))
            .Append(new TursoStatement("PRAGMA table_info(visits)")).ToList();
        var results = await client.ExecutePipelineAsync(uri, token, statements, ct).ConfigureAwait(false);
        var schema = results[statements.Count - 1];
        await EnsureColumnAsync(client, uri, token, schema, "collector_version", "ALTER TABLE visits ADD COLUMN collector_version TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(client, uri, token, schema, "is_recoverable", "ALTER TABLE visits ADD COLUMN is_recoverable INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
    }

    private static async Task EnsureColumnAsync(ITursoPipelineClient client, Uri uri, string token, TursoExecuteResult schema, string column, string sql, CancellationToken ct)
    {
        if (HasColumn(schema, column)) return;
        try
        {
            await client.ExecutePipelineAsync(uri, token,
                [new TursoStatement(sql)], ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // A concurrent client may have completed the same additive migration.
            // Recheck; otherwise preserve the original error and stop initialization.
            var check = await client.ExecutePipelineAsync(uri, token, [new TursoStatement("PRAGMA table_info(visits)")], ct).ConfigureAwait(false);
            if (!HasColumn(check[0], column)) throw;
        }
    }

    private static bool HasColumn(TursoExecuteResult result, string column)
    {
        var nameIndex = result.Columns.ToList().FindIndex(name => string.Equals(name, "name", StringComparison.OrdinalIgnoreCase));
        if (nameIndex < 0) throw new InvalidOperationException("Unable to inspect visits schema columns.");
        return result.Rows.Any(row => row.Count > nameIndex && string.Equals(row[nameIndex], column, StringComparison.OrdinalIgnoreCase));
    }
}
