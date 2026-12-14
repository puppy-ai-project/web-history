using System.Threading.Channels;
using HistoryManager.Collectors;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Rules;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Sync;
using Microsoft.Extensions.Logging;

namespace HistoryManager.App.Services;

public interface IBackgroundCollectionService : IDisposable
{
    bool IsPaused { get; set; }
    event Action<string>? StatusUpdated;
    event Action<int>? VisitsUploaded;
    event Action<string, long>? DeviceHeartbeatUpdated;
    event Action<IReadOnlyList<Core.Models.BrowserProfileInfo>>? ProfilesDiscovered;
    void Start(TimeSpan? interval = null);
    void RequestScan(string browser, string profileId, bool fullRescan);
    Task StopAsync();
}

/// <summary>
/// Real-time + periodic background collector (per TECHNICAL_DESIGN.md Section 6.6):
/// - FileSystemWatcher monitors browser history DB files and companion -wal files
///   with a 2-second debounce to trigger immediate incremental collection.
/// - Polling waits for the configured interval after each collection attempt.
/// - All collection runs are strictly serialized (single task per device).
/// </summary>
public sealed class BackgroundCollectionService : IBackgroundCollectionService
{
    private readonly IBrowserDiscovery _browserDiscovery;
    private readonly IInstallationIdentityService _identityService;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IHistorySyncOrchestrator _orchestrator;
    private readonly ILogger<BackgroundCollectionService> _logger;
    private readonly CollectionFailureStore? _failures;
    private readonly CollectionProgressStore? _progress;

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Browser, string ProfileId, bool FullRescan)> _manualScans = new();
    private readonly Channel<bool> _triggerChannel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _debounceCts;
    private Task? _loopTask;
    private DateTimeOffset _lastHeartbeatAt = DateTimeOffset.MinValue;

    private volatile bool _isPaused;
    public bool IsPaused
    {
        get => _isPaused;
        set { _isPaused = value; if (!value) _triggerChannel.Writer.TryWrite(true); }
    }
    public event Action<string>? StatusUpdated;
    public event Action<int>? VisitsUploaded;
    public event Action<string, long>? DeviceHeartbeatUpdated;
    public event Action<IReadOnlyList<Core.Models.BrowserProfileInfo>>? ProfilesDiscovered;

    public BackgroundCollectionService(
        IBrowserDiscovery browserDiscovery,
        IInstallationIdentityService identityService,
        IDeviceRepository deviceRepository,
        IHistorySyncOrchestrator orchestrator,
        ILogger<BackgroundCollectionService> logger,
        CollectionFailureStore? failures = null,
        CollectionProgressStore? progress = null)
    {
        _browserDiscovery = browserDiscovery;
        _identityService = identityService;
        _deviceRepository = deviceRepository;
        _orchestrator = orchestrator;
        _logger = logger;
        _failures = failures;
        _progress = progress;
        if (_orchestrator is IProfileSyncProgressSource source) source.ProgressChanged += OnProgressChanged;
    }

    private void OnProgressChanged(ProfileSyncProgress progress)
    {
        try { _progress?.Update(progress); }
        catch (Exception ex) { _logger.LogWarning("Could not persist collection progress ({ErrorType}).", ex.GetType().Name); }
    }

    private void InterruptProgress(string browser, string profileId)
    {
        try { _progress?.Interrupt(browser, profileId); }
        catch (Exception ex) { _logger.LogWarning("Could not update collection progress ({ErrorType}).", ex.GetType().Name); }
    }

    public void Start(TimeSpan? interval = null)
    {
        if (_cts is not null) return;
        var period = interval ?? TimeSpan.FromSeconds(3);
        if (period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(period, token), token);
    }

    public void RequestScan(string browser, string profileId, bool fullRescan)
    {
        _manualScans.Enqueue((browser, profileId, fullRescan));
        _triggerChannel.Writer.TryWrite(true);
    }

    public async Task StopAsync()
    {
        DisposeWatchers();
        if (_cts is null) return;
        await _cts.CancelAsync();
        if (_loopTask is not null)
        {
            try { await _loopTask; } catch (OperationCanceledException) { }
        }
        _cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    private async Task RunLoopAsync(TimeSpan period, CancellationToken ct)
    {
        // Start immediately, then wait for the configured interval after every
        // completed attempt. File changes and manual requests cannot bypass it.
        await SetupWatchersAsync(ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (IsPaused)
                {
                    await _triggerChannel.Reader.ReadAsync(ct);
                    continue;
                }

                while (_triggerChannel.Reader.TryRead(out _)) { }
                try
                {
                    await RunOnceAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Background collection tick failed ({ErrorType}).", ex.GetType().Name);
                    await RecordFailureAsync(DescribeFailure(ex), ct);
                    StatusUpdated?.Invoke("后台采集失败，请检查网络和连接设置");
                }

                await Task.Delay(period, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            DisposeWatchers();
        }
    }

    private async Task SetupWatchersAsync(CancellationToken ct)
    {
        DisposeWatchers();
        try
        {
            var profiles = await _browserDiscovery.DiscoverProfilesAsync(ct);
            var watchedDirs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in profiles.Where(x => x.IsAccessible))
            {
                var dir = Path.GetDirectoryName(p.HistoryFilePath);
                var fileName = Path.GetFileName(p.HistoryFilePath);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || !Directory.Exists(dir))
                    continue;

                if (!watchedDirs.TryGetValue(dir, out var fileSet))
                {
                    fileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    watchedDirs[dir] = fileSet;
                }
                fileSet.Add(fileName);
                fileSet.Add(fileName + "-wal");
            }

            foreach (var (dir, targetFiles) in watchedDirs)
            {
                try
                {
                    var watcher = new FileSystemWatcher(dir)
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true
                    };

                    FileSystemEventHandler handler = (_, args) =>
                    {
                        if (args.Name is not null && targetFiles.Contains(args.Name))
                        {
                            ScheduleDebouncedTrigger();
                        }
                    };

                    watcher.Changed += handler;
                    watcher.Created += handler;
                    watcher.Renamed += (s, args) =>
                    {
                        if (args.Name is not null && targetFiles.Contains(args.Name))
                        {
                            ScheduleDebouncedTrigger();
                        }
                    };

                    _watchers.Add(watcher);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not attach FileSystemWatcher to {Dir}; falling back to polling.", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Watcher discovery failed; falling back to polling.");
        }
    }

    private void ScheduleDebouncedTrigger()
    {
        if (IsPaused || _cts is null || _cts.IsCancellationRequested)
            return;

        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var token = _debounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                _triggerChannel.Writer.TryWrite(true);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var (deviceId, _) = await _identityService.GetOrCreateLocalIdentityAsync(ct: ct);
        var profiles = await _browserDiscovery.DiscoverProfilesAsync(ct);
        ProfilesDiscovered?.Invoke(profiles);
        var totalUploaded = 0;
        var inaccessible = profiles.Where(p => !p.IsAccessible).ToList();
        if (inaccessible.Count == 0 && profiles.Count > 0 && _failures is not null)
        {
            try
            {
                var previous = await _failures.ReadAsync(ct);
                // Older versions did not persist a category for this message.
                if (previous?.Category == "browser-permission" ||
                    (previous?.Category is null && previous?.Message.Contains("无法读取浏览器历史，请检查系统权限。") == true))
                    _failures.Clear();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning("Could not clear resolved permission status ({ErrorType}).", ex.GetType().Name); }
        }
        var failedProfiles = inaccessible.Count;
        string? lastFailure = inaccessible.Count > 0
            ? string.Join("；", inaccessible.Select(p => p.Browser).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(browser => WithBrowser(browser, "无法读取浏览器历史，请检查系统权限。")))
            : profiles.Count == 0 ? "未发现可采集的浏览器历史，请检查浏览器和读取权限。" : null;
        if (profiles.Count == 0) failedProfiles = 1;

        foreach (var profile in profiles.Where(p => p.IsAccessible))
        {
            ct.ThrowIfCancellationRequested();
            if (IsPaused) return;
            try
            {
                var collector = BrowserCollectorFactory.Create(profile.Browser);
                var summary = await _orchestrator.SyncProfileAsync(deviceId, profile, collector, batchSize: 200, maxBatchesPerRun: 50, ct: ct);
                totalUploaded += summary.UploadedLocalVisits;
                if (!string.IsNullOrWhiteSpace(summary.WarningOrError)) { failedProfiles++; lastFailure = WithBrowser(profile.Browser, "采集未完成，请检查浏览器权限或采集配置。"); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                InterruptProgress(profile.Browser, profile.ProfileId);
                throw;
            }
            catch (Exception ex)
            {
                InterruptProgress(profile.Browser, profile.ProfileId);
                failedProfiles++;
                lastFailure = WithBrowser(profile.Browser, DescribeFailure(ex));
                _logger.LogWarning("Browser collection failed ({ErrorType}); continuing with other profiles.", ex.GetType().Name);
            }
        }

        // Manual requests execute in this same loop, never in the UI process.
        // A failed request remains queued for a later polling cycle.
        while (_manualScans.TryPeek(out var request))
        {
            if (IsPaused) return;
            var profile = profiles.FirstOrDefault(p => p.Browser == request.Browser && p.ProfileId == request.ProfileId && p.IsAccessible);
            if (profile is null) { failedProfiles++; lastFailure = WithBrowser(request.Browser, "浏览器配置不可用，请检查浏览器权限。"); break; }
            try
            {
                var summary = await _orchestrator.SyncProfileAsync(deviceId, profile,
                    BrowserCollectorFactory.Create(profile.Browser), batchSize: 200,
                    maxBatchesPerRun: request.FullRescan ? 200 : 50,
                    resetCheckpoint: request.FullRescan, ct: ct);
                if (!string.IsNullOrWhiteSpace(summary.WarningOrError)) { failedProfiles++; lastFailure = WithBrowser(profile.Browser, "手动采集未完成，请检查浏览器权限或采集配置。"); break; }
                totalUploaded += summary.UploadedLocalVisits;
                _manualScans.TryDequeue(out _);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failedProfiles++;
                lastFailure = WithBrowser(profile.Browser, DescribeFailure(ex));
                _logger.LogWarning("Manual collection failed ({ErrorType}); will retry.", ex.GetType().Name);
                break;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(now);
        if (totalUploaded > 0)
        {
            _lastHeartbeatAt = now;
            VisitsUploaded?.Invoke(totalUploaded);
            DeviceHeartbeatUpdated?.Invoke(deviceId, nowUtcUs);
        }
        else if (now - _lastHeartbeatAt >= TimeSpan.FromSeconds(15))
        {
            await _deviceRepository.TouchLastSeenAsync(deviceId, nowUtcUs, ct);
            _lastHeartbeatAt = now;
            DeviceHeartbeatUpdated?.Invoke(deviceId, nowUtcUs);
        }

        if (lastFailure is not null) await RecordFailureAsync(lastFailure, ct,
            inaccessible.Count > 0 && failedProfiles == inaccessible.Count ? "browser-permission" : null);
        else if (profiles.Any(p => p.IsAccessible))
        {
            try { _failures?.Clear(); }
            catch (IOException) { _logger.LogWarning("Could not clear collection failure status."); }
            catch (UnauthorizedAccessException) { _logger.LogWarning("Could not clear collection failure status."); }
        }

        const string watchLabel = "定时采集";
        StatusUpdated?.Invoke(failedProfiles > 0
            ? $"{failedProfiles} 个浏览器配置采集异常，请检查连接与权限"
            : totalUploaded > 0
                ? $"{watchLabel} · 已上传 {totalUploaded} 条 · {DateTime.Now:HH:mm:ss}"
                : $"{watchLabel}运行中 · {DateTime.Now:HH:mm:ss}");
    }

    private async Task RecordFailureAsync(string message, CancellationToken ct, string? category = null)
    {
        if (_failures is null) return;
        try { await _failures.WriteAsync(message, ct, category); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogWarning("Could not persist collection failure ({ErrorType}).", ex.GetType().Name); }
    }

    private static string WithBrowser(string browser, string message)
    {
        var name = browser.ToLowerInvariant() switch
        {
            "chrome" => "Chrome",
            "edge" => "Edge",
            "brave" => "Brave",
            "firefox" => "Firefox",
            "safari" => "Safari",
            _ => "浏览器"
        };
        return $"{name}：{message}";
    }

    internal static string DescribeFailure(Exception ex) => ex switch
    {
        HistoryManager.Infrastructure.Turso.TursoException { Kind: HistoryManager.Infrastructure.Turso.TursoErrorKind.AuthFailed } => "云端授权失败，请检查 Token；后台会继续重试。",
        HistoryManager.Infrastructure.Turso.TursoException { Kind: HistoryManager.Infrastructure.Turso.TursoErrorKind.RateLimited } => "云端请求受限，后台会继续重试。",
        HistoryManager.Infrastructure.Turso.TursoException { Kind: HistoryManager.Infrastructure.Turso.TursoErrorKind.Network } => "无法连接云端，请检查网络；后台会继续重试。",
        HistoryManager.Infrastructure.Turso.TursoException { Kind: HistoryManager.Infrastructure.Turso.TursoErrorKind.SqlError } => "云端数据库查询失败，请检查数据库结构；后台会继续重试。",
        HistoryManager.Infrastructure.Turso.TursoException t => $"云端连接或采集失败（{t.Kind}），后台会继续重试。",
        UnauthorizedAccessException => "浏览器历史读取权限不足，后台会继续重试。",
        OperationCanceledException or TimeoutException => "采集或连接超时，后台会继续重试。",
        IOException => "读取浏览器数据或网络连接失败，后台会继续重试。",
        _ => $"后台采集失败（{ex.GetType().Name}），后台会继续重试。"
    };

    private void DisposeWatchers()
    {
        foreach (var w in _watchers)
        {
            try { w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (_orchestrator is IProfileSyncProgressSource source) source.ProgressChanged -= OnProgressChanged;
        DisposeWatchers();
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
