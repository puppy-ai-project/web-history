using HistoryManager.Collectors.Chromium;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Infrastructure.Queue;
using Xunit;

namespace HistoryManager.Tests;

public sealed class P2QueueAndDiscoveryTests
{
    [Fact]
    public async Task EncryptedPendingQueue_EncryptsFifoAndDeletesOnCommit()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hm_queue_{Guid.NewGuid():N}.db");
        try
        {
            var creds = new MemoryCredentialStore();
            var queue = new EncryptedSqlitePendingQueue(dbPath, creds);

            var v1 = new Visit("v1", "d1", "chrome", "Default", "g1", 1, "13400", 1000, "https://secret.example/page", "Secret Title", "secret.example", null, VisitSourceType.Local, 1001, null, "dev-v0.2.8");
            var b1 = new PendingBatch("b1", "chrome", "Default", "g1", 1, new CollectorAnchor(1, "13400"), [v1], 1001);
            var b2 = new PendingBatch("b2", "chrome", "Default", "g1", 2, new CollectorAnchor(2, "13401"), [], 1002);

            await queue.EnqueueAsync(b1);
            await queue.EnqueueAsync(b2);

            // Verify raw file does not contain plaintext URL
            var rawBytes = await File.ReadAllBytesAsync(dbPath);
            var rawText = System.Text.Encoding.UTF8.GetString(rawBytes);
            Assert.DoesNotContain("https://secret.example/page", rawText);

            // FIFO order
            var first = await queue.PeekNextAsync("chrome", "Default");
            Assert.NotNull(first);
            Assert.Equal("b1", first.BatchId);
            Assert.Single(first.Visits);
            Assert.Equal("https://secret.example/page", first.Visits[0].Url);
            Assert.Equal("dev-v0.2.8", first.Visits[0].CollectorVersion);

            await queue.MarkCommittedAsync("b1");

            var second = await queue.PeekNextAsync("chrome", "Default");
            Assert.NotNull(second);
            Assert.Equal("b2", second.BatchId);

            await queue.MarkCommittedAsync("b2");
            Assert.Null(await queue.PeekNextAsync("chrome", "Default"));
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task EncryptedPendingQueue_WhenFull_ThrowsPendingQueueFullException()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hm_qfull_{Guid.NewGuid():N}.db");
        try
        {
            var queue = new EncryptedSqlitePendingQueue(dbPath, new MemoryCredentialStore(), maxBytes: 10);
            var batch = new PendingBatch("b1", "chrome", "Default", "g1", 1, null, [], 1000);

            await Assert.ThrowsAsync<PendingQueueFullException>(() => queue.EnqueueAsync(batch));
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task ChromiumBrowserDiscovery_FindsProfilesAndReadsLocalStateNames()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hm_chrome_root_{Guid.NewGuid():N}");
        try
        {
            var profileDir = Path.Combine(tempRoot, "Profile 1");
            Directory.CreateDirectory(profileDir);
            await File.WriteAllTextAsync(Path.Combine(profileDir, "History"), "dummy");
            await File.WriteAllTextAsync(
                Path.Combine(tempRoot, "Local State"),
                """{"profile":{"info_cache":{"Profile 1":{"name":"Work Profile"}}}}""");

            var discovery = new ChromiumBrowserDiscovery([("chrome", tempRoot)]);
            var profiles = await discovery.DiscoverProfilesAsync();

            Assert.Single(profiles);
            Assert.Equal("chrome", profiles[0].Browser);
            Assert.Equal("Profile 1", profiles[0].ProfileId);
            Assert.Equal("Work Profile", profiles[0].DisplayName);
            Assert.True(profiles[0].IsAccessible);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ChromiumBrowserDiscovery_ReportsInaccessibleBrowserRoot()
    {
        if (OperatingSystem.IsWindows()) return;
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hm_unreadable_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var original = File.GetUnixFileMode(tempRoot);
        try
        {
            File.SetUnixFileMode(tempRoot, UnixFileMode.None);
            var discovery = new ChromiumBrowserDiscovery([("chrome", tempRoot)]);
            var profiles = await discovery.DiscoverProfilesAsync();
            var profile = Assert.Single(profiles);
            Assert.False(profile.IsAccessible);
            Assert.Equal("chrome", profile.Browser);
            Assert.Contains("权限", profile.InaccessibleReason);
        }
        finally
        {
            File.SetUnixFileMode(tempRoot, original);
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void TryDelete(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private sealed class MemoryCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = new();
        public Task SaveSecretAsync(string key, string secret, CancellationToken ct = default) { _secrets[key] = secret; return Task.CompletedTask; }
        public Task<string?> GetSecretAsync(string key, CancellationToken ct = default) => Task.FromResult(_secrets.TryGetValue(key, out var v) ? v : null);
        public Task DeleteSecretAsync(string key, CancellationToken ct = default) { _secrets.Remove(key); return Task.CompletedTask; }
    }
}
