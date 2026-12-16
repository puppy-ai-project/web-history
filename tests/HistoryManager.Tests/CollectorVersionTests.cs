using HistoryManager.Collectors.Chromium;
using HistoryManager.Core.Models;
using HistoryManager.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using HistoryManager.Infrastructure.Sync;
using HistoryManager.Infrastructure.Turso;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HistoryManager.Tests;

public class CollectorVersionTests
{
    [Fact]
    public async Task FailedCommitInvalidatesRoundSnapshot()
    {
        var devices = new DeviceRepo();
        var sync = new HistorySyncOrchestrator(devices, new RecordingHistory { Fail = true }, new MemoryQueue(), NullLogger<HistorySyncOrchestrator>.Instance);
        var round = sync.CreateRound();
        var profile = new BrowserProfileInfo("chrome", "p", "test", "synthetic", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => round.SyncProfileAsync("d", profile, new OneVisitCollector()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => round.SyncProfileAsync("d", profile, new EmptyCollector()));
        Assert.Equal(2, devices.Reads);
    }

    [Fact]
    public async Task EmptyProfilesShareDeviceReadOnlyWithinOneRound()
    {
        var devices = new DeviceRepo();
        var sync = new HistorySyncOrchestrator(devices, new RecordingHistory(), new MemoryQueue(), NullLogger<HistorySyncOrchestrator>.Instance);
        var round = sync.CreateRound();
        var profile = new BrowserProfileInfo("chrome", "p", "test", "synthetic", true);
        await round.SyncProfileAsync("d", profile, new EmptyCollector());
        await round.SyncProfileAsync("d", profile with { ProfileId = "other" }, new EmptyCollector());
        Assert.Equal(1, devices.Reads);
        await sync.CreateRound().SyncProfileAsync("d", profile, new EmptyCollector());
        Assert.Equal(2, devices.Reads);
        await sync.SyncProfileAsync("d", profile, new EmptyCollector());
        Assert.Equal(3, devices.Reads);
    }

    [Fact]
    public async Task EmptyInitialScanDoesNotEmitFullSyncProgress()
    {
        var orchestrator = new HistorySyncOrchestrator(new DeviceRepo(), new RecordingHistory(), new MemoryQueue(), NullLogger<HistorySyncOrchestrator>.Instance);
        var events = new List<ProfileSyncProgress>();
        orchestrator.ProgressChanged += events.Add;
        await orchestrator.SyncProfileAsync("d", new BrowserProfileInfo("chrome", "p", "test", "synthetic", true), new EmptyCollector());
        Assert.Empty(events);
    }

    [Fact]
    public async Task ExplicitFullRescanEmitsFullSyncProgress()
    {
        var devices = new DeviceRepo { Collectors = "{\"chrome\":{\"p\":{\"generation\":\"g\",\"last_visit_id\":10}}}" };
        var orchestrator = new HistorySyncOrchestrator(devices, new RecordingHistory(), new MemoryQueue(), NullLogger<HistorySyncOrchestrator>.Instance);
        var events = new List<ProfileSyncProgress>();
        orchestrator.ProgressChanged += events.Add;
        await orchestrator.SyncProfileAsync("d", new BrowserProfileInfo("chrome", "p", "test", "synthetic", true), new OneVisitCollector(), resetCheckpoint: true);
        Assert.NotEmpty(events);
        Assert.All(events, progress => Assert.True(progress.IsInitial));
    }

    [Fact]
    public async Task PendingResetReplacesLargerCloudCursorBeforeIncrementalRead()
    {
        var devices = new DeviceRepo { Collectors = """{"chrome":{"p":{"generation":"old","last_visit_id":100}}}""" };
        var anchor = new CollectorAnchor(2, "20", new string('A', 64), 42);
        var queue = new MemoryQueue { Batch = new PendingBatch("b", "chrome", "p", "new", 2, anchor, [], 1) };
        var collector = new EmptyCollector();
        var sync = new HistorySyncOrchestrator(devices, new RecordingHistory(), queue, NullLogger<HistorySyncOrchestrator>.Instance);
        var profile = new BrowserProfileInfo("chrome", "p", "test", "synthetic", true);
        await sync.SyncProfileAsync("d", profile, collector);
        Assert.Equal(("new", 2L, anchor), collector.Checkpoint);
        devices.Collectors = HistoryManager.Core.Rules.CollectorCheckpointMerger.MergeProfileState(
            "{}", "chrome", "p", new CollectorProfileState("p", "new", 2, 1, true, anchor));
        var restored = new EmptyCollector();
        await sync.SyncProfileAsync("d", profile, restored);
        Assert.Equal(collector.Checkpoint, restored.Checkpoint);
    }

    [Fact]
    public async Task EmptyDatabaseRotatesLegacyCheckpointOnceThenStartsAtOne()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm_clear_{Guid.NewGuid():N}.sqlite");
        try
        {
            await ChromiumCollectorTests.CreateChromiumFixtureAsync(path);
            await using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            await writer.OpenAsync();
            await using var cmd = writer.CreateCommand();
            cmd.CommandText = "DELETE FROM visits";
            await cmd.ExecuteNonQueryAsync();
            var devices = new DeviceRepo { Collectors = """{"chrome":{"p":{"generation":"old","last_visit_id":3,"anchor":{"id":3,"raw_time":"13380163320000000"}}}}""" };
            var history = new RecordingHistory();
            var queue = new MemoryQueue();
            var sync = new HistorySyncOrchestrator(devices, history, queue, NullLogger<HistorySyncOrchestrator>.Instance);
            var profile = new BrowserProfileInfo("chrome", "p", "test", path, true);
            var collector = new ChromiumHistoryCollector("chrome", NullLogger<ChromiumHistoryCollector>.Instance);
            await sync.SyncProfileAsync("d", profile, collector);
            var cleared = Assert.IsType<CollectorProfileState>(history.State);
            Assert.NotEqual("old", cleared.Generation);
            Assert.Equal(0, cleared.LastVisitId);
            Assert.Null(cleared.Anchor);
            devices.Collectors = HistoryManager.Core.Rules.CollectorCheckpointMerger.MergeProfileState(
                devices.Collectors, "chrome", "p", cleared);
            await sync.SyncProfileAsync("d", profile, collector);
            Assert.Equal(1, queue.Committed);
            cmd.CommandText = "INSERT INTO visits VALUES(1,10,13380163330000000,0,'')";
            await cmd.ExecuteNonQueryAsync();
            await sync.SyncProfileAsync("d", profile, collector);
            Assert.Equal(cleared.Generation, Assert.Single(history.Uploaded!).DatabaseGeneration);
            Assert.Equal(1, history.State!.LastVisitId);
            Assert.NotNull(history.State.Anchor!.Fingerprint);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    private sealed class EmptyCollector : IHistoryCollector
    {
        public (string Generation, long Id, CollectorAnchor? Anchor) Checkpoint;
        public string BrowserName => "chrome";
        public Task<CollectionBatchResult> CollectIncrementalAsync(string deviceId, BrowserProfileInfo profile, string generation, long afterVisitId, int batchLimit, CancellationToken ct = default, CollectorAnchor? previousAnchor = null)
        {
            Checkpoint = (generation, afterVisitId, previousAnchor);
            return Task.FromResult(new CollectionBatchResult([], 0, 0, afterVisitId, null, true));
        }
    }

    [Fact]
    public async Task MigrationAddsNullableFieldWithoutChangingOldRowsAndIsRepeatable()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        await using (var command = db.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_keys=OFF";
            await command.ExecuteNonQueryAsync();
            command.CommandText = TursoSchema.InitializeStatements[1].Replace(" collector_version TEXT,\n", "");
            await command.ExecuteNonQueryAsync();
            command.CommandText = "INSERT INTO visits (id,device_id,browser,profile_id,database_generation,visit_id,raw_visit_time,visited_at,created_at) VALUES ('old','d','chrome','p','g',1,'1',1,1)";
            await command.ExecuteNonQueryAsync();
        }
        var client = new SqliteSchemaClient(db);
        var uri = new Uri("https://example.invalid/v2/pipeline");
        await TursoSchemaMigrator.InitializeAsync(client, uri, "test");
        var previousCalls = client.PipelineCalls;
        await TursoSchemaMigrator.InitializeAsync(client, uri, "test");
        Assert.Equal(previousCalls + 1, client.PipelineCalls);
        await using var read = db.CreateCommand();
        read.CommandText = "SELECT collector_version FROM visits WHERE id='old'";
        Assert.Equal(DBNull.Value, await read.ExecuteScalarAsync());
        Assert.Equal(1, client.AlterCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MigrationFailureIsIgnoredOnlyWhenAnotherClientAddedTheColumn(bool concurrentSuccess)
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        await using (var command = db.CreateCommand())
        {
            command.CommandText = TursoSchema.InitializeStatements[1].Replace(" collector_version TEXT,\n", "");
            await command.ExecuteNonQueryAsync();
        }
        var client = new SqliteSchemaClient(db) { FailAlter = true, ConcurrentSuccess = concurrentSuccess };
        var migration = TursoSchemaMigrator.InitializeAsync(client, new Uri("https://example.invalid/v2/pipeline"), "test");
        if (concurrentSuccess) await migration;
        else await Assert.ThrowsAsync<InvalidOperationException>(() => migration);
        Assert.Equal(1, client.AlterCount);
    }

    [Fact]
    public void BuildVersionMatchesConfigurationAndAssemblyVersion()
    {
        var version = typeof(CollectorBuildVersion).Assembly.GetName().Version!;
#if DEBUG
        const string prefix = "dev-v";
#else
        const string prefix = "prod-v";
#endif
        Assert.Equal($"{prefix}{version.Major}.{version.Minor}.{version.Build}", CollectorBuildVersion.Current);
    }

    [Fact]
    public async Task FailedUploadKeepsOriginalCollectorVersionOnRetry()
    {
        var queue = new MemoryQueue();
        var history = new RecordingHistory { Fail = true };
        var orchestrator = new HistorySyncOrchestrator(new DeviceRepo(), history, queue, NullLogger<HistorySyncOrchestrator>.Instance);
        var profile = new BrowserProfileInfo("chrome", "p", "test", "synthetic", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.SyncProfileAsync("d", profile, new OneVisitCollector()));
        Assert.NotNull(queue.Batch);
        Assert.Equal(CollectorBuildVersion.Current, queue.Batch!.Visits[0].CollectorVersion);
        Assert.Equal(0, queue.Committed);

        // Simulate a batch collected by an older process and then retried by this build.
        queue.Batch = queue.Batch with { Visits = [queue.Batch.Visits[0] with { CollectorVersion = "prod-v0.1.0" }] };
        history.Fail = false;
        await orchestrator.SyncProfileAsync("d", profile, new OneVisitCollector());
        Assert.Equal("prod-v0.1.0", history.Uploaded!.Single().CollectorVersion);
        Assert.Equal(1, queue.Committed);
    }

    private sealed class OneVisitCollector : IHistoryCollector
    {
        public string BrowserName => "chrome";
        public Task<CollectionBatchResult> CollectIncrementalAsync(string deviceId, BrowserProfileInfo profile, string generation, long afterVisitId, int batchLimit, CancellationToken ct = default, CollectorAnchor? previousAnchor = null)
        {
            if (afterVisitId >= 1) return Task.FromResult(new CollectionBatchResult([], 0, 0, afterVisitId, null, true));
            var visit = new Visit("id", deviceId, "chrome", "p", generation, 1, "1", 1, "https://example.invalid", null, null, null, VisitSourceType.Local, 1, null);
            return Task.FromResult(new CollectionBatchResult([visit], 0, 0, 1, new CollectorAnchor(1, "1"), true));
        }
    }
    internal sealed class MemoryQueue : IPendingQueue
    {
        public PendingBatch? Batch;
        public int Committed;
        public Task EnqueueAsync(PendingBatch batch, CancellationToken ct = default) => EnqueueAsync(batch, null, ct);
        public Task EnqueueAsync(PendingBatch batch, string? targetKey, CancellationToken ct = default) { Batch = batch; return Task.CompletedTask; }
        public Task<PendingBatch?> PeekNextAsync(string browser, string profileId, CancellationToken ct = default) => PeekNextAsync(browser, profileId, null, ct);
        public Task<PendingBatch?> PeekNextAsync(string browser, string profileId, string? targetKey, CancellationToken ct = default) => Task.FromResult(Batch);
        public Task MarkCommittedAsync(string batchId, CancellationToken ct = default) { Batch = null; Committed++; return Task.CompletedTask; }
        public Task<long> GetCurrentSizeBytesAsync(CancellationToken ct = default) => Task.FromResult(0L);
    }
    private sealed class DeviceRepo : IDeviceRepository
    {
        public string Collectors = "{}";
        public int Reads { get; private set; }
        public Task<Device?> GetAsync(string deviceId, CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult<Device?>(new Device(deviceId, "test", PlatformKind.MacOS, Collectors, 1, 1, 1, null, null));
        }
        public Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpsertAsync(Device device, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(string id, string name, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetDisabledAsync(string id, long? disabled, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task TouchLastSeenAsync(string id, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteDisabledEmptyDeviceAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class RecordingHistory : IHistoryRepository
    {
        public CollectorProfileState? State;
        public bool Fail;
        public IReadOnlyList<Visit>? Uploaded;
        public Task CommitCollectorBatchAsync(string deviceId, string browser, string profileId, CollectorProfileState state, IReadOnlyList<Visit> visits, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("synthetic failure");
            State = state;
            Uploaded = visits;
            return Task.CompletedTask;
        }
        public Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null) => throw new NotSupportedException();
        public Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> SoftDeleteAsync(IReadOnlyList<string> ids, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> RestoreAsync(IReadOnlyList<string> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> DeletePermanentlyAsync(IReadOnlyList<string> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> EmptyTrashAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class SqliteSchemaClient(SqliteConnection db) : ITursoPipelineClient
    {
        public int PipelineCalls { get; private set; }
        public int AlterCount { get; private set; }
        public bool FailAlter { get; init; }
        public bool ConcurrentSuccess { get; init; }
        public async Task<IReadOnlyList<TursoExecuteResult>> ExecutePipelineAsync(Uri uri, string token, IReadOnlyList<TursoStatement> statements, CancellationToken ct = default)
        {
            PipelineCalls++;
            var results = new List<TursoExecuteResult>();
            foreach (var statement in statements)
            {
                var isAlter = statement.Sql.StartsWith("ALTER TABLE", StringComparison.OrdinalIgnoreCase);
                if (isAlter) AlterCount++;
                if (isAlter && FailAlter && !ConcurrentSuccess) throw new InvalidOperationException("synthetic migration failure");
                await using var command = TrashIntegrationTests.CreateCommand(db, statement);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (isAlter && FailAlter) throw new InvalidOperationException("synthetic concurrent migration");
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                var rows = new List<IReadOnlyList<string?>>();
                while (await reader.ReadAsync(ct))
                    rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).ToArray());
                results.Add(new TursoExecuteResult(columns, rows, 0));
            }
            return results;
        }
        public Task ExecuteTransactionAsync(Uri uri, string token, IReadOnlyList<TursoStatement> statements, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
