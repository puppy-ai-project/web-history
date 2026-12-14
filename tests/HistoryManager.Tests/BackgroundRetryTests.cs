using HistoryManager.App.Services;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HistoryManager.Tests;

public class BackgroundRetryTests
{
    [Theory]
    [InlineData("browser-permission", "Chrome：无法读取浏览器历史，请检查系统权限。", true)]
    [InlineData(null, "Chrome：无法读取浏览器历史，请检查系统权限。", true)]
    [InlineData(null, "云端连接失败", false)]
    public async Task ResolvedPermissionFailureClearsBeforeLongSyncFinishes(string? category, string message, bool cleared)
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm-failure-{Guid.NewGuid():N}.json");
        var failures = new CollectionFailureStore(path);
        await failures.WriteAsync(message, category: category);
        var sync = new BlockingSync();
        using var collector = new BackgroundCollectionService(new Discovery(), new Identity(), new Devices(), sync, NullLogger<BackgroundCollectionService>.Instance, failures);
        collector.Start();
        try
        {
            await sync.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(cleared, await failures.ReadAsync() is null);
        }
        finally { sync.Release.TrySetResult(); await collector.StopAsync(); if (File.Exists(path)) File.Delete(path); }
    }

    private sealed class BlockingSync : IHistorySyncOrchestrator
    {
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProfileSyncSummary> SyncProfileAsync(string id, BrowserProfileInfo profile, IHistoryCollector collector, int batchSize = 200, int maxBatchesPerRun = 20, bool resetCheckpoint = false, CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new(profile.Browser, profile.ProfileId, profile.DisplayName, 0, 0, 0, 0);
        }
    }

    [Fact]
    public async Task FailedCollectionIsRetriedAndManualRequestRunsInSameLoop()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm-failure-{Guid.NewGuid():N}.json");
        var failures = new CollectionFailureStore(path);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new RetryingSync();
        using var collector = new BackgroundCollectionService(new Discovery(), new Identity(), new Devices(), sync, NullLogger<BackgroundCollectionService>.Instance, failures);
        collector.StatusUpdated += status =>
        {
            if (status.Contains("采集异常")) failed.TrySetResult();
            if (status.Contains("运行中")) recovered.TrySetResult();
        };
        collector.RequestScan("chrome", "profile", true);
        collector.Start(TimeSpan.FromMilliseconds(30));
        try
        {
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.StartsWith("Chrome：", (await failures.ReadAsync())?.Message);
            sync.Continue.TrySetResult();
            await sync.ManualCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(await failures.ReadAsync());
            Assert.True(sync.Attempts >= 3);
            Assert.Equal(1, sync.MaxConcurrent);
        }
        finally { sync.Continue.TrySetResult(); await collector.StopAsync(); if (File.Exists(path)) File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NextAttemptWaitsAfterPreviousAttemptFinishes(bool failFirst)
    {
        var identity = new TimedIdentity(failFirst);
        using var collector = new BackgroundCollectionService(new Discovery(), identity, new Devices(), new EmptySync(), NullLogger<BackgroundCollectionService>.Instance);
        collector.Start(TimeSpan.FromMilliseconds(150));
        try
        {
            await identity.FirstFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            collector.RequestScan("chrome", "profile", false);
            var elapsed = await identity.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(elapsed >= TimeSpan.FromMilliseconds(120), $"Only {elapsed.TotalMilliseconds}ms elapsed after the previous attempt.");
        }
        finally { await collector.StopAsync(); }
    }

    private sealed class TimedIdentity(bool failFirst) : IInstallationIdentityService
    {
        private int _count;
        private long _firstFinished;
        public TaskCompletionSource FirstFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TimeSpan> SecondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<(string DeviceId, string DeviceName)> GetOrCreateLocalIdentityAsync(string? preferredName = null, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _count) == 1)
            {
                _firstFinished = System.Diagnostics.Stopwatch.GetTimestamp();
                FirstFinished.TrySetResult();
                if (failFirst) throw new IOException("synthetic failure");
            }
            else SecondStarted.TrySetResult(System.Diagnostics.Stopwatch.GetElapsedTime(_firstFinished));
            return Task.FromResult(("device", "test"));
        }
        public Task<Device> RegisterCurrentDeviceAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task RunningCollectorFindsProfileCreatedAfterStartupWithoutUi()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hm-discovery-{Guid.NewGuid():N}");
        var discovery = new HistoryManager.Collectors.Chromium.ChromiumBrowserDiscovery([("edge", root)]);
        using var collector = new BackgroundCollectionService(discovery, new Identity(), new Devices(),
            new EmptySync(), NullLogger<BackgroundCollectionService>.Instance);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        collector.ProfilesDiscovered += profiles => { if (profiles.Count == 0) started.TrySetResult(); };
        collector.StatusUpdated += _ =>
        {
            if (collector.ProfileSnapshot is [{ LastSuccess: not null }]) synced.TrySetResult();
        };
        collector.Start(TimeSpan.FromMilliseconds(50));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.CreateDirectory(Path.Combine(root, "Default"));
            await File.WriteAllBytesAsync(Path.Combine(root, "Default", "History"), new byte[128]);
            await synced.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var status = Assert.Single(collector.ProfileSnapshot!);
            Assert.Equal("edge", status.Profile.Browser);
            Assert.Equal("Default", status.Profile.ProfileId);
            Assert.NotNull(status.LastSuccess);
        }
        finally
        {
            await collector.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class EmptySync : IHistorySyncOrchestrator
    {
        public Task<ProfileSyncSummary> SyncProfileAsync(string id, BrowserProfileInfo profile, IHistoryCollector collector, int batchSize = 200, int maxBatchesPerRun = 20, bool resetCheckpoint = false, CancellationToken ct = default) =>
            Task.FromResult(new ProfileSyncSummary(profile.Browser, profile.ProfileId, profile.DisplayName, 0, 0, 0, 0));
    }

    [Fact]
    public async Task InaccessibleBrowserIsReportedAsFailure()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm-failure-{Guid.NewGuid():N}.json");
        var failures = new CollectionFailureStore(path);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var collector = new BackgroundCollectionService(new InaccessibleDiscovery(), new Identity(), new Devices(), new EmptySync(), NullLogger<BackgroundCollectionService>.Instance, failures);
        collector.StatusUpdated += message => { if (message.Contains("采集异常")) reported.TrySetResult(); };
        collector.Start(TimeSpan.FromSeconds(3));
        try
        {
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("Chrome", (await failures.ReadAsync())!.Message);
            Assert.Contains("Safari", (await failures.ReadAsync())!.Message);
            Assert.Contains("权限", (await failures.ReadAsync())!.Message);
        }
        finally { await collector.StopAsync(); if (File.Exists(path)) File.Delete(path); }
    }

    private sealed class InaccessibleDiscovery : IBrowserDiscovery
    {
        public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BrowserProfileInfo>>([
                new("chrome", "unavailable", "Chrome", "/unavailable", false, "无读取权限"),
                new("safari", "unavailable", "Safari", "/unavailable", false, "无读取权限")]);
    }

    private sealed class Discovery : IBrowserDiscovery
    {
        public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BrowserProfileInfo>>([new("chrome", "profile", "test", "/nonexistent/History", true)]);
    }
    private sealed class Identity : IInstallationIdentityService
    {
        public Task<(string DeviceId, string DeviceName)> GetOrCreateLocalIdentityAsync(string? preferredName = null, CancellationToken ct = default) => Task.FromResult(("device", "test"));
        public Task<Device> RegisterCurrentDeviceAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class Devices : IDeviceRepository
    {
        public Task TouchLastSeenAsync(string id, long time, CancellationToken ct = default) => Task.CompletedTask;
        public Task<Device?> GetAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpsertAsync(Device device, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(string id, string name, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetDisabledAsync(string id, long? disabled, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteDisabledEmptyDeviceAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class RetryingSync : IHistorySyncOrchestrator
    {
        public int Attempts;
        public int MaxConcurrent;
        private int _active;
        public TaskCompletionSource ManualCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProfileSyncSummary> SyncProfileAsync(string id, BrowserProfileInfo profile, IHistoryCollector collector, int batchSize = 200, int maxBatchesPerRun = 20, bool resetCheckpoint = false, CancellationToken ct = default)
        {
            var active = Interlocked.Increment(ref _active);
            MaxConcurrent = Math.Max(MaxConcurrent, active);
            try
            {
                var n = Interlocked.Increment(ref Attempts);
                await Task.Delay(5, ct);
                if (n <= 2) throw new IOException("synthetic failure");
                await Continue.Task.WaitAsync(ct);
                if (resetCheckpoint) ManualCompleted.TrySetResult();
                return new(profile.Browser, profile.ProfileId, profile.DisplayName, 0, 0, 0, 0);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }
}
