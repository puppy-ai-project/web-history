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
    Task StopAsync();
}

/// <summary>
/// Real-time + periodic background collector (per TECHNICAL_DESIGN.md Section 6.6):
/// - FileSystemWatcher monitors browser history DB files and companion -wal files
///   with a 2-second debounce to trigger immediate incremental collection.
/// - Periodic polling (default 30s) acts as a reliable fallback.
/// - All collection runs are strictly serialized (single task per device).
/// </summary>
public sealed class BackgroundCollectionService : IBackgroundCollectionService
{
    private readonly IBrowserDiscovery _browserDiscovery;
    private readonly IInstallationIdentityService _identityService;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IHistorySyncOrchestrator _orchestrator;
    private readonly ILogger<BackgroundCollectionService> _logger;

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Channel<bool> _triggerChannel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _debounceCts;
    private Task? _loopTask;
    private DateTimeOffset _lastHeartbeatAt = DateTimeOffset.MinValue;

    public bool IsPaused { get; set; }
    public event Action<string>? StatusUpdated;
    public event Action<int>? VisitsUploaded;
    public event Action<string, long>? DeviceHeartbeatUpdated;
    public event Action<IReadOnlyList<Core.Models.BrowserProfileInfo>>? ProfilesDiscovered;

    public BackgroundCollectionService(
        IBrowserDiscovery browserDiscovery,
        IInstallationIdentityService identityService,
        IDeviceRepository deviceRepository,
        IHistorySyncOrchestrator orchestrator,
        ILogger<BackgroundCollectionService> logger)
    {
        _browserDiscovery = browserDiscovery;
        _identityService = identityService;
        _deviceRepository = deviceRepository;
        _orchestrator = orchestrator;
        _logger = logger;
    }

    public void Start(TimeSpan? interval = null)
    {
        if (_cts is not null) return;
        var period = interval ?? TimeSpan.FromSeconds(30);
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(period, token), token);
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
        // Initial setup of FileSystemWatchers + immediate first run
        await SetupWatchersAsync(ct);
        _triggerChannel.Writer.TryWrite(true);

        // Fallback polling timer pushes a trigger every 'period'
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(period);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    _triggerChannel.Writer.TryWrite(true);
                }
            }
            catch (OperationCanceledException) { }
        }, ct);

        try
        {
            await foreach (var _ in _triggerChannel.Reader.ReadAllAsync(ct))
            {
                if (IsPaused) continue;
                try
                {
                    await RunOnceAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Background collection tick failed.");
                    StatusUpdated?.Invoke($"后台采集待机：{ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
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

        foreach (var profile in profiles.Where(p => p.IsAccessible))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var collector = BrowserCollectorFactory.Create(profile.Browser);
                var summary = await _orchestrator.SyncProfileAsync(deviceId, profile, collector, batchSize: 200, maxBatchesPerRun: 50, ct: ct);
                totalUploaded += summary.UploadedLocalVisits;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Sync failed for {Browser}/{Profile}; continuing with other profiles.", profile.Browser, profile.ProfileId);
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

        var watchLabel = _watchers.Count > 0 ? "实时监听" : "定时轮询";
        StatusUpdated?.Invoke(totalUploaded > 0
            ? $"{watchLabel} · 已上传 {totalUploaded} 条 · {DateTime.Now:HH:mm:ss}"
            : $"{watchLabel}运行中 · {DateTime.Now:HH:mm:ss}");
    }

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
        DisposeWatchers();
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
