namespace HistoryManager.Infrastructure.Turso;

/// <summary>Additive schema initialization; old visits retain NULL collector_version.</summary>
public static class TursoSchemaMigrator
{
    public static async Task InitializeAsync(ITursoPipelineClient client, Uri uri, string token, CancellationToken ct = default)
    {
        await client.ExecutePipelineAsync(uri, token,
            TursoSchema.InitializeStatements.Select(sql => new TursoStatement(sql)).ToList(), ct).ConfigureAwait(false);
        await EnsureColumnAsync(client, uri, token, "collector_version", "ALTER TABLE visits ADD COLUMN collector_version TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(client, uri, token, "is_recoverable", "ALTER TABLE visits ADD COLUMN is_recoverable INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
    }

    private static async Task EnsureColumnAsync(ITursoPipelineClient client, Uri uri, string token, string column, string sql, CancellationToken ct)
    {
        if (await HasColumnAsync(client, uri, token, column, ct).ConfigureAwait(false)) return;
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
            if (!await HasColumnAsync(client, uri, token, column, ct).ConfigureAwait(false)) throw;
        }
    }

    private static async Task<bool> HasColumnAsync(ITursoPipelineClient client, Uri uri, string token, string column, CancellationToken ct)
    {
        var results = await client.ExecutePipelineAsync(uri, token, [new TursoStatement("PRAGMA table_info(visits)")], ct).ConfigureAwait(false);
        var result = results.FirstOrDefault() ?? throw new InvalidOperationException("Unable to inspect visits schema.");
        var nameIndex = result.Columns.ToList().FindIndex(name => string.Equals(name, "name", StringComparison.OrdinalIgnoreCase));
        if (nameIndex < 0) throw new InvalidOperationException("Unable to inspect visits schema columns.");
        return result.Rows.Any(row => row.Count > nameIndex && string.Equals(row[nameIndex], column, StringComparison.OrdinalIgnoreCase));
    }
}
