using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using HistoryManager.Infrastructure.MySql;
using HistoryManager.Infrastructure.Queue;
using HistoryManager.Infrastructure.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HistoryManager.Tests;

public sealed class MySqlAndMultiStorageTests
{
    [Fact]
    public void StorageTargetKeyDistinguishesTursoAndMysql()
    {
        var tursoKey = StorageTargetKey.Compute(new ConnectionSettings("libsql://my-db.turso.io", CloudProviderId: "turso"));
        var tursoHttpsKey = StorageTargetKey.Compute(new ConnectionSettings("https://MY-DB.turso.io/", CloudProviderId: "turso"));
        var mysqlKey = StorageTargetKey.Compute(new ConnectionSettings(
            null,
            CloudProviderId: "mysql",
            MysqlHost: "127.0.0.1",
            MysqlPort: 3306,
            MysqlDatabase: "web_history",
            MysqlUsername: "root"));

        Assert.Equal("turso:my-db.turso.io", tursoKey);
        Assert.Equal(tursoKey, tursoHttpsKey);
        Assert.Equal("mysql:root@127.0.0.1:3306/web_history", mysqlKey);
        Assert.NotEqual(tursoKey, mysqlKey);
    }

    [Fact]
    public void MySqlConnectionStringHelperValidatesAndMasksPasswordInDisplay()
    {
        var cfg = new MySqlConnectionConfig(" 127.0.0.1 ", 3307, " web_history ", " root ", "Required");
        var json = MySqlConnectionStringHelper.SerializeEndpoint(cfg);
        var parsed = MySqlConnectionStringHelper.ParseEndpointJson(json);

        Assert.Equal("127.0.0.1", parsed.Host);
        Assert.Equal(3307, parsed.Port);
        Assert.Equal("web_history", parsed.Database);
        Assert.Equal("root", parsed.Username);
        Assert.Equal("Required", parsed.SslMode);

        var display = MySqlConnectionStringHelper.FormatSafeDisplayEndpoint(parsed);
        Assert.Equal("mysql://root@127.0.0.1:3307/web_history (SSL: Required)", display);

        var cs = MySqlConnectionStringHelper.BuildConnectionString(parsed, "s3cr3t!");
        Assert.Contains("Server=127.0.0.1", cs);
        Assert.Contains("Port=3307", cs);
        Assert.Contains("Database=web_history", cs);
        Assert.Contains("User ID=root", cs);
        Assert.DoesNotContain("s3cr3t!", display);
    }

    [Fact]
    public async Task PendingQueueIsolatesBatchesByStorageTargetKey()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hm_q_iso_{Guid.NewGuid():N}.db");
        try
        {
            var creds = new InMemoryCreds();
            var queue = new EncryptedSqlitePendingQueue(dbPath, creds);

            var tursoBatch = new PendingBatch("b-turso", "chrome", "Default", "gen-t", 10, null, [], 100);
            var mysqlBatch = new PendingBatch("b-mysql", "chrome", "Default", "gen-m", 25, null, [], 200);

            await queue.EnqueueAsync(tursoBatch, "turso:db.turso.io");
            await queue.EnqueueAsync(mysqlBatch, "mysql:root@127.0.0.1:3306/web_history");

            var peekTurso = await queue.PeekNextAsync("chrome", "Default", "turso:db.turso.io");
            var peekMysql = await queue.PeekNextAsync("chrome", "Default", "mysql:root@127.0.0.1:3306/web_history");
            var peekOther = await queue.PeekNextAsync("chrome", "Default", "mysql:root@10.0.0.1:3306/other");

            Assert.NotNull(peekTurso);
            Assert.Equal("b-turso", peekTurso!.BatchId);
            Assert.NotNull(peekMysql);
            Assert.Equal("b-mysql", peekMysql!.BatchId);
            Assert.Null(peekOther);

            await queue.MarkCommittedAsync("b-mysql");
            Assert.Null(await queue.PeekNextAsync("chrome", "Default", "mysql:root@127.0.0.1:3306/web_history"));
            Assert.Equal("b-turso", (await queue.PeekNextAsync("chrome", "Default", "turso:db.turso.io"))!.BatchId);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task OrchestratorReadsIndependentCheckpointWhenSwitchingStorageTarget()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hm_orch_sw_{Guid.NewGuid():N}.db");
        try
        {
            var creds = new InMemoryCreds();
            var queue = new EncryptedSqlitePendingQueue(dbPath, creds);
            var settings = new MutableSettingsStore(new ConnectionSettings("https://a.turso.io", CloudProviderId: "turso"));

            var tursoDevice = new Device("dev-1", "Mac", PlatformKind.MacOS,
                """{"chrome":{"Default":{"profile_id":"Default","generation":"gen-t","last_visit_id":50,"last_scan_at":1,"enabled":true}}}""",
                1, 1, 1, null, null);
            var mysqlDevice = new Device("dev-1", "Mac", PlatformKind.MacOS, "{}", 1, 1, 1, null, null);

            var deviceRepo = new SwitchableDeviceRepo(settings, tursoDevice, mysqlDevice);
            var historyRepo = new RecordingHistoryRepo();
            var collector = new RecordingCollector();
            var profile = new BrowserProfileInfo("chrome", "Default", "Default", "/tmp", true);

            var orchestrator = new HistorySyncOrchestrator(
                deviceRepo, historyRepo, queue, NullLogger<HistorySyncOrchestrator>.Instance, settings);

            // 1. Turso 模式下从水位 50 开始采集
            await orchestrator.SyncProfileAsync("dev-1", profile, collector, batchSize: 10, maxBatchesPerRun: 1);
            Assert.Equal(50, collector.LastAfterVisitId);

            // 2. 切换到 MySQL（空水位），即使同一轮复用也必须立即按 MySQL 水位 0 采集
            settings.Current = new ConnectionSettings(
                "https://a.turso.io",
                CloudProviderId: "mysql",
                MysqlHost: "127.0.0.1",
                MysqlPort: 3306,
                MysqlDatabase: "web_history",
                MysqlUsername: "root");

            await orchestrator.SyncProfileAsync("dev-1", profile, collector, batchSize: 10, maxBatchesPerRun: 1);
            Assert.Equal(0, collector.LastAfterVisitId);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    private sealed class InMemoryCreds : ICredentialStore
    {
        private readonly Dictionary<string, string> _map = new();
        public Task SaveSecretAsync(string key, string secret, CancellationToken ct = default) { _map[key] = secret; return Task.CompletedTask; }
        public Task<string?> GetSecretAsync(string key, CancellationToken ct = default) => Task.FromResult(_map.TryGetValue(key, out var v) ? v : null);
        public Task DeleteSecretAsync(string key, CancellationToken ct = default) { _map.Remove(key); return Task.CompletedTask; }
    }

    private sealed class MutableSettingsStore(ConnectionSettings initial) : IConnectionSettingsStore
    {
        public ConnectionSettings Current { get; set; } = initial;
        public Task<ConnectionSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(Current);
        public Task SaveAsync(ConnectionSettings settings, CancellationToken ct = default) { Current = settings; return Task.CompletedTask; }
    }

    private sealed class SwitchableDeviceRepo(MutableSettingsStore settings, Device turso, Device mysql) : IDeviceRepository
    {
        public Task<Device?> GetAsync(string deviceId, CancellationToken ct = default) =>
            Task.FromResult<Device?>(settings.Current.CloudProviderId == "mysql" ? mysql : turso);
        public Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Device>>([]);
        public Task UpsertAsync(Device device, CancellationToken ct = default) => Task.CompletedTask;
        public Task RenameAsync(string deviceId, string newName, long updatedAtUtcUs, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetDisabledAsync(string deviceId, long? disabledAtUtcUs, long updatedAtUtcUs, CancellationToken ct = default) => Task.CompletedTask;
        public Task TouchLastSeenAsync(string deviceId, long lastSeenAtUtcUs, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteDisabledEmptyDeviceAsync(string deviceId, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class RecordingHistoryRepo : IHistoryRepository
    {
        public Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null) => Task.CompletedTask;
        public Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default) => Task.FromResult(new PagedResult<Visit>([], null, false));
        public Task CommitCollectorBatchAsync(string deviceId, string browser, string profileId, CollectorProfileState updatedState, IReadOnlyList<Visit> visits, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> SoftDeleteAsync(IReadOnlyList<string> visitIds, long deletedAtUtcUs, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RestoreAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeletePermanentlyAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> EmptyTrashAsync(CancellationToken ct = default) => Task.FromResult(0);
        public Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class RecordingCollector : IHistoryCollector
    {
        public string BrowserName => "chrome";
        public long LastAfterVisitId { get; private set; } = -1;

        public Task<CollectionBatchResult> CollectIncrementalAsync(
            string deviceId,
            BrowserProfileInfo profile,
            string databaseGeneration,
            long afterVisitId,
            int batchLimit,
            CancellationToken ct = default, CollectorAnchor? previousAnchor = null)
        {
            LastAfterVisitId = afterVisitId;
            return Task.FromResult(new CollectionBatchResult([], 0, 0, afterVisitId, null, true));
        }
    }
}
