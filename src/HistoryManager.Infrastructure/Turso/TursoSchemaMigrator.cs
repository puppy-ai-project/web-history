namespace HistoryManager.Infrastructure.Turso;

/// <summary>Additive schema initialization; old visits retain NULL collector_version.</summary>
public static class TursoSchemaMigrator
{
    public static async Task InitializeAsync(ITursoPipelineClient client, Uri uri, string token, CancellationToken ct = default)
    {
        await client.ExecutePipelineAsync(uri, token,
            TursoSchema.InitializeStatements.Select(sql => new TursoStatement(sql)).ToList(), ct).ConfigureAwait(false);
        if (await HasCollectorVersionAsync(client, uri, token, ct).ConfigureAwait(false)) return;
        try
        {
            await client.ExecutePipelineAsync(uri, token,
                [new TursoStatement("ALTER TABLE visits ADD COLUMN collector_version TEXT")], ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // A concurrent client may have completed the same additive migration.
            // Recheck; otherwise preserve the original error and stop initialization.
            if (!await HasCollectorVersionAsync(client, uri, token, ct).ConfigureAwait(false)) throw;
        }
    }

    private static async Task<bool> HasCollectorVersionAsync(ITursoPipelineClient client, Uri uri, string token, CancellationToken ct)
    {
        var results = await client.ExecutePipelineAsync(uri, token, [new TursoStatement("PRAGMA table_info(visits)")], ct).ConfigureAwait(false);
        var result = results.FirstOrDefault() ?? throw new InvalidOperationException("Unable to inspect visits schema.");
        var nameIndex = result.Columns.ToList().FindIndex(name => string.Equals(name, "name", StringComparison.OrdinalIgnoreCase));
        if (nameIndex < 0) throw new InvalidOperationException("Unable to inspect visits schema columns.");
        return result.Rows.Any(row => row.Count > nameIndex && string.Equals(row[nameIndex], "collector_version", StringComparison.OrdinalIgnoreCase));
    }
}
