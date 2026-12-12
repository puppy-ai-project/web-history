using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HistoryManager.App.Services;
using HistoryManager.Collectors;
using HistoryManager.Collectors.Chromium;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using HistoryManager.Infrastructure.Export;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Sync;
using HistoryManager.Infrastructure.Turso;
using Microsoft.Extensions.Logging.Abstractions;

namespace HistoryManager.App.ViewModels;

public sealed class VisitItemViewModel
{
    public string Id { get; }
    public string Title { get; }
    public string Url { get; }
    public string Domain { get; }
    public string DomainInitial { get; }
    public string Browser { get; }
    public string ProfileId { get; }
    public string LocalTimeLabel { get; }

    public VisitItemViewModel(Visit visit)
    {
        Id = visit.Id;
        Title = string.IsNullOrWhiteSpace(visit.Title) ? (visit.Url ?? "(无标题)") : visit.Title;
        Url = visit.Url ?? string.Empty;
        Domain = visit.Domain ?? string.Empty;
        DomainInitial = !string.IsNullOrEmpty(Domain) ? char.ToUpperInvariant(Domain[0]).ToString() : "W";
        Browser = visit.Browser;
        ProfileId = visit.ProfileId;
        LocalTimeLabel = TimestampConverter.ToLocalDateTimeOffset(visit.VisitedAtUtcUs).ToString("MM-dd HH:mm");
    }
}

public partial class DeviceItemViewModel : ObservableObject
{
    public string Id { get; }
    public PlatformKind Platform { get; }
    public bool IsCurrentDevice { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private bool _isDisabled;

    public string PlatformLabel => Platform == PlatformKind.MacOS ? "macOS" : "Windows";
    public string StatusLabel => IsDisabled ? "已停用" : "启用中";
    public string ToggleDisableLabel => IsDisabled ? "重新启用" : "停用设备";
    public string LastSeenLabel { get; }

    public DeviceItemViewModel(Device device, string? currentDeviceId)
    {
        Id = device.Id;
        Platform = device.Platform;
        IsCurrentDevice = string.Equals(device.Id, currentDeviceId, StringComparison.OrdinalIgnoreCase);
        _name = device.Name;
        _isDisabled = device.DisabledAtUtcUs.HasValue;
        LastSeenLabel = device.LastSeenAtUtcUs.HasValue
            ? TimestampConverter.ToLocalDateTimeOffset(device.LastSeenAtUtcUs.Value).ToString("yyyy-MM-dd HH:mm:ss")
            : "从未在线";
    }

    partial void OnIsDisabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(ToggleDisableLabel));
    }
}

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IWindowPlatform _windowPlatform;
    private readonly ITursoPipelineClient _tursoClient;
    private readonly IConnectionSettingsStore _settingsStore;
    private readonly ICredentialStore _credentialStore;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IHistoryRepository _historyRepository;
    private readonly IInstallationIdentityService _identityService;
    private readonly IBrowserDiscovery _browserDiscovery;
    private readonly IPendingQueue _pendingQueue;
    private readonly IHistorySyncOrchestrator _syncOrchestrator;
    private readonly IHistoryExporter _historyExporter;
    private readonly IExternalLauncher _externalLauncher;
    private readonly IBackgroundCollectionService _backgroundCollector;

    private CancellationTokenSource? _searchDebounceCts;
    private HistoryCursor? _nextHistoryCursor;

    [ObservableProperty]
    private string _title = "HistoryManager — 浏览历史管理器";

    [ObservableProperty]
    private bool _isMaximized;

    [ObservableProperty]
    private bool _isDarkTheme;

    [ObservableProperty]
    private int _selectedNavIndex;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedBrowserFilter = "全部";

    [ObservableProperty]
    private string _domainFilter = string.Empty;

    [ObservableProperty]
    private bool _hasMoreHistory;

    [ObservableProperty]
    private bool _isBackgroundPaused;

    [ObservableProperty]
    private string _backgroundStatus = "后台采集待机";

    public string BackgroundToggleLabel => IsBackgroundPaused ? "恢复后台采集" : "暂停后台采集";
    public ObservableCollection<string> BrowserFilterOptions { get; } = ["全部"];
    public ObservableCollection<VisitItemViewModel> HistoryItems { get; } = [];

    [ObservableProperty]
    private string _tursoUrl = string.Empty;

    [ObservableProperty]
    private string _tursoToken = string.Empty;

    [ObservableProperty]
    private string _currentDeviceId = string.Empty;

    [ObservableProperty]
    private string _currentDeviceName = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = "就绪";

    [ObservableProperty]
    private string _verificationLog = "等待操作...";

    [ObservableProperty]
    private string _collectionLog = "点击「扫描本机浏览器」发现 Chrome / Edge Profile。";

    [ObservableProperty]
    private string _queueSizeDisplay = "0 B";

    [ObservableProperty]
    private bool _hasInaccessibleProfiles;

    public bool ShowMacPermissionGuide => HasInaccessibleProfiles && _windowPlatform.SupportsFullDiskAccessGuide;

    public ObservableCollection<DeviceItemViewModel> Devices { get; } = [];
    public ObservableCollection<BrowserProfileInfo> DiscoveredProfiles { get; } = [];

    public PlatformKind Platform => _windowPlatform.Platform;
    public bool WindowControlsOnLeft => _windowPlatform.WindowControlsOnLeft;
    public bool WindowControlsOnRight => !_windowPlatform.WindowControlsOnLeft;
    public string MaximizeButtonLabel => IsMaximized ? "还原窗口" : "最大化窗口";

    public bool IsConnectionTabVisible => SelectedNavIndex == 0;
    public bool IsDevicesTabVisible => SelectedNavIndex == 1;
    public bool IsCollectionTabVisible => SelectedNavIndex == 2;
    public bool IsHistoryTabVisible => SelectedNavIndex == 3;

    public string ConnectionBadgeLabel => IsConnected ? "已连接 Turso" : "未连接";
    public bool IsHistoryEmpty => HistoryItems.Count == 0;

    public event Action? MinimizeRequested;
    public event Action? MaximizeRestoreRequested;
    public event Action? CloseRequested;
    public event Action<bool>? ThemeChanged;
    public event Action<string>? CopyTextRequested;

    public MainWindowViewModel(
        IWindowPlatform windowPlatform,
        ITursoPipelineClient tursoClient,
        IConnectionSettingsStore settingsStore,
        ICredentialStore credentialStore,
        IDeviceRepository deviceRepository,
        IHistoryRepository historyRepository,
        IInstallationIdentityService identityService,
        IBrowserDiscovery browserDiscovery,
        IPendingQueue pendingQueue,
        IHistorySyncOrchestrator syncOrchestrator,
        IHistoryExporter historyExporter,
        IExternalLauncher externalLauncher,
        IBackgroundCollectionService backgroundCollector)
    {
        _windowPlatform = windowPlatform;
        _tursoClient = tursoClient;
        _settingsStore = settingsStore;
        _credentialStore = credentialStore;
        _deviceRepository = deviceRepository;
        _historyRepository = historyRepository;
        _identityService = identityService;
        _browserDiscovery = browserDiscovery;
        _pendingQueue = pendingQueue;
        _syncOrchestrator = syncOrchestrator;
        _historyExporter = historyExporter;
        _externalLauncher = externalLauncher;
        _backgroundCollector = backgroundCollector;

        _backgroundCollector.StatusUpdated += msg =>
            Dispatcher.UIThread.Post(() => BackgroundStatus = msg);
        _backgroundCollector.VisitsUploaded += count =>
            Dispatcher.UIThread.Post(() => _ = LoadHistoryAsync(reset: true, CancellationToken.None));
    }

    partial void OnIsBackgroundPausedChanged(bool value)
    {
        _backgroundCollector.IsPaused = value;
        OnPropertyChanged(nameof(BackgroundToggleLabel));
        BackgroundStatus = value ? "后台采集已暂停" : "后台采集运行中";
    }

    partial void OnSearchQueryChanged(string value) => TriggerDebouncedHistorySearch();
    partial void OnSelectedBrowserFilterChanged(string value) => TriggerDebouncedHistorySearch();
    partial void OnDomainFilterChanged(string value) => TriggerDebouncedHistorySearch();

    private void TriggerDebouncedHistorySearch()
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, ct);
                await Dispatcher.UIThread.InvokeAsync(() => LoadHistoryAsync(reset: true, ct));
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    [RelayCommand]
    private async Task SelectHistoryTabAsync(CancellationToken ct)
    {
        SelectedNavIndex = 3;
        if (HistoryItems.Count == 0 && !string.IsNullOrWhiteSpace(TursoUrl))
        {
            await LoadHistoryAsync(reset: true, ct);
        }
    }

    [RelayCommand]
    private Task RefreshHistoryAsync(CancellationToken ct) => LoadHistoryAsync(reset: true, ct);

    [RelayCommand]
    private Task LoadMoreHistoryAsync(CancellationToken ct) => LoadHistoryAsync(reset: false, ct);

    [RelayCommand]
    private void ToggleBackgroundCollection() => IsBackgroundPaused = !IsBackgroundPaused;

    [RelayCommand]
    private void CopyVisitUrl(VisitItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Url)) return;
        CopyTextRequested?.Invoke(item.Url);
        StatusMessage = $"已复制链接：{item.Domain}";
    }

    [RelayCommand]
    private async Task OpenVisitUrlAsync(VisitItemViewModel? item, CancellationToken ct)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Url)) return;
        var ok = await _externalLauncher.OpenUrlAsync(item.Url, ct);
        if (!ok)
        {
            StatusMessage = "安全拦截：仅允许打开 http:// 或 https:// 链接。";
        }
    }

    [RelayCommand]
    private async Task DeleteVisitAsync(VisitItemViewModel? item, CancellationToken ct)
    {
        if (item is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            await _historyRepository.SoftDeleteAsync([item.Id], nowUs, ct);
            HistoryItems.Remove(item);
            StatusMessage = "已软删除记录（内容已清空并保留防复活标记）。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"删除失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task ExportCsvAsync(CancellationToken ct) => ExportHistoryCoreAsync(isCsv: true, ct);

    [RelayCommand]
    private Task ExportJsonAsync(CancellationToken ct) => ExportHistoryCoreAsync(isCsv: false, ct);

    private async Task ExportHistoryCoreAsync(bool isCsv, CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            var ext = isCsv ? "csv" : "json";
            var path = Path.Combine(downloads, $"history-export-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}");
            var query = BuildCurrentHistoryQuery(cursor: null);

            var count = isCsv
                ? await _historyExporter.ExportCsvAsync(path, query, ct)
                : await _historyExporter.ExportJsonAsync(path, query, ct);

            StatusMessage = $"已导出 {count} 条记录至：{path}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private HistoryQuery BuildCurrentHistoryQuery(HistoryCursor? cursor)
    {
        return new HistoryQuery(
            SearchText: string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim(),
            Browser: SelectedBrowserFilter == "全部" ? null : SelectedBrowserFilter,
            Domain: string.IsNullOrWhiteSpace(DomainFilter) ? null : DomainFilter.Trim(),
            Cursor: cursor,
            Limit: 100);
    }

    private async Task RefreshBrowserFilterOptionsAsync(CancellationToken ct)
    {
        try
        {
            var browsers = await _historyRepository.GetDistinctBrowsersAsync(ct);
            var desired = new List<string> { "全部" };
            desired.AddRange(browsers);

            if (!BrowserFilterOptions.SequenceEqual(desired))
            {
                var current = SelectedBrowserFilter;
                BrowserFilterOptions.Clear();
                foreach (var b in desired) BrowserFilterOptions.Add(b);
                SelectedBrowserFilter = desired.Contains(current) ? current : "全部";
            }
        }
        catch
        {
            // Keep existing options on transient error
        }
    }

    private async Task LoadHistoryAsync(bool reset, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(TursoUrl))
        {
            StatusMessage = "请先在「连接与设置」中配置 Turso。";
            return;
        }

        try
        {
            if (reset)
            {
                await RefreshBrowserFilterOptionsAsync(ct);
            }
            var cursor = reset ? null : _nextHistoryCursor;
            var page = await _historyRepository.QueryAsync(BuildCurrentHistoryQuery(cursor), ct);
            ct.ThrowIfCancellationRequested();

            if (reset)
            {
                HistoryItems.Clear();
            }

            foreach (var v in page.Items)
            {
                HistoryItems.Add(new VisitItemViewModel(v));
            }

            _nextHistoryCursor = page.NextCursor;
            HasMoreHistory = page.HasMore;
            OnPropertyChanged(nameof(IsHistoryEmpty));
            StatusMessage = $"已加载 {HistoryItems.Count} 条历史记录" + (HasMoreHistory ? "（可加载更多）" : "（已全部加载）");
        }
        catch (OperationCanceledException)
        {
            // Stale search cancelled cleanly
        }
        catch (Exception ex)
        {
            StatusMessage = $"查询历史失败：{ex.Message}";
        }
    }

    partial void OnIsMaximizedChanged(bool value) => OnPropertyChanged(nameof(MaximizeButtonLabel));

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(ConnectionBadgeLabel));

    partial void OnHasInaccessibleProfilesChanged(bool value) => OnPropertyChanged(nameof(ShowMacPermissionGuide));

    partial void OnSelectedNavIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsConnectionTabVisible));
        OnPropertyChanged(nameof(IsDevicesTabVisible));
        OnPropertyChanged(nameof(IsCollectionTabVisible));
        OnPropertyChanged(nameof(IsHistoryTabVisible));
    }

    [RelayCommand]
    private void SelectConnectionTab() => SelectedNavIndex = 0;

    [RelayCommand]
    private async Task SelectDevicesTabAsync(CancellationToken ct)
    {
        SelectedNavIndex = 1;
        if (Devices.Count == 0 && !string.IsNullOrWhiteSpace(TursoUrl))
        {
            await RefreshDevicesAsync(ct);
        }
    }

    [RelayCommand]
    private async Task SelectCollectionTabAsync(CancellationToken ct)
    {
        SelectedNavIndex = 2;
        if (DiscoveredProfiles.Count == 0)
        {
            await DiscoverBrowsersAsync(ct);
        }
    }

    [RelayCommand]
    private void OpenFullDiskAccessSettings()
    {
        _windowPlatform.OpenFullDiskAccessSettings();
        StatusMessage = "已打开系统设置 → 隐私与安全性 → 完全磁盘访问权限，授权后请点击「扫描本机浏览器」。";
    }

    [RelayCommand]
    private async Task DiscoverBrowsersAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var profiles = await _browserDiscovery.DiscoverProfilesAsync(ct);
            DiscoveredProfiles.Clear();
            foreach (var p in profiles)
            {
                DiscoveredProfiles.Add(p);
            }

            HasInaccessibleProfiles = profiles.Any(p => !p.IsAccessible);

            var queueBytes = await _pendingQueue.GetCurrentSizeBytesAsync(ct);
            QueueSizeDisplay = $"{queueBytes:N0} B";
            if (profiles.Count > 0)
            {
                CollectionLog = $"已发现 {profiles.Count} 个 Chrome / Edge Profile。";
            }
            else
            {
                var checkedPaths = string.Join(Environment.NewLine,
                    ChromiumBrowserDiscovery.GetDefaultRoots().Select(r => $"  - [{r.Browser}] {r.UserDataDir} (存在: {Directory.Exists(r.UserDataDir)})"));
                CollectionLog = $"未在默认路径发现 Chrome 或 Edge 历史数据库。已检查路径：{Environment.NewLine}{checkedPaths}";
            }
            StatusMessage = profiles.Count > 0 ? CollectionLog : "未发现 Chrome 或 Edge 历史数据库。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"扫描浏览器失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task CollectProfileAsync(BrowserProfileInfo? profile, CancellationToken ct)
        => CollectProfileCoreAsync(profile, resetCheckpoint: false, maxBatches: 20, ct);

    [RelayCommand]
    private Task FullRescanProfileAsync(BrowserProfileInfo? profile, CancellationToken ct)
        => CollectProfileCoreAsync(profile, resetCheckpoint: true, maxBatches: 200, ct);

    private async Task CollectProfileCoreAsync(BrowserProfileInfo? profile, bool resetCheckpoint, int maxBatches, CancellationToken ct)
    {
        if (profile is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var (deviceId, _) = await _identityService.GetOrCreateLocalIdentityAsync(ct: ct);
            var collector = BrowserCollectorFactory.Create(profile.Browser);
            var summary = await _syncOrchestrator.SyncProfileAsync(
                deviceId,
                profile,
                collector,
                batchSize: 200,
                maxBatchesPerRun: maxBatches,
                resetCheckpoint: resetCheckpoint,
                ct: ct);

            var queueBytes = await _pendingQueue.GetCurrentSizeBytesAsync(ct);
            QueueSizeDisplay = $"{queueBytes:N0} B";

            var modeLabel = resetCheckpoint ? "全量核对" : "增量采集";
            var msg = $"[{summary.Browser}/{summary.DisplayName}] {modeLabel} — 本机上传: {summary.UploadedLocalVisits} 条 | 跳过同步: {summary.SkippedSyncedVisits} | 跳过未知来源: {summary.SkippedUnknownVisits} | 位点 ID: {summary.FinalLastVisitId}";
            if (!string.IsNullOrWhiteSpace(summary.WarningOrError))
            {
                msg += Environment.NewLine + $"提示：{summary.WarningOrError}";
            }

            CollectionLog = msg;
            StatusMessage = $"{modeLabel}完成：{summary.Browser}/{summary.DisplayName}（上传 {summary.UploadedLocalVisits} 条）";
            if (summary.UploadedLocalVisits > 0)
            {
                await LoadHistoryAsync(reset: true, ct);
            }
        }
        catch (Exception ex)
        {
            CollectionLog = $"采集失败：{ex.Message}";
            StatusMessage = CollectionLog;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Minimize() => MinimizeRequested?.Invoke();

    [RelayCommand]
    private void ToggleMaximize() => MaximizeRestoreRequested?.Invoke();

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        ThemeChanged?.Invoke(IsDarkTheme);
    }

    public async Task LoadSavedConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            var settings = await _settingsStore.LoadAsync(ct);
            if (!string.IsNullOrWhiteSpace(settings.TursoUrl))
            {
                TursoUrl = settings.TursoUrl;
            }

            var savedToken = await _credentialStore.GetSecretAsync(SavedTursoConnectionProvider.TursoTokenSecretKey, ct);
            if (!string.IsNullOrWhiteSpace(savedToken))
            {
                TursoToken = savedToken;
            }

            var (deviceId, deviceName) = await _identityService.GetOrCreateLocalIdentityAsync(ct: ct);
            CurrentDeviceId = deviceId;
            CurrentDeviceName = deviceName;

            if (!string.IsNullOrWhiteSpace(TursoUrl) && !string.IsNullOrWhiteSpace(TursoToken))
            {
                StatusMessage = "正在自动连接 Turso 并初始化...";
                try
                {
                    await _historyRepository.InitializeSchemaAsync(ct);
                    var registered = await _identityService.RegisterCurrentDeviceAsync(CurrentDeviceName, ct);
                    CurrentDeviceId = registered.Id;
                    CurrentDeviceName = registered.Name;

                    IsConnected = true;
                    SelectedNavIndex = 3; // 全部历史
                    StatusMessage = $"已自动连接到 Turso（{registered.Name}），正在加载历史并启动后台采集...";
                    _backgroundCollector.Start(TimeSpan.FromSeconds(15));
                    await LoadHistoryAsync(reset: true, ct);
                }
                catch (Exception connEx)
                {
                    IsConnected = false;
                    SelectedNavIndex = 0; // 连接与设置
                    StatusMessage = $"自动连接失败，请检查配置：{connEx.Message}";
                }
            }
            else
            {
                IsConnected = false;
                SelectedNavIndex = 0;
                StatusMessage = "请先填写 Turso URL 和 Auth Token 完成连接。";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载本地配置失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveConnectionAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var normalized = TursoUriValidator.NormalizeToPipelineUri(TursoUrl);
            if (string.IsNullOrWhiteSpace(TursoToken))
                throw new ArgumentException("Auth Token 不能为空。");

            var existing = await _settingsStore.LoadAsync(ct);
            await _settingsStore.SaveAsync(existing with { TursoUrl = TursoUrl.Trim() }, ct);
            await _credentialStore.SaveSecretAsync(SavedTursoConnectionProvider.TursoTokenSecretKey, TursoToken.Trim(), ct);

            StatusMessage = $"连接信息已保存（{normalized.Host}，Token 已存入系统安全存储）。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestAndInitializeAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        var logs = new List<string>();
        try
        {
            logs.Add("[1/3] 校验并保存连接信息...");
            var pipelineUri = TursoUriValidator.NormalizeToPipelineUri(TursoUrl);
            if (string.IsNullOrWhiteSpace(TursoToken))
                throw new ArgumentException("Auth Token 不能为空。");

            var existing = await _settingsStore.LoadAsync(ct);
            await _settingsStore.SaveAsync(existing with { TursoUrl = TursoUrl.Trim() }, ct);
            await _credentialStore.SaveSecretAsync(SavedTursoConnectionProvider.TursoTokenSecretKey, TursoToken.Trim(), ct);
            logs.Add($"      Endpoint: {pipelineUri.Host}/v2/pipeline");
            VerificationLog = string.Join(Environment.NewLine, logs);

            logs.Add("[2/3] 幂等初始化核心表 (devices / visits)...");
            VerificationLog = string.Join(Environment.NewLine, logs);
            await _historyRepository.InitializeSchemaAsync(ct);
            logs.Add("      核心表与部分索引已就绪。");
            VerificationLog = string.Join(Environment.NewLine, logs);

            logs.Add("[3/3] 注册 / 更新本机设备记录...");
            VerificationLog = string.Join(Environment.NewLine, logs);
            var registered = await _identityService.RegisterCurrentDeviceAsync(CurrentDeviceName, ct);
            CurrentDeviceId = registered.Id;
            CurrentDeviceName = registered.Name;
            logs.Add($"      本机已注册：{registered.Name} ({registered.Id})");
            VerificationLog = string.Join(Environment.NewLine, logs);

            IsConnected = true;
            _backgroundCollector.Start(TimeSpan.FromSeconds(15));
            StatusMessage = "连接测试、建表与本机设备注册均已成功！";
        }
        catch (Exception ex)
        {
            logs.Add($"[错误] {ex.Message}");
            VerificationLog = string.Join(Environment.NewLine, logs);
            StatusMessage = $"操作失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshDevicesAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var list = await _deviceRepository.ListAsync(ct);
            Devices.Clear();
            foreach (var d in list)
            {
                Devices.Add(new DeviceItemViewModel(d, CurrentDeviceId));
            }
            StatusMessage = $"已加载 {Devices.Count} 台设备。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载设备列表失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RenameDeviceAsync(DeviceItemViewModel? item, CancellationToken ct)
    {
        if (item is null || IsBusy || string.IsNullOrWhiteSpace(item.Name)) return;
        IsBusy = true;
        try
        {
            var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            await _deviceRepository.RenameAsync(item.Id, item.Name.Trim(), nowUs, ct);
            if (item.IsCurrentDevice)
            {
                CurrentDeviceName = item.Name.Trim();
                await _identityService.GetOrCreateLocalIdentityAsync(CurrentDeviceName, ct);
            }
            StatusMessage = $"设备已重命名为：{item.Name.Trim()}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"重命名失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleDeviceDisabledAsync(DeviceItemViewModel? item, CancellationToken ct)
    {
        if (item is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            long? newDisabledAt = item.IsDisabled ? null : nowUs;
            await _deviceRepository.SetDisabledAsync(item.Id, newDisabledAt, nowUs, ct);
            item.IsDisabled = newDisabledAt.HasValue;
            StatusMessage = item.IsDisabled ? $"已停用设备：{item.Name}" : $"已重新启用设备：{item.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"更新设备状态失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteDeviceAsync(DeviceItemViewModel? item, CancellationToken ct)
    {
        if (item is null || IsBusy) return;

        if (!item.IsDisabled)
        {
            StatusMessage = $"无法删除「{item.Name}」：删除前必须先手动停用该设备，请先点击「停用设备」。";
            return;
        }

        IsBusy = true;
        try
        {
            var deleted = await _deviceRepository.DeleteDisabledEmptyDeviceAsync(item.Id, ct);
            if (deleted)
            {
                Devices.Remove(item);
                StatusMessage = $"已删除已停用的空设备：{item.Name}";
            }
            else
            {
                StatusMessage = $"无法删除「{item.Name}」：该设备仍有关联的历史记录（为保护数据未删除）。";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"删除设备失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
