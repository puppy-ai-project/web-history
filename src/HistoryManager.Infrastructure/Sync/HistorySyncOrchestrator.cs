using System.Text.Json.Nodes;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using HistoryManager.Infrastructure.Turso;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace HistoryManager.Infrastructure.Sync;

public sealed record ProfileSyncSummary(
    string Browser,
    string ProfileId,
    string DisplayName,
    int UploadedLocalVisits,
    int SkippedSyncedVisits,
    int SkippedUnknownVisits,
    long FinalLastVisitId,
    string? WarningOrError = null);

public sealed record ProfileSyncProgress(string Browser, string ProfileId, bool IsInitial, int Uploaded, bool Finished, bool ReachedTip, string? Warning = null, long Scanned = 0, long? Total = null);

public interface IProfileSyncProgressSource
{
    event Action<ProfileSyncProgress>? ProgressChanged;
}

public interface IHistorySyncOrchestrator
{
    IHistorySyncOrchestrator CreateRound() => this;

    Task<ProfileSyncSummary> SyncProfileAsync(
        string deviceId,
        BrowserProfileInfo profile,
        IHistoryCollector collector,
        int batchSize = 200,
        int maxBatchesPerRun = 20,
        bool resetCheckpoint = false,
        CancellationToken ct = default);
}

/// <summary>
/// Orchestrates incremental collection -> encrypted FIFO pending queue -> atomic Turso commit.
/// - Drains pending FIFO batches first; never skips an uncommitted batch.
/// - Retries transient errors (429/5xx/network) with exponential backoff + jitter.
/// - Stops immediately on 401/403 (AuthFailed) without retrying.
/// - Advances remote checkpoint only inside the same transaction as the batch insert.
/// </summary>
public sealed class HistorySyncOrchestrator : IHistorySyncOrchestrator, IProfileSyncProgressSource
{
    public event Action<ProfileSyncProgress>? ProgressChanged;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IHistoryRepository _historyRepository;
    private readonly IPendingQueue _pendingQueue;
    private readonly ILogger<HistorySyncOrchestrator> _logger;
    private readonly IConnectionSettingsStore? _settingsStore;

    public HistorySyncOrchestrator(
        IDeviceRepository deviceRepository,
        IHistoryRepository historyRepository,
        IPendingQueue pendingQueue,
        ILogger<HistorySyncOrchestrator> logger,
        IConnectionSettingsStore? settingsStore = null)
    {
        _deviceRepository = deviceRepository;
        _historyRepository = historyRepository;
        _pendingQueue = pendingQueue;
        _logger = logger;
        _settingsStore = settingsStore;
    }

    // Only the serial automatic scan shares reads. Manual scans always read fresh state.
    private bool _isRound;
    private Device? _snapshot;
    private string? _snapshotTargetKey;
    private long _readAt;

    public IHistorySyncOrchestrator CreateRound() =>
        new HistorySyncOrchestrator(_deviceRepository, _historyRepository, _pendingQueue, _logger, _settingsStore)
        {
            _isRound = true,
            ProgressChanged = ProgressChanged
        };

    public async Task<ProfileSyncSummary> SyncProfileAsync(
        string deviceId,
        BrowserProfileInfo profile,
        IHistoryCollector collector,
        int batchSize = 200,
        int maxBatchesPerRun = 20,
        bool resetCheckpoint = false,
        CancellationToken ct = default)
    {
        if (!profile.IsAccessible)
        {
            return new ProfileSyncSummary(
                profile.Browser,
                profile.ProfileId,
                profile.DisplayName,
                0, 0, 0, 0,
                profile.InaccessibleReason ?? "Profile 不可访问");
        }

        ct.ThrowIfCancellationRequested();
        string? targetKey = null;
        if (_settingsStore is not null)
        {
            var settings = await _settingsStore.LoadAsync(ct);
            targetKey = StorageTargetKey.Compute(settings);
        }

        var device = _snapshot;
        if (device is null || device.Id != deviceId || resetCheckpoint ||
            !string.Equals(_snapshotTargetKey, targetKey, StringComparison.Ordinal) ||
            Environment.TickCount64 - _readAt >= 3000)
        {
            _snapshot = null;
            _snapshotTargetKey = null;
            device = await _deviceRepository.GetAsync(deviceId, ct)
                ?? throw new InvalidOperationException("请先在「存储设置」中注册本机设备。");
            if (_isRound && !resetCheckpoint)
            {
                _snapshot = device;
                _snapshotTargetKey = targetKey;
                _readAt = Environment.TickCount64;
            }
        }

        if (device.DisabledAtUtcUs.HasValue)
        {
            return new ProfileSyncSummary(
                profile.Browser,
                profile.ProfileId,
                profile.DisplayName,
                0, 0, 0, 0,
                "当前设备已在云端停用，跳过采集。");
        }

        var (generation, lastVisitId, anchor) = ReadExistingCheckpoint(device.CollectorsJson, profile.Browser, profile.ProfileId);
        var isInitial = resetCheckpoint || lastVisitId == 0;
        var totalUploaded = 0;
        var totalSkippedSynced = 0;
        var totalSkippedUnknown = 0;
        string? lastWarning = null;
        var reachedTip = false;
        long scanned = 0;
        long? total = null;
        var reported = false;
        void Report(bool finished = false) { reported = true; ProgressChanged?.Invoke(new(profile.Browser, profile.ProfileId, isInitial, totalUploaded, finished, reachedTip, lastWarning, scanned, total)); }
        if (!isInitial) Report();

        // 1. Drain any previously queued FIFO batches first (scoped to current storage target)
        while (true)
        {
            if (await IsStorageTargetChangedAsync(targetKey, ct))
            {
                _snapshot = null;
                _snapshotTargetKey = null;
                return new ProfileSyncSummary(profile.Browser, profile.ProfileId, profile.DisplayName, totalUploaded, totalSkippedSynced, totalSkippedUnknown, lastVisitId, null);
            }

            var pending = await _pendingQueue.PeekNextAsync(profile.Browser, profile.ProfileId, targetKey, ct);
            if (pending is null)
                break;

            if (!reported) Report();
            _snapshot = null;
            if (await IsStorageTargetChangedAsync(targetKey, ct))
            {
                _snapshotTargetKey = null;
                return new ProfileSyncSummary(profile.Browser, profile.ProfileId, profile.DisplayName, totalUploaded, totalSkippedSynced, totalSkippedUnknown, lastVisitId, null);
            }
            await CommitPendingBatchWithRetryAsync(deviceId, profile.DisplayName, pending, targetKey, ct);
            await _pendingQueue.MarkCommittedAsync(pending.BatchId, ct);
            totalUploaded += pending.Visits.Count;
            Report();
            generation = pending.DatabaseGeneration;
            lastVisitId = pending.NewLastVisitId;
            anchor = pending.NewAnchor;
        }

        if (resetCheckpoint) lastVisitId = 0;

        // 2. Collect new incremental batches
        for (var round = 0; round < maxBatchesPerRun; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsStorageTargetChangedAsync(targetKey, ct))
            {
                _snapshot = null;
                _snapshotTargetKey = null;
                break;
            }

            var collected = await collector.CollectIncrementalAsync(
                deviceId,
                profile,
                generation,
                afterVisitId: lastVisitId,
                batchLimit: batchSize,
                ct: ct, previousAnchor: anchor);

            if (!collected.SchemaCompatible)
            {
                lastWarning = collected.WarningMessage ?? "浏览器数据库结构不兼容，已停止该采集器。";
                break;
            }

            if (!string.IsNullOrWhiteSpace(collected.WarningMessage))
            {
                lastWarning = collected.WarningMessage;
            }

            totalSkippedSynced += collected.SkippedNonLocalCount;
            totalSkippedUnknown += collected.SkippedUnknownSourceCount;

            // Commit an empty reset too, so the next visit can start at ID 1.
            if (collected.ResetGeneration is { } nextGeneration)
            {
                generation = nextGeneration;
                lastVisitId = 0;
                isInitial = true;
                scanned = 0;
                total = null;
                Report();
            }
            else if (collected.ScannedMaxVisitId <= lastVisitId)
            {
                reachedTip = true;
                break;
            }

            if (!reported) Report();

            var scannedCount = collected.LocalVisits.Count + collected.SkippedNonLocalCount + collected.SkippedUnknownSourceCount;
            if ((round == 0 || collected.ResetGeneration is not null) && collector is IHistoryCollectionEstimator estimator && ProgressChanged is not null)
            {
                try { total = scannedCount < batchSize ? scannedCount : await estimator.CountRemainingAsync(profile, lastVisitId, ct); Report(); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { _logger.LogDebug("Could not estimate collection progress ({ErrorType}).", ex.GetType().Name); }
            }

            var batch = new PendingBatch(
                BatchId: Guid.NewGuid().ToString("N"),
                Browser: profile.Browser,
                ProfileId: profile.ProfileId,
                DatabaseGeneration: generation,
                NewLastVisitId: collected.ScannedMaxVisitId,
                NewAnchor: collected.LatestAnchor,
                Visits: collected.LocalVisits.Select(v => v with { CollectorVersion = CollectorBuildVersion.Current }).ToArray(),
                CreatedAtUtcUs: TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow));

            // 提交前再次确认数据源未发生切换，防止将旧数据源的水位与记录误写进新数据源
            if (await IsStorageTargetChangedAsync(targetKey, ct))
            {
                _snapshot = null;
                _snapshotTargetKey = null;
                break;
            }

            await _pendingQueue.EnqueueAsync(batch, targetKey, ct);

            _snapshot = null;
            await CommitPendingBatchWithRetryAsync(deviceId, profile.DisplayName, batch, targetKey, ct);
            await _pendingQueue.MarkCommittedAsync(batch.BatchId, ct);

            totalUploaded += collected.LocalVisits.Count;
            lastVisitId = collected.ScannedMaxVisitId;
            anchor = collected.LatestAnchor;
            scanned += scannedCount;
            Report();

            // If fewer than batchSize total rows were scanned, we reached the tip
            if (scannedCount < batchSize)
            {
                reachedTip = true;
                break;
            }
        }

        if (reported) Report(finished: true);

        return new ProfileSyncSummary(
            profile.Browser,
            profile.ProfileId,
            profile.DisplayName,
            totalUploaded,
            totalSkippedSynced,
            totalSkippedUnknown,
            lastVisitId,
            lastWarning);
    }

    private async Task<bool> IsStorageTargetChangedAsync(string? expectedTargetKey, CancellationToken ct)
    {
        if (_settingsStore is null || string.IsNullOrEmpty(expectedTargetKey))
            return false;

        var current = await _settingsStore.LoadAsync(ct);
        var currentKey = StorageTargetKey.Compute(current);
        return !string.Equals(currentKey, expectedTargetKey, StringComparison.Ordinal);
    }

    private async Task CommitPendingBatchWithRetryAsync(
        string deviceId,
        string displayName,
        PendingBatch batch,
        string? expectedTargetKey,
        CancellationToken ct)
    {
        const int maxAttempts = 4;
        var baseDelayMs = 400;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (await IsStorageTargetChangedAsync(expectedTargetKey, ct))
            {
                throw new OperationCanceledException("数据源已切换，中止旧数据源批次提交。");
            }

            try
            {
                var state = new CollectorProfileState(
                    ProfileId: batch.ProfileId,
                    Generation: batch.DatabaseGeneration,
                    LastVisitId: batch.NewLastVisitId,
                    LastScanAtUtcUs: TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow),
                    Enabled: true,
                    Anchor: batch.NewAnchor,
                    DisplayName: displayName);

                await _historyRepository.CommitCollectorBatchAsync(
                    deviceId,
                    batch.Browser,
                    batch.ProfileId,
                    state,
                    batch.Visits,
                    ct);
                return;
            }
            catch (TursoException ex) when (ex.Kind == TursoErrorKind.AuthFailed)
            {
                // Never retry 401/403
                throw;
            }
            catch (TursoException ex) when (
                attempt < maxAttempts &&
                ex.Kind is TursoErrorKind.RateLimited or TursoErrorKind.TransientServer or TursoErrorKind.Network)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(
                    (baseDelayMs * Math.Pow(2, attempt - 1)) + Random.Shared.Next(50, 250));
                _logger.LogWarning("Transient Turso error ({Kind}), retrying in {DelayMs}ms (attempt {Attempt}/{Max}).",
                    ex.Kind, (int)delay.TotalMilliseconds, attempt, maxAttempts);
                await Task.Delay(delay, ct);
            }
            catch (MySqlException ex) when (attempt < maxAttempts && ex.IsTransient)
            {
                var delay = TimeSpan.FromMilliseconds(
                    (baseDelayMs * Math.Pow(2, attempt - 1)) + Random.Shared.Next(50, 250));
                _logger.LogWarning("Transient MySQL error ({ErrorCode}), retrying in {DelayMs}ms (attempt {Attempt}/{Max}).",
                    ex.ErrorCode, (int)delay.TotalMilliseconds, attempt, maxAttempts);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static (string Generation, long LastVisitId, CollectorAnchor? Anchor) ReadExistingCheckpoint(
        string? collectorsJson,
        string browser,
        string profileId)
    {
        if (!string.IsNullOrWhiteSpace(collectorsJson))
        {
            try
            {
                var root = JsonNode.Parse(collectorsJson) as JsonObject;
                var profileNode = root?[browser.ToLowerInvariant()]?[profileId] as JsonObject;
                if (profileNode is not null)
                {
                    var gen = profileNode["generation"]?.GetValue<string>();
                    var lastId = profileNode["last_visit_id"]?.GetValue<long>() ?? 0L;
                    if (!string.IsNullOrWhiteSpace(gen))
                    {
                        CollectorAnchor? anchor = null;
                        if (profileNode["anchor"] is JsonObject saved
                            && saved["id"] is JsonValue id && id.TryGetValue<long>(out var key) && key == lastId
                            && saved["raw_time"] is JsonValue raw && raw.TryGetValue<string>(out var time)
                            && !string.IsNullOrWhiteSpace(time))
                        {
                            var hash = saved["fingerprint"] as JsonValue;
                            var ticks = saved["file_created_ticks"] as JsonValue;
                            anchor = new(key, time,
                                hash != null && hash.TryGetValue<string>(out var h) && h?.Length == 64 ? h : null,
                                ticks != null && ticks.TryGetValue<long>(out var t) ? t : null);
                        }
                        return (gen, lastId, anchor);
                    }
                }
            }
            catch
            {
                // Fall through to new generation
            }
        }

        return (Guid.NewGuid().ToString("D"), 0L, null);
    }
}
