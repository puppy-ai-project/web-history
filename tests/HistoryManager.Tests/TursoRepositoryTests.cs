using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Turso;
using Xunit;

namespace HistoryManager.Tests;

public sealed class TursoRepositoryTests
{
    [Fact]
    public async Task HistoryRepository_QueryAsync_UsesCursorPaginationAndEscapesLike()
    {
        var fakeClient = new RecordingTursoClient();
        fakeClient.EnqueuePipelineResult(new TursoExecuteResult(
            Columns: ["id", "device_id", "browser", "profile_id", "database_generation", "visit_id", "raw_visit_time", "visited_at", "url", "title", "domain", "duration_us", "source_type", "created_at", "deleted_at"],
            Rows:
            [
                ["v1", "d1", "chrome", "p1", "g1", "10", "13400", "2000", "https://a.com", "100%_test", "a.com", null, "local", "2001", null],
                ["v2", "d1", "chrome", "p1", "g1", "9", "13399", "1900", "https://b.com", "second", "b.com", null, "local", "1901", null]
            ],
            AffectedRowCount: 0));

        var connProvider = new StaticConnectionProvider();
        var deviceRepo = new TursoDeviceRepository(fakeClient, connProvider);
        var historyRepo = new TursoHistoryRepository(fakeClient, connProvider, deviceRepo);

        var page = await historyRepo.QueryAsync(new HistoryQuery(
            SearchText: "100%_test",
            Cursor: new HistoryCursor(3000, "v0"),
            Limit: 1));

        Assert.True(page.HasMore);
        Assert.Single(page.Items);
        Assert.Equal("v1", page.Items[0].Id);
        Assert.NotNull(page.NextCursor);
        Assert.Equal(2000, page.NextCursor.VisitedAtUtcUs);
        Assert.Equal("v1", page.NextCursor.Id);

        var sentStmt = fakeClient.LastPipelineStatements![0];
        Assert.Contains("deleted_at IS NULL", sentStmt.Sql);
        Assert.Contains("ESCAPE '\\'", sentStmt.Sql);
        Assert.Contains(sentStmt.Args!, a => a.Value?.ToString() == @"%100\%\_test%");
    }

    [Fact]
    public async Task HistoryRepository_CommitCollectorBatch_InsertsVisitsAndUpdatesCheckpointInOneTransaction()
    {
        var fakeClient = new RecordingTursoClient();
        // First call: DeviceRepository.GetAsync
        fakeClient.EnqueuePipelineResult(new TursoExecuteResult(
            Columns: ["id", "name", "platform", "collectors", "schema_version", "created_at", "updated_at", "last_seen_at", "disabled_at"],
            Rows: [["d1", "My Mac", "macos", "{}", "1", "100", "100", "100", null]],
            AffectedRowCount: 0));

        var connProvider = new StaticConnectionProvider();
        var deviceRepo = new TursoDeviceRepository(fakeClient, connProvider);
        var historyRepo = new TursoHistoryRepository(fakeClient, connProvider, deviceRepo);

        var visit = new Visit("v1", "d1", "chrome", "p1", "g1", 10, "13400", 2000, "https://example.com", "Ex", "example.com", 500, VisitSourceType.Local, 2001, null, "prod-v0.2.8");
        var state = new CollectorProfileState("p1", "g1", 10, 2001, true, new CollectorAnchor(10, "13400"));

        await historyRepo.CommitCollectorBatchAsync("d1", "chrome", "p1", state, [visit]);

        Assert.NotNull(fakeClient.LastTransactionStatements);
        Assert.Equal(2, fakeClient.LastTransactionStatements.Count);
        Assert.Contains("ON CONFLICT DO NOTHING", fakeClient.LastTransactionStatements[0].Sql);
        Assert.Contains("collector_version", fakeClient.LastTransactionStatements[0].Sql);
        Assert.Equal("prod-v0.2.8", fakeClient.LastTransactionStatements[0].Args!.Last().Value);
        Assert.Contains("UPDATE devices SET collectors = ?", fakeClient.LastTransactionStatements[1].Sql);
    }

    [Fact]
    public async Task HistoryRepository_SoftDeleteRetainsContentAndPermanentDeleteScrubsIt()
    {
        var fakeClient = new RecordingTursoClient();
        var connProvider = new StaticConnectionProvider();
        var deviceRepo = new TursoDeviceRepository(fakeClient, connProvider);
        var historyRepo = new TursoHistoryRepository(fakeClient, connProvider, deviceRepo);

        var count = await historyRepo.SoftDeleteAsync(["v1", "v2"], deletedAtUtcUs: 9999);

        Assert.Equal(2, count);
        Assert.NotNull(fakeClient.LastTransactionStatements);
        Assert.Equal(2, fakeClient.LastTransactionStatements.Count);
        Assert.All(fakeClient.LastTransactionStatements, s =>
        {
            Assert.Contains("SET deleted_at = ?, is_recoverable = 1", s.Sql);
            Assert.Contains("deleted_at IS NULL", s.Sql);
        });
        await historyRepo.RestoreAsync(["v1"]);
        Assert.Contains("deleted_at = NULL, is_recoverable = 0", Assert.Single(fakeClient.LastTransactionStatements!).Sql);
        await historyRepo.DeletePermanentlyAsync(["v2"]);
        var permanent = Assert.Single(fakeClient.LastTransactionStatements!).Sql;
        Assert.Contains("url = NULL, title = NULL, domain = NULL, duration_us = NULL", permanent);
        Assert.Contains("is_recoverable = 0", permanent);
        Assert.Contains("deleted_at IS NOT NULL", permanent);
    }

    [Fact]
    public async Task InstallationIdentityService_PersistsStableUuidAcrossCalls()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"hm_settings_{Guid.NewGuid():N}.json");
        try
        {
            var store = new JsonConnectionSettingsStore(tempFile);
            var fakeClient = new RecordingTursoClient();
            var deviceRepo = new TursoDeviceRepository(fakeClient, new StaticConnectionProvider());
            var service = new InstallationIdentityService(store, deviceRepo, new Platform.DefaultWindowPlatform(PlatformKind.MacOS));

            var (id1, name1) = await service.GetOrCreateLocalIdentityAsync("Work Mac");
            var (id2, name2) = await service.GetOrCreateLocalIdentityAsync();

            Assert.False(string.IsNullOrWhiteSpace(id1));
            Assert.Equal(id1, id2);
            Assert.Equal("Work Mac", name1);
            Assert.Equal("Work Mac", name2);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private sealed class StaticConnectionProvider : ITursoConnectionProvider
    {
        public Task<(Uri PipelineUri, string AuthToken)> GetConnectionAsync(CancellationToken ct = default)
            => Task.FromResult((new Uri("https://example.turso.io/v2/pipeline"), "test-token"));
    }

    private sealed class RecordingTursoClient : ITursoPipelineClient
    {
        private readonly Queue<TursoExecuteResult> _queuedResults = new();
        public IReadOnlyList<TursoStatement>? LastPipelineStatements { get; private set; }
        public IReadOnlyList<TursoStatement>? LastTransactionStatements { get; private set; }

        public void EnqueuePipelineResult(TursoExecuteResult result) => _queuedResults.Enqueue(result);

        public Task<IReadOnlyList<TursoExecuteResult>> ExecutePipelineAsync(
            Uri pipelineUri,
            string authToken,
            IReadOnlyList<TursoStatement> statements,
            CancellationToken ct = default)
        {
            LastPipelineStatements = statements;
            var res = _queuedResults.Count > 0
                ? _queuedResults.Dequeue()
                : new TursoExecuteResult([], [], 0);
            return Task.FromResult<IReadOnlyList<TursoExecuteResult>>([res]);
        }

        public Task ExecuteTransactionAsync(
            Uri pipelineUri,
            string authToken,
            IReadOnlyList<TursoStatement> statements,
            CancellationToken ct = default)
        {
            LastTransactionStatements = statements;
            return Task.CompletedTask;
        }
    }
}
