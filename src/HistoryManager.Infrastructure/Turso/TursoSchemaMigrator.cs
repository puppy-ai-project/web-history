using HistoryManager.Core.Rules;

namespace HistoryManager.Infrastructure.Turso;

/// <summary>Additive schema initialization; old visits retain NULL collector_version.</summary>
public static class TursoSchemaMigrator
{
    public static async Task InitializeAsync(ITursoPipelineClient client, Uri uri, string token, CancellationToken ct = default, Action<long, long>? progress = null)
    {
        // The pipeline executes in order, including when visits is created on first use.
        var statements = TursoSchema.InitializeStatements.Select(sql => new TursoStatement(sql))
            .Append(new TursoStatement("CREATE TABLE IF NOT EXISTS hm_migrations (name TEXT PRIMARY KEY)"))
            .Append(new TursoStatement("SELECT 1 FROM hm_migrations WHERE name='visit_fingerprint_v1' AND EXISTS (SELECT 1 FROM sqlite_master WHERE type='index' AND name='uq_visits_fingerprint' AND tbl_name='visits')"))
            .Append(new TursoStatement("PRAGMA table_info(visits)")).ToList();
        var results = await client.ExecutePipelineAsync(uri, token, statements, ct).ConfigureAwait(false);
        var schema = results[statements.Count - 1];
        await EnsureColumnAsync(client, uri, token, schema, "collector_version", "ALTER TABLE visits ADD COLUMN collector_version TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(client, uri, token, schema, "is_recoverable", "ALTER TABLE visits ADD COLUMN is_recoverable INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(client, uri, token, schema, "visit_fingerprint", "ALTER TABLE visits ADD COLUMN visit_fingerprint TEXT", ct);
        if (results[^2].Rows.Count != 0 && HasColumn(schema, "visit_fingerprint")) return;

        // Only mark completion after every batch has been acknowledged.
        await BackfillAsync(client, uri, token, ct, progress);
        await client.ExecutePipelineAsync(uri, token,
            [new TursoStatement("INSERT OR IGNORE INTO hm_migrations(name) VALUES ('visit_fingerprint_v1')")], ct);
    }

    private static async Task BackfillAsync(ITursoPipelineClient client, Uri uri, string token, CancellationToken ct, Action<long, long>? progress)
    {
        const int limit = 400;
        long total = 0, done = 0;
        const string select = """
            SELECT id, device_id, browser, profile_id, raw_visit_time, url FROM visits
            WHERE visit_fingerprint IS NULL AND (url IS NOT NULL OR deleted_at IS NULL)
            """;
        if (progress != null)
        {
            var count = await client.ExecutePipelineAsync(uri, token,
                [new TursoStatement("SELECT COUNT(*) FROM visits WHERE visit_fingerprint IS NULL AND (url IS NOT NULL OR deleted_at IS NULL)")], ct);
            total = long.Parse(count[0].Rows[0][0]!, System.Globalization.CultureInfo.InvariantCulture);
            if (total > 0) progress(0, total);
        }
        var write = new TursoStatement("CREATE UNIQUE INDEX IF NOT EXISTS uq_visits_fingerprint ON visits(visit_fingerprint)");
        var read = new TursoStatement($"{select} ORDER BY id LIMIT {limit}");
        while (true)
        {
            var results = await client.ExecutePipelineAsync(uri, token, [write, read], ct);
            if (total > 0 && done > 0) progress?.Invoke(done, total);
            var rows = results[1].Rows;
            if (rows.Count == 0) return;

            // Keep existing duplicate rows and their references. One row owns the unique key.
            var args = new List<TursoArg>(rows.Count * 2);
            foreach (var row in rows)
            {
                args.Add(TursoArg.Text(row[0]));
                args.Add(TursoArg.Text(VisitFingerprint.Generate(row[1]!, row[2]!, row[3]!, row[4]!, row[5])));
            }
            var values = string.Join(",", Enumerable.Repeat("(?,?)", rows.Count));
            write = new TursoStatement($"""
                WITH batch(visit_key, fingerprint) AS (VALUES {values})
                UPDATE OR IGNORE visits SET visit_fingerprint = batch.fingerprint
                FROM batch WHERE visits.id = batch.visit_key AND visits.visit_fingerprint IS NULL
                """, args);
            done += rows.Count;
            if (rows.Count < limit)
            {
                await client.ExecutePipelineAsync(uri, token, [write], ct);
                if (total > 0) progress?.Invoke(done, total);
                return;
            }
            read = new TursoStatement($"{select} AND id > ? ORDER BY id LIMIT {limit}", [TursoArg.Text(rows[^1][0])]);
        }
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
