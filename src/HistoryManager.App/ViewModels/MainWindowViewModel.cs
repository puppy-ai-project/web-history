using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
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
using HistoryManager.Infrastructure.MySql;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Sync;
using HistoryManager.Infrastructure.Turso;
using Microsoft.Extensions.Logging.Abstractions;

namespace HistoryManager.App.ViewModels;

public partial class BrowserProfileItemViewModel(BrowserProfileInfo profile) : ObservableObject
{
    public BrowserProfileInfo Profile { get; } = profile;
    public string Browser => Profile.Browser;
    public string ProfileId => Profile.ProfileId;
    public string DisplayName => Profile.DisplayName;
    public string HistoryFilePath => Profile.HistoryFilePath;
    [ObservableProperty]
    private string _lastCollectionText = "最近成功采集：暂无记录";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    private string _progressText = string.Empty;
    public bool HasProgress => !string.IsNullOrEmpty(ProgressText);
    [ObservableProperty]
    private bool _isSyncing;
    [ObservableProperty]
    private double _progressPercent;
    [ObservableProperty]
    private bool _isProgressIndeterminate;
}

public partial class VisitItemViewModel : ObservableObject
{
    public string Id { get; }
    public string Title { get; }
    public string Url { get; }
    public string Domain { get; }
    public bool HasDomain { get; }
    public string DomainInitial { get; }
    public string Browser { get; }
    internal HistoryDayGroupViewModel? HistoryGroup { get; private set; }
    public bool IsAlternateRow { get; private set; }
    public Avalonia.CornerRadius HistoryCorners { get; private set; }
    public Avalonia.Thickness HistoryOutline { get; private set; }

    [ObservableProperty]
    private int _rowNumber;

    public string RowNumberLabel => RowNumber > 0 ? RowNumber.ToString() : string.Empty;

    partial void OnRowNumberChanged(int value) => OnPropertyChanged(nameof(RowNumberLabel));

    internal void SetHistoryPosition(HistoryDayGroupViewModel group, int index)
    {
        HistoryGroup = group;
        IsAlternateRow = index % 2 != 0;
        var top = index == 0;
        var bottom = index == group.Items.Count - 1;
        HistoryCorners = new(0);
        HistoryOutline = new(0, top ? 1 : 0, 0, bottom ? 1 : 0);
        OnPropertyChanged(nameof(IsAlternateRow));
        OnPropertyChanged(nameof(HistoryCorners));
        OnPropertyChanged(nameof(HistoryOutline));
    }

    public string DeviceId { get; }
    private string _deviceName = string.Empty;
    public string DeviceName
    {
        get => _deviceName;
        internal set
        {
            if (SetProperty(ref _deviceName, value)) OnPropertyChanged(nameof(SubtitleLabel));
        }
    }
    public string ProfileId { get; }
    public long VisitedAtUtcUs { get; }
    public string TimeOnlyLabel { get; }
    public string FullTimeLabel { get; }
    public string CollectedTimeLabel { get; }
    public string DeletedTimeLabel { get; }
    public bool HasDeletedTime { get; }
    public DateOnly LocalDate { get; }
    public string DateGroupKey { get; }
    public string SubtitleLabel => HasDomain ? $"{Domain} · {DeviceName} · {FullTimeLabel}" : $"{DeviceName} · {FullTimeLabel}";
    public string DomainTimeLabel { get; }
    [ObservableProperty]
    private Avalonia.Thickness _rowBorderThickness = new(0, 0, 0, 1);

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isFavorited;

    [ObservableProperty]
    private string? _favoriteId;

    public string FavoriteActionLabel => IsFavorited ? "已收藏" : "收藏";

    partial void OnIsFavoritedChanged(bool value) => OnPropertyChanged(nameof(FavoriteActionLabel));

    [ObservableProperty]
    private Bitmap? _favicon;

    public bool HasFavicon => Favicon is not null;

    partial void OnFaviconChanged(Bitmap? value) => OnPropertyChanged(nameof(HasFavicon));

    public VisitItemViewModel(Visit visit, string deviceName)
    {
        Id = visit.Id;
        var title = BrowserTitle.Clean(visit.Title);
        Title = string.IsNullOrWhiteSpace(title) ? (visit.Url ?? "(无标题)") : title;
        Url = visit.Url ?? string.Empty;
        Domain = visit.Domain?.Trim() ?? string.Empty;
        HasDomain = !string.IsNullOrEmpty(Domain);
        DomainInitial = HasDomain ? char.ToUpperInvariant(Domain[0]).ToString() : "W";
        Browser = visit.Browser;
        DeviceId = visit.DeviceId;
        DeviceName = string.IsNullOrWhiteSpace(deviceName) ? visit.DeviceId : deviceName;
        ProfileId = visit.ProfileId;
        VisitedAtUtcUs = visit.VisitedAtUtcUs;

        var local = TimestampConverter.ToLocalDateTimeOffset(visit.VisitedAtUtcUs);
        TimeOnlyLabel = local.ToString("HH:mm");
        FullTimeLabel = local.ToString("yyyy-MM-dd HH:mm:ss");
        CollectedTimeLabel = TimestampConverter.ToLocalDateTimeOffset(visit.CreatedAtUtcUs).ToString("yyyy-MM-dd HH:mm:ss");
        HasDeletedTime = visit.DeletedAtUtcUs.HasValue;
        DeletedTimeLabel = visit.DeletedAtUtcUs.HasValue ? TimestampConverter.ToLocalDateTimeOffset(visit.DeletedAtUtcUs.Value).ToString("yyyy-MM-dd HH:mm:ss") : string.Empty;
        LocalDate = DateOnly.FromDateTime(local.Date);
        DateGroupKey = FormatDateHeader(local.Date);
        DomainTimeLabel = HasDomain ? $"{Domain} · {FullTimeLabel}" : FullTimeLabel;
    }

    private static string FormatDateHeader(DateTime date)
    {
        var today = DateTime.Now.Date;
        var dow = date.DayOfWeek switch
        {
            DayOfWeek.Monday => "周一",
            DayOfWeek.Tuesday => "周二",
            DayOfWeek.Wednesday => "周三",
            DayOfWeek.Thursday => "周四",
            DayOfWeek.Friday => "周五",
            DayOfWeek.Saturday => "周六",
            _ => "周日"
        };
        if (date == today) return $"今天 · {date:yyyy年MM月dd日} · {dow}";
        if (date == today.AddDays(-1)) return $"昨天 · {date:yyyy年MM月dd日} · {dow}";
        return $"{date:yyyy年MM月dd日} · {dow}";
    }
}

public sealed record HistoryFooterRow(bool HasMore);

public sealed record HistoryDetailRow(VisitItemViewModel Visit);

public partial class HistoryDayGroupViewModel : ObservableObject
{
    private readonly Action<HistoryDayGroupViewModel, bool>? _onDaySelectionChanged;
    private bool _suppressSelectionCallback;

    public DateOnly LocalDate { get; }
    public string DateHeader { get; }
    private long _totalCount;
    public long TotalCount { get => _totalCount; private set => SetProperty(ref _totalCount, value); }
    public string CountLabel => $"{TotalCount:N0} 条记录";
    public ObservableCollection<VisitItemViewModel> Items { get; }

    [ObservableProperty]
    private bool _isDaySelected;

    public HistoryDayGroupViewModel(
        DateOnly localDate,
        string dateHeader,
        IEnumerable<VisitItemViewModel> items,
        long? totalCount = null,
        bool isDaySelected = false,
        Action<HistoryDayGroupViewModel, bool>? onDaySelectionChanged = null)
    {
        LocalDate = localDate;
        DateHeader = dateHeader;
        _onDaySelectionChanged = onDaySelectionChanged;
        _suppressSelectionCallback = true;
        _isDaySelected = isDaySelected;
        _suppressSelectionCallback = false;

        var list = items.ToList();
        TotalCount = totalCount.HasValue ? Math.Max(totalCount.Value, list.Count) : list.Count;
        for (var i = 0; i < list.Count; i++)
        {
            list[i].RowBorderThickness = i == list.Count - 1
                ? new Avalonia.Thickness(0)
                : new Avalonia.Thickness(0, 0, 0, 1);
        }
        Items = new ObservableCollection<VisitItemViewModel>(list);
    }

    partial void OnIsDaySelectedChanged(bool value)
    {
        if (_suppressSelectionCallback) return;
        _onDaySelectionChanged?.Invoke(this, value);
    }

    public void SetDaySelectedSilent(bool value)
    {
        _suppressSelectionCallback = true;
        try
        {
            IsDaySelected = value;
        }
        finally
        {
            _suppressSelectionCallback = false;
        }
    }

    public void AppendItems(IEnumerable<VisitItemViewModel> items, long? totalCount = null)
    {
        var list = items.ToList();
        if (list.Count == 0) return;
        if (Items.Count > 0) Items[^1].RowBorderThickness = new Avalonia.Thickness(0, 0, 0, 1);
        for (var i = 0; i < list.Count; i++)
        {
            list[i].RowBorderThickness = i == list.Count - 1 ? new Avalonia.Thickness(0) : new Avalonia.Thickness(0, 0, 0, 1);
            Items.Add(list[i]);
        }
        TotalCount = Math.Max(totalCount ?? TotalCount, Items.Count);
        OnPropertyChanged(nameof(CountLabel));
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
    private bool _isEditingName;

    [ObservableProperty]
    private string _editingName = string.Empty;

    [ObservableProperty]
    private bool _isDisabled;

    [ObservableProperty]
    private bool _isFilterSelected;

    public string PlatformLabel => Platform == PlatformKind.MacOS ? "macOS" : "Windows";
    public string StatusLabel => IsDisabled ? "已停用" : "启用中";
    public string ToggleDisableLabel => IsDisabled ? "重新启用" : "停用设备";
    [ObservableProperty]
    private string _lastSeenLabel;

    public DeviceItemViewModel(Device device, string? currentDeviceId)
    {
        Id = device.Id;
        Platform = device.Platform;
        IsCurrentDevice = string.Equals(device.Id, currentDeviceId, StringComparison.OrdinalIgnoreCase);
        _name = device.Name;
        _isDisabled = device.DisabledAtUtcUs.HasValue;
        _lastSeenLabel = device.LastSeenAtUtcUs.HasValue
            ? TimestampConverter.ToLocalDateTimeOffset(device.LastSeenAtUtcUs.Value).ToString("yyyy-MM-dd HH:mm:ss")
            : "从未在线";
    }

    public void UpdateLastSeen(long lastSeenAtUtcUs)
    {
        LastSeenLabel = TimestampConverter.ToLocalDateTimeOffset(lastSeenAtUtcUs).ToString("yyyy-MM-dd HH:mm:ss");
    }

    public void BeginEdit()
    {
        EditingName = Name;
        IsEditingName = true;
    }

    public void CancelEdit()
    {
        EditingName = Name;
        IsEditingName = false;
    }

    partial void OnIsDisabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(ToggleDisableLabel));
    }
}

public partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty] private string _historyLoadingText = "正在加载历史记录…";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MigrationPercentLabel))]
    private int _migrationPercent;
    public string MigrationPercentLabel => $"{MigrationPercent}%";
    [ObservableProperty] private bool _isMigratingHistory;

    private async Task InitializeHistoryWithProgressAsync(CancellationToken ct)
    {
        var active = true;
        try
        {
            HistoryLoadingText = "正在检查历史记录指纹…";
            await HistorySchemaStartup.InitializeAsync(_historyRepository, _activeStorageTargetKey ?? "", ct, (done, total) =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (!active || total <= 0) return;
                    IsMigratingHistory = true;
                    MigrationPercent = (int)Math.Min(100, 100d * done / total);
                    HistoryLoadingText = $"正在生成历史记录指纹  {done:N0} / {total:N0} 条  ·  {MigrationPercent}%";
                }, DispatcherPriority.Send));
        }
        finally
        {
            active = false;
            IsMigratingHistory = false;
            HistoryLoadingText = "正在加载历史记录…";
        }
    }

    private sealed class HistoryListState
    {
        public ObservableCollection<VisitItemViewModel> Items { get; } = [];
        public ObservableCollection<HistoryDayGroupViewModel> Groups { get; } = [];
        public HashSet<DateOnly> SelectedDays { get; } = [];
        public Dictionary<DateOnly, long> DailyCounts { get; set; } = new();
        public HistoryCursor? Cursor;
        public long Total;
        public bool HasMore;
        public bool Searching;
        public bool Loaded;
        public bool Dirty;
        public long Generation;
        public int LoadMoreGate;
        public CancellationTokenSource? SearchDebounce;
    }
    private readonly HistoryListState _historyState = new();
    private readonly HistoryListState _trashState = new();
    private HistoryListState _activeHistoryState => _historyState;
    private readonly IWindowPlatform _windowPlatform;
    private readonly ICloudProviderRegistry _cloudProviders;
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
    private readonly IFaviconService? _faviconService;
    private readonly IAppUpdateService? _updateService;
    private readonly IFavoriteRepository? _favoriteRepository;
    private readonly IStartupService? _startupService;
    private bool _suppressLaunchAtLoginSync;
    private bool _hasLoadedInitialConnection;
    private bool _initialConnectionLoading = true;

    private CancellationTokenSource? _searchDebounceCts { get => _activeHistoryState.SearchDebounce; set => _activeHistoryState.SearchDebounce = value; }
    private HistoryCursor? _nextHistoryCursor { get => _activeHistoryState.Cursor; set => _activeHistoryState.Cursor = value; }
    private Dictionary<DateOnly, long> _dailyTotalCounts { get => _activeHistoryState.DailyCounts; set => _activeHistoryState.DailyCounts = value; }

    [ObservableProperty]
#if DEBUG
    private string _title = "HistoryManager-Dev — 浏览历史管理器";
    public string AppDisplayName => "HistoryManager-Dev";
#else
    private string _title = "HistoryManager — 浏览历史管理器";
    public string AppDisplayName => "HistoryManager";
#endif

    [ObservableProperty]
    private bool _isMaximized;

    [ObservableProperty]
    private string _themeMode = "system";

    public bool IsThemeSystem => ThemeMode == "system";
    public bool IsThemeLight => ThemeMode == "light";
    public bool IsThemeDark => ThemeMode == "dark";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    private bool _isPreferencesOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    private bool _isStorageSetupModalVisible;

    public bool IsAnyModalOpen =>
        IsPreferencesOpen || IsFavoriteModalVisible || IsConfirmModalVisible || IsStorageSetupModalVisible;

    [ObservableProperty]
    private string _storageSetupModalError = string.Empty;

    [ObservableProperty]
    private bool _isStorageSetupError;

    public bool HasStorageSetupMessage => !string.IsNullOrWhiteSpace(StorageSetupModalError);

    partial void OnStorageSetupModalErrorChanged(string value)
        => OnPropertyChanged(nameof(HasStorageSetupMessage));

    [ObservableProperty]
    private int _selectedNavIndex = 3;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isSearching;

    public bool CanFilterHistory => IsConnected;
    public bool CanExecuteHistorySearch => IsConnected && !IsSearching;

    [ObservableProperty]
    private bool _isSearchPanelExpanded = true;

    [ObservableProperty]
    private string _selectedSearchField = "全部";

    public string SearchPanelToggleLabel => IsSearchPanelExpanded ? "收起筛选" : "展开筛选";
    public IReadOnlyList<string> SearchFieldOptions { get; } = ["全部", "标题", "网址", "域名"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    private string _searchQuery = string.Empty;

    public bool HasSearchQuery => !string.IsNullOrEmpty(SearchQuery);

    [RelayCommand]
    private void ClearSearchQuery()
    {
        SearchQuery = string.Empty;
    }

    [ObservableProperty]
    private string _selectedBrowserFilter = "全部";

    [ObservableProperty]
    private string _domainFilter = string.Empty;

    [ObservableProperty]
    private bool _hasMoreHistory;

    [ObservableProperty]
    private bool _isLoadingMore;

    public bool ShowEndOfHistory => !HasMoreHistory && !IsHistoryEmpty && !IsLoadingMore && !IsHistoryLoading;

    [ObservableProperty]
    private bool _isBackgroundPaused;

#if DEBUG
    public bool IsProductionBuild => false;
    public string LaunchAtLoginDescription => "调试版不注册开机启动，关闭窗口后后台进程退出。";
#else
    public bool IsProductionBuild => true;
    public string LaunchAtLoginDescription => "登录系统后自动启动后台服务；关闭此项不会停止后台采集。";
#endif

    [ObservableProperty]
    private bool _isLaunchAtLoginEnabled = true;

    partial void OnIsLaunchAtLoginEnabledChanged(bool value)
    {
        if (_suppressLaunchAtLoginSync) return;
        _ = ApplyLaunchAtLoginPreferenceAsync(value);
    }

    private readonly SemaphoreSlim _launchAtLoginLock = new(1, 1);
    private readonly SemaphoreSlim _ensureBackgroundLock = new(1, 1);

    public async Task EnsureBackgroundAgentAsync(CancellationToken ct = default)
    {
        if (!IsProductionBuild || _startupService is null) return;
        await _ensureBackgroundLock.WaitAsync(ct);
        try
        {
            await _startupService.EnsureAgentRunningAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            BackgroundStatus = "后台服务未运行，请检查系统后台运行权限";
        }
        finally { _ensureBackgroundLock.Release(); }
    }

    public async Task SyncLaunchAtLoginOnStartupAsync(bool desiredLaunchAtLogin, CancellationToken ct = default)
    {
        if (_startupService is null) return;
        try
        {
            try
            {
                var currentlyEnabled = await _startupService.IsEnabledAsync(ct);
                if (desiredLaunchAtLogin != currentlyEnabled)
                {
                    await _startupService.SetEnabledAsync(desiredLaunchAtLogin, ct);
                }
            }
            finally
            {
                await _startupService.EnsureAgentRunningAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            ShowToast("无法更新开机启动设置，请检查系统登录项设置。");
        }
    }

    private async Task ApplyLaunchAtLoginPreferenceAsync(bool enabled)
    {
        if (!IsProductionBuild) return;
        await _launchAtLoginLock.WaitAsync();
        var saved = false;
        try
        {
            var current = await _settingsStore.LoadAsync();
            await _settingsStore.SaveAsync(current with { LaunchAtLogin = enabled });
            saved = true;
            if (_startupService is not null)
            {
                try { await _startupService.SetEnabledAsync(enabled); }
                finally { await _startupService.EnsureAgentRunningAsync(); }
            }
            if (IsLaunchAtLoginEnabled == enabled)
                ShowToast(enabled ? "已开启开机自动启动。" : "已关闭开机自动启动。");
        }
        catch
        {
            if (IsLaunchAtLoginEnabled == enabled)
            {
                if (!saved)
                {
                    _suppressLaunchAtLoginSync = true;
                    IsLaunchAtLoginEnabled = !enabled;
                    _suppressLaunchAtLoginSync = false;
                }
                ShowToast(saved ? "设置已保存，但系统启动项更新失败；下次启动将重试。" : "无法保存开机启动设置。");
            }
        }
        finally { _launchAtLoginLock.Release(); }
    }

    private readonly CollectionPreferenceStore _collectionPreferences = new();
    private readonly SemaphoreSlim _collectionPreferenceLock = new(1, 1);

    private async Task SetAgentPausedAsync(bool paused)
    {
        await _collectionPreferenceLock.WaitAsync();
        try
        {
            await _collectionPreferences.WriteEnabledAsync(!paused);
            var accepted = await HeadlessSyncAgentHost.SendControlAsync(new("reload-preferences"));
            if (IsBackgroundPaused == paused)
                BackgroundStatus = accepted ? (paused ? "后台采集已暂停" : "后台采集已恢复")
                    : "采集设置已保存，后台服务将在启动后读取";
        }
        catch
        {
            if (IsBackgroundPaused == paused)
            {
                _suppressAgentPauseSync = true;
                IsBackgroundPaused = !paused;
                _suppressAgentPauseSync = false;
                OnPropertyChanged(nameof(BackgroundToggleLabel));
                OnPropertyChanged(nameof(IsBackgroundActive));
                BackgroundStatus = "无法保存采集设置，请检查本地存储权限";
            }
        }
        finally { _collectionPreferenceLock.Release(); }
    }

    private readonly CollectionFailureStore _collectionFailures = new();
    private DispatcherTimer? _failureRefreshTimer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCollectionFailure))]
    private string _collectionFailure = string.Empty;
    public bool HasCollectionFailure => !string.IsNullOrEmpty(CollectionFailure);

    private async Task RefreshCollectionFailureAsync()
    {
        try
        {
            var failure = await _collectionFailures.ReadAsync();
            CollectionFailure = failure is null ? string.Empty : $"后台采集历史记录失败 · {failure.Time.LocalDateTime:MM-dd HH:mm:ss}：{failure.Message}";
        }
        catch { /* Keep the last visible error if the status file is temporarily unavailable. */ }
    }

    [ObservableProperty]
    private string _backgroundStatus = "后台采集待机";

    public bool IsBackgroundActive
    {
        get => !IsBackgroundPaused;
        set => IsBackgroundPaused = !value;
    }

    public string BackgroundToggleLabel => IsBackgroundPaused ? "恢复后台采集" : "暂停后台采集";
    [ObservableProperty]
    private string _selectedDateRange = "all";

    public IReadOnlyList<string> HourOptions { get; } = Enumerable.Range(0, 24).Select(i => i.ToString("00")).ToList();
    public IReadOnlyList<string> MinuteOptions { get; } = Enumerable.Range(0, 60).Select(i => i.ToString("00")).ToList();

    [ObservableProperty]
    private DateTime? _filterStartDate;

    [ObservableProperty]
    private string _filterStartHour = "00";

    [ObservableProperty]
    private string _filterStartMinute = "00";

    [ObservableProperty]
    private DateTime? _filterEndDate;

    [ObservableProperty]
    private string _filterEndHour = "23";

    [ObservableProperty]
    private string _filterEndMinute = "59";

    private bool _suppressDateSync;

    public bool HasStartDate => FilterStartDate.HasValue;
    public bool HasEndDate => FilterEndDate.HasValue;
    public bool HasDateRangeFilter =>
        FilterStartDate.HasValue ||
        FilterEndDate.HasValue ||
        FilterStartHour != "00" ||
        FilterStartMinute != "00" ||
        FilterEndHour != "23" ||
        FilterEndMinute != "59";

    partial void OnFilterStartHourChanged(string value) => OnPropertyChanged(nameof(HasDateRangeFilter));
    partial void OnFilterStartMinuteChanged(string value) => OnPropertyChanged(nameof(HasDateRangeFilter));
    partial void OnFilterEndHourChanged(string value) => OnPropertyChanged(nameof(HasDateRangeFilter));
    partial void OnFilterEndMinuteChanged(string value) => OnPropertyChanged(nameof(HasDateRangeFilter));

    [ObservableProperty]
    private string _selectedDeviceFilterId = "all";

    [ObservableProperty]
    private int _selectedVisitCount;

    [ObservableProperty]
    private bool _isBatchMode;

    [ObservableProperty]
    private bool _isStickyHeaderVisible;

    public bool ShowStickyHeader => IsStickyHeaderVisible && !IsHistoryLoading;

    partial void OnIsStickyHeaderVisibleChanged(bool value)
        => OnPropertyChanged(nameof(ShowStickyHeader));

    [ObservableProperty]
    private string _stickyDateHeaderTitle = string.Empty;

    [ObservableProperty]
    private string _stickyDateHeaderCount = string.Empty;

    [ObservableProperty]
    private HistoryDayGroupViewModel? _stickyDayGroup;

    public bool IsStickyDaySelected
    {
        get => StickyDayGroup?.IsDaySelected ?? false;
        set
        {
            if (StickyDayGroup is not null && StickyDayGroup.IsDaySelected != value)
            {
                StickyDayGroup.IsDaySelected = value;
                OnPropertyChanged();
            }
        }
    }

    partial void OnStickyDayGroupChanged(HistoryDayGroupViewModel? value)
        => OnPropertyChanged(nameof(IsStickyDaySelected));

    public string BatchModeLabel => IsBatchMode ? "退出批量" : "批量操作";

    public bool IsDateAll => SelectedDateRange == "all";
    public bool IsDateToday => SelectedDateRange == "today";
    public bool IsDateYesterday => SelectedDateRange == "yesterday";
    public bool IsDateWeek => SelectedDateRange == "week";
    public bool IsDeviceAll => SelectedDeviceFilterId == "all";
    [ObservableProperty]
    private long _totalHistoryCount;

    public bool HasSelectedVisits => SelectedVisitCount > 0;
    public string SelectedVisitsLabel => $"已选择 {SelectedVisitCount} 项";
    public string VisibleHistoryCountLabel => TotalHistoryCount > HistoryItems.Count
        ? $"共 {TotalHistoryCount:N0} 条记录（已加载 {HistoryItems.Count:N0}）"
        : $"共 {TotalHistoryCount:N0} 条记录";

    // A single virtualizing panel must see both headers and individual visits.
    public ObservableCollection<object> HistoryRows { get; } = new();
    public ObservableCollection<HistoryDayGroupViewModel> HistoryDayGroups => _activeHistoryState.Groups;
    public ObservableCollection<string> BrowserFilterOptions { get; } = ["全部", "chrome", "edge", "brave", "firefox", "safari"];
    public ObservableCollection<VisitItemViewModel> HistoryItems => _activeHistoryState.Items;
    private HashSet<DateOnly> _selectedDayGroups => _activeHistoryState.SelectedDays;
    private bool _suppressItemSelectionCountUpdate;

    [ObservableProperty]
    private string _tursoUrl = string.Empty;

    [ObservableProperty]
    private string _tursoToken = string.Empty;

    [ObservableProperty]
    private string _mysqlHost = string.Empty;

    [ObservableProperty]
    private string _mysqlPortText = "3306";

    [ObservableProperty]
    private string _mysqlDatabase = string.Empty;

    [ObservableProperty]
    private string _mysqlUsername = string.Empty;

    [ObservableProperty]
    private string _mysqlPassword = string.Empty;

    [ObservableProperty]
    private string _mysqlSslMode = "Preferred";

    [ObservableProperty]
    private bool _isMysqlHostVisible;

    [ObservableProperty]
    private bool _isMysqlPortVisible;

    [ObservableProperty]
    private bool _isMysqlUsernameVisible;

    [ObservableProperty]
    private bool _isMysqlPasswordVisible;

    partial void OnTursoUrlChanged(string value) => NotifyStorageActionStateChanged();
    partial void OnMysqlHostChanged(string value) => NotifyStorageActionStateChanged();
    partial void OnMysqlPortTextChanged(string value) => NotifyStorageActionStateChanged();
    partial void OnMysqlDatabaseChanged(string value) => NotifyStorageActionStateChanged();
    partial void OnMysqlUsernameChanged(string value) => NotifyStorageActionStateChanged();

    public IReadOnlyList<string> MysqlSslModeOptions { get; } = ["Preferred", "Required", "None"];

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
    private string _faviconCacheInfo = "暂无缓存";

    // Software Update UI State (matching nova-launch About tab)
    public string AppVersionLabel => $"v{_updateService?.CurrentVersion ?? AppUpdateService.DefaultCurrentVersion}";
    public string UpdateSourceLabel => $"GitHub Releases ({_updateService?.RepositorySlug ?? AppUpdateService.DefaultRepositorySlug})";

    [ObservableProperty]
    private string _updateStatusText = "点击「检查更新」获取最新版本";

    [ObservableProperty]
    private bool _isUpdateChecking;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _isUpdateDownloading;

    [ObservableProperty]
    private bool _isUpdateDownloaded;

    [ObservableProperty]
    private bool _isUpdateInstalling;

    [ObservableProperty]
    private bool _isUpdateFailed;

    [ObservableProperty]
    private bool _isUpdateUpToDate;

    [ObservableProperty]
    private double _updateProgressPercent;

    [ObservableProperty]
    private bool _isUpdateProgressIndeterminate;

    [ObservableProperty]
    private string _updateProgressDetail = string.Empty;

    [ObservableProperty]
    private string _updateSpeedText = string.Empty;

    [ObservableProperty]
    private string _updateDownloadedPath = string.Empty;

    public string CheckUpdateButtonLabel => IsUpdateChecking ? "检查中…" : "检查更新";
    public string InstallUpdateButtonLabel => IsUpdateInstalling ? "安装中…" : "重启安装";
    public bool ShowCheckUpdateButton => !IsUpdateAvailable && !IsUpdateDownloading && !IsUpdateDownloaded && !IsUpdateInstalling;
    public bool ShowSecondaryCheckUpdateButton => (IsUpdateAvailable || IsUpdateDownloaded) && !IsUpdateDownloading && !IsUpdateInstalling;
    public bool ShowInstallUpdateButton => IsUpdateDownloaded || IsUpdateInstalling;
    public bool ShowUpdateStatusRow => !IsUpdateDownloading;
    public bool HasNewVersionBadge => IsUpdateAvailable || IsUpdateDownloaded;

    [ObservableProperty]
    private string _latestAvailableVersionLabel = string.Empty;

    [ObservableProperty]
    private bool _hasInaccessibleProfiles;

    [ObservableProperty]
    private string _inaccessibleBrowsersSummary = string.Empty;

    public bool ShowPermissionBanner => HasInaccessibleProfiles;
    public bool ShowMacPermissionGuide => HasInaccessibleProfiles && _windowPlatform.SupportsFullDiskAccessGuide;

    public ObservableCollection<DeviceItemViewModel> Devices { get; } = [];
    public ObservableCollection<BrowserProfileItemViewModel> DiscoveredProfiles { get; } = [];
    private readonly CollectionProgressStore _collectionProgress = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHistorySyncProgress))]
    private string _historySyncProgress = string.Empty;
    public bool HasHistorySyncProgress => !string.IsNullOrEmpty(HistorySyncProgress);
    [ObservableProperty]
    private double _historySyncPercent;
    [ObservableProperty]
    private bool _historySyncIndeterminate;
    [ObservableProperty]
    private string _historySyncBrowser = string.Empty;
    [ObservableProperty]
    private string _historySyncStateLabel = string.Empty;
    [ObservableProperty]
    private string _historySyncDetailText = string.Empty;
    [ObservableProperty]
    private string _historySyncPercentLabel = string.Empty;
    [ObservableProperty]
    private bool _isHistorySyncInterrupted;

    private static string FormatBrowserTitle(string? browser) => (browser ?? string.Empty).ToLowerInvariant() switch
    {
        "chrome" => "Chrome",
        "edge" => "Edge",
        "brave" => "Brave",
        "firefox" => "Firefox",
        "safari" => "Safari",
        var other when !string.IsNullOrWhiteSpace(other) => other,
        _ => "浏览器"
    };

    private static double? CollectionPercent(CollectionProgressStore.Entry entry)
    {
        if (entry.State == "completed") return 100;
        if (!entry.Total.HasValue) return null;
        if (entry.Total.Value <= 0) return 0;
        return Math.Clamp(100.0 * entry.Scanned / entry.Total.Value, 0, 99);
    }

    private void RefreshCollectionProgress()
    {
        try
        {
            IReadOnlyList<CollectionProgressStore.Entry> entries = _collectionProgress.ReadFullSync();
            var current = entries.Where(x => x.State == "syncing").OrderByDescending(x => x.UpdatedAt).FirstOrDefault()
                          ?? entries.Where(x => x.State is "waiting" or "interrupted").OrderByDescending(x => x.UpdatedAt).FirstOrDefault();
            var currentPercent = current is null ? null : CollectionPercent(current);
            HistorySyncPercent = currentPercent ?? 0;
            HistorySyncIndeterminate = !currentPercent.HasValue;
            if (current is null)
            {
                HistorySyncBrowser = string.Empty;
                HistorySyncStateLabel = string.Empty;
                HistorySyncDetailText = string.Empty;
                HistorySyncPercentLabel = string.Empty;
                IsHistorySyncInterrupted = false;
                HistorySyncProgress = string.Empty;
            }
            else
            {
                HistorySyncBrowser = current.Browser;
                IsHistorySyncInterrupted = current.State == "interrupted";
                HistorySyncStateLabel = current.State switch
                {
                    "syncing" => "全量同步中",
                    "interrupted" => "等待重试",
                    _ => "等待同步"
                };
                HistorySyncDetailText = $"{FormatBrowserTitle(current.Browser)} · {current.ProfileId} · 已上传 {current.Uploaded:N0} 条";
                HistorySyncPercentLabel = currentPercent.HasValue ? $"{currentPercent.Value:0}%" : "计算中…";
                HistorySyncProgress =
                    $"{(current.State == "syncing" ? "正在同步" : current.State == "interrupted" ? "同步中断，等待重试" : "等待同步")}：{current.Browser} / {current.ProfileId} · 全量同步 · {(currentPercent.HasValue ? $"{currentPercent.Value:0}%" : "正在计算进度")} · 已上传 {current.Uploaded:N0} 条";
            }
            foreach (var item in DiscoveredProfiles)
            {
                var entry = entries.FirstOrDefault(x => x.Browser.Equals(item.Browser, StringComparison.OrdinalIgnoreCase) && x.ProfileId.Equals(item.ProfileId, StringComparison.OrdinalIgnoreCase));
                item.IsSyncing = entry?.State is "syncing" or "waiting" && !IsBackgroundPaused && DateTimeOffset.UtcNow - entry.UpdatedAt <= TimeSpan.FromMinutes(2);
                const string label = "全量同步";
                var percent = entry is null ? null : CollectionPercent(entry);
                item.ProgressPercent = percent ?? 0;
                item.IsProgressIndeterminate = !percent.HasValue;
                item.ProgressText = entry is null ? string.Empty : entry.State switch
                {
                    "completed" => $"{label}完成 · 已上传 {entry.Uploaded:N0} 条",
                    "interrupted" => $"{label}中断，将重试 · 已上传 {entry.Uploaded:N0} 条",
                    _ when IsBackgroundPaused => $"{label}已暂停 · 已上传 {entry.Uploaded:N0} 条",
                    "waiting" => $"{label}等待下一批 · 已上传 {entry.Uploaded:N0} 条",
                    _ when DateTimeOffset.UtcNow - entry.UpdatedAt > TimeSpan.FromMinutes(2) => $"{label}等待中 · 已上传 {entry.Uploaded:N0} 条",
                    _ => $"{label}中 · 已上传 {entry.Uploaded:N0} 条"
                };
                if (entry is not null && entry.State != "completed") item.ProgressText += percent.HasValue ? $" · {percent.Value:0}%" : " · 正在计算进度";
            }
        }
        catch { /* Keep the previous status if the shared file cannot be read. */ }
    }

    public PlatformKind Platform => _windowPlatform.Platform;
    public bool WindowControlsOnLeft => _windowPlatform.WindowControlsOnLeft;
    public bool WindowControlsOnRight => !_windowPlatform.WindowControlsOnLeft;
    public string MaximizeButtonLabel => Platform == PlatformKind.MacOS
        ? (IsMaximized ? "退出全屏" : "进入全屏")
        : (IsMaximized ? "还原窗口" : "最大化窗口");

    public bool IsConnectionTabVisible => SelectedNavIndex == 0;
    public bool IsDevicesTabVisible => SelectedNavIndex == 1;
    public bool IsCollectionTabVisible => SelectedNavIndex == 2;
    public bool IsHistoryTabVisible => SelectedNavIndex == 3;
    public bool IsTrashTabVisible => SelectedNavIndex == 5;
    public bool IsHistoryListVisible => IsHistoryTabVisible || IsTrashTabVisible;
    public string HistoryListTitle => IsTrashTabVisible ? "回收站" : "浏览历史记录";
    public string EmptyHistoryMessage => IsTrashTabVisible ? "回收站中没有匹配的记录" : "没有找到匹配的浏览记录";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrashError))]
    private string _trashError = string.Empty;
    public bool HasTrashError => IsTrashTabVisible && !string.IsNullOrWhiteSpace(TrashError);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDeletedDateFilter))]
    private DateTime? _deletedStartDate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDeletedDateFilter))]
    private DateTime? _deletedEndDate;
    public bool HasDeletedDateFilter => DeletedStartDate.HasValue || DeletedEndDate.HasValue;

    [RelayCommand]
    private void ClearDeletedDateFilter()
    {
        DeletedStartDate = null;
        DeletedEndDate = null;
        _ = LoadTrashAsync(reset: true, CancellationToken.None);
    }
    public bool IsManagementTabVisible => SelectedNavIndex is 0 or 1 or 2;

    [ObservableProperty]
    private ICloudStorageProvider? _selectedCloudProvider;

    [ObservableProperty]
    private string _activeCloudProviderId = StorageTargetKey.TursoProviderId;

    private string? _activeStorageTargetKey;

    public IReadOnlyList<ICloudStorageProvider> AvailableCloudProviders => _cloudProviders.Providers;

    public bool IsMySqlProviderSelected =>
        StorageTargetKey.NormalizeProviderId(SelectedCloudProvider?.ProviderId) == StorageTargetKey.MySqlProviderId;

    public bool IsTursoProviderSelected => !IsMySqlProviderSelected;

    public string ActiveCloudProviderDisplayName =>
        _cloudProviders.GetProvider(ActiveCloudProviderId).DisplayName;

    public string ConnectionBadgeLabel => IsConnected
        ? $"已连接 · {ActiveCloudProviderDisplayName}"
        : "未连接";

    public bool IsSwitchingStorageTarget =>
        IsConnected && IsSelectedStorageDifferentFromActive();

    public string StorageActionHint => IsSwitchingStorageTarget
        ? $"当前生效数据源：{ActiveCloudProviderDisplayName}。点击「切换」并输入 1 确认后，将自动保存连接信息、验证连接、初始化表并切换到 {SelectedCloudProvider?.DisplayName ?? "目标数据源"}，切换成功后软件将自动重启。"
        : $"当前生效数据源：{ActiveCloudProviderDisplayName}。「测试连接」仅检测连通性；「保存连接」仅保存表单参数；「切换」会自动保存、验证并切换/应用为当前数据源。";

    private string? ComputeEditedStorageTargetKey(string? providerId)
    {
        var normalized = StorageTargetKey.NormalizeProviderId(providerId);
        if (normalized == StorageTargetKey.MySqlProviderId)
        {
            var port = int.TryParse(MysqlPortText?.Trim(), out var parsed) && parsed is > 0 and <= 65535 ? parsed : 3306;
            return StorageTargetKey.Compute(new ConnectionSettings(
                TursoUrl: null,
                CloudProviderId: StorageTargetKey.MySqlProviderId,
                MysqlHost: MysqlHost,
                MysqlPort: port,
                MysqlDatabase: MysqlDatabase,
                MysqlUsername: MysqlUsername,
                MysqlSslMode: MysqlSslMode));
        }

        return StorageTargetKey.Compute(new ConnectionSettings(
            TursoUrl: TursoUrl,
            CloudProviderId: StorageTargetKey.TursoProviderId));
    }

    private bool IsSelectedStorageDifferentFromActive()
    {
        var selectedProviderId = StorageTargetKey.NormalizeProviderId(SelectedCloudProvider?.ProviderId);
        var activeProviderId = StorageTargetKey.NormalizeProviderId(ActiveCloudProviderId);
        if (!string.Equals(selectedProviderId, activeProviderId, StringComparison.OrdinalIgnoreCase))
            return true;

        var editedKey = ComputeEditedStorageTargetKey(selectedProviderId);
        if (!string.IsNullOrWhiteSpace(_activeStorageTargetKey) &&
            !string.IsNullOrWhiteSpace(editedKey) &&
            !string.Equals(editedKey, _activeStorageTargetKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private void NotifyStorageActionStateChanged()
    {
        OnPropertyChanged(nameof(ActiveCloudProviderDisplayName));
        OnPropertyChanged(nameof(ConnectionBadgeLabel));
        OnPropertyChanged(nameof(IsSwitchingStorageTarget));
        OnPropertyChanged(nameof(StorageActionHint));
    }

    partial void OnActiveCloudProviderIdChanged(string value) => NotifyStorageActionStateChanged();
    public bool IsHistoryEmpty => HistoryItems.Count == 0;
    public bool IsHistoryLoading => IsSearching || _initialConnectionLoading;
    public bool ShowHistoryEmpty => IsHistoryEmpty && !IsHistoryLoading;

    public event Action? MinimizeRequested;
    public event Action? MaximizeRestoreRequested;
    public event Action? CloseRequested;
    public event Func<bool>? RestartRequested;
    public event Action<string>? ThemeModeChanged;
    public event Action<string>? CopyTextRequested;
    public event Action<bool>? OpenPreferencesRequested;
    public event Action? HistoryScrollToTopRequested;
    public event Action? TrashScrollToTopRequested;
    public event Action? FavoritesScrollToTopRequested;

    public MainWindowViewModel(
        IWindowPlatform windowPlatform,
        ICloudProviderRegistry cloudProviders,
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
        IBackgroundCollectionService backgroundCollector,
        IFaviconService? faviconService = null,
        IAppUpdateService? updateService = null,
        IFavoriteRepository? favoriteRepository = null,
        IStartupService? startupService = null)
    {
        _windowPlatform = windowPlatform;
        _cloudProviders = cloudProviders;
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
        _faviconService = faviconService;
        _updateService = updateService;
        _favoriteRepository = favoriteRepository;
        _startupService = startupService;

        if (_updateService is not null)
        {
            _updateService.StateChanged += snap =>
                Dispatcher.UIThread.Post(() => ApplyUpdateState(snap));
            ApplyUpdateState(_updateService.CurrentState);
        }

        _backgroundCollector.StatusUpdated += msg =>
            Dispatcher.UIThread.Post(() => BackgroundStatus = msg);
        _backgroundCollector.VisitsUploaded += count =>
            Dispatcher.UIThread.Post(() => _ = LoadHistoryAsync(reset: true, CancellationToken.None));
        _backgroundCollector.DeviceHeartbeatUpdated += (deviceId, lastSeenUtcUs) =>
            Dispatcher.UIThread.Post(() =>
            {
                var dev = Devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
                dev?.UpdateLastSeen(lastSeenUtcUs);
            });
        _backgroundCollector.ProfilesDiscovered += profiles =>
            Dispatcher.UIThread.Post(() => UpdateInaccessibleProfileState(profiles));

        _selectedCloudProvider = _cloudProviders.GetProvider(null);
    }

    partial void OnSelectedCloudProviderChanged(ICloudStorageProvider? value)
    {
        OnPropertyChanged(nameof(IsMySqlProviderSelected));
        OnPropertyChanged(nameof(IsTursoProviderSelected));
        NotifyStorageActionStateChanged();
    }

    private bool _suppressAgentPauseSync;
    partial void OnIsBackgroundPausedChanged(bool value)
    {
        if (_suppressAgentPauseSync) return;
        OnPropertyChanged(nameof(BackgroundToggleLabel));
        OnPropertyChanged(nameof(IsBackgroundActive));
        _ = SetAgentPausedAsync(value);
    }

    partial void OnSelectedDateRangeChanged(string value)
    {
        OnPropertyChanged(nameof(IsDateAll));
        OnPropertyChanged(nameof(IsDateToday));
        OnPropertyChanged(nameof(IsDateYesterday));
        OnPropertyChanged(nameof(IsDateWeek));

        if (_suppressDateSync) return;

        _suppressDateSync = true;
        try
        {
            var today = DateTime.Now.Date;
            switch (value)
            {
                case "today":
                    FilterStartDate = today;
                    FilterStartHour = "00";
                    FilterStartMinute = "00";
                    FilterEndDate = today;
                    FilterEndHour = "23";
                    FilterEndMinute = "59";
                    break;
                case "yesterday":
                    FilterStartDate = today.AddDays(-1);
                    FilterStartHour = "00";
                    FilterStartMinute = "00";
                    FilterEndDate = today.AddDays(-1);
                    FilterEndHour = "23";
                    FilterEndMinute = "59";
                    break;
                case "week":
                    FilterStartDate = today.AddDays(-7);
                    FilterStartHour = "00";
                    FilterStartMinute = "00";
                    FilterEndDate = today;
                    FilterEndHour = "23";
                    FilterEndMinute = "59";
                    break;
                case "all":
                    FilterStartDate = null;
                    FilterStartHour = "00";
                    FilterStartMinute = "00";
                    FilterEndDate = null;
                    FilterEndHour = "23";
                    FilterEndMinute = "59";
                    break;
            }
        }
        finally
        {
            _suppressDateSync = false;
        }

        OnPropertyChanged(nameof(HasDateRangeFilter));
        TriggerImmediateHistorySearch();
    }

    partial void OnFilterStartDateChanged(DateTime? value)
    {
        if (!value.HasValue)
        {
            FilterStartHour = "00";
            FilterStartMinute = "00";
        }
        OnPropertyChanged(nameof(HasStartDate));
        OnPropertyChanged(nameof(HasDateRangeFilter));
        if (_suppressDateSync) return;
        SyncManualDateToSidebar();
    }

    partial void OnFilterEndDateChanged(DateTime? value)
    {
        if (!value.HasValue)
        {
            FilterEndHour = "23";
            FilterEndMinute = "59";
        }
        OnPropertyChanged(nameof(HasEndDate));
        OnPropertyChanged(nameof(HasDateRangeFilter));
        if (_suppressDateSync) return;
        SyncManualDateToSidebar();
    }

    private void SyncManualDateToSidebar()
    {
        _suppressDateSync = true;
        try
        {
            var today = DateTime.Now.Date;
            if (!FilterStartDate.HasValue && !FilterEndDate.HasValue)
                SelectedDateRange = "all";
            else if (FilterStartDate?.Date == today && FilterEndDate?.Date == today)
                SelectedDateRange = "today";
            else if (FilterStartDate?.Date == today.AddDays(-1) && FilterEndDate?.Date == today.AddDays(-1))
                SelectedDateRange = "yesterday";
            else if (FilterStartDate?.Date == today.AddDays(-7) && FilterEndDate?.Date == today)
                SelectedDateRange = "week";
            else
                SelectedDateRange = "custom";
        }
        finally
        {
            _suppressDateSync = false;
        }
    }

    [RelayCommand]
    private void ClearStartDate()
    {
        FilterStartDate = null;
        FilterStartHour = "00";
        FilterStartMinute = "00";
    }

    [RelayCommand]
    private void ClearEndDate()
    {
        FilterEndDate = null;
        FilterEndHour = "23";
        FilterEndMinute = "59";
    }

    [RelayCommand]
    private void ClearDateRange()
    {
        _suppressDateSync = true;
        try
        {
            FilterStartDate = null;
            FilterStartHour = "00";
            FilterStartMinute = "00";
            FilterEndDate = null;
            FilterEndHour = "23";
            FilterEndMinute = "59";
            SelectedDateRange = "all";
        }
        finally
        {
            _suppressDateSync = false;
        }

        OnPropertyChanged(nameof(HasStartDate));
        OnPropertyChanged(nameof(HasEndDate));
        OnPropertyChanged(nameof(HasDateRangeFilter));
        TriggerImmediateHistorySearch();
    }

    [RelayCommand]
    private void ExecuteSearch()
    {
        TriggerImmediateHistorySearch();
    }

    partial void OnSelectedDeviceFilterIdChanged(string value)
    {
        OnPropertyChanged(nameof(IsDeviceAll));
        UpdateDeviceFilterSelection();
        TriggerImmediateHistorySearch();
    }

    private void UpdateDeviceFilterSelection()
    {
        foreach (var d in Devices)
        {
            d.IsFilterSelected = string.Equals(d.Id, SelectedDeviceFilterId, StringComparison.OrdinalIgnoreCase);
        }
    }

    partial void OnSelectedVisitCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasSelectedVisits));
        OnPropertyChanged(nameof(SelectedVisitsLabel));
    }

    partial void OnIsBatchModeChanged(bool value)
    {
        OnPropertyChanged(nameof(BatchModeLabel));
        if (!value)
        {
            ClearVisitSelection();
        }
    }

    private bool _suppressFilterExpandPersist;

    partial void OnIsSearchPanelExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(SearchPanelToggleLabel));
        if (!_suppressFilterExpandPersist)
        {
            _ = PersistFilterPanelStatesAsync();
        }
    }

    internal void ApplySavedFilterPanelStates(bool historyExpanded, bool favoritesExpanded)
    {
        _suppressFilterExpandPersist = true;
        try
        {
            IsSearchPanelExpanded = historyExpanded;
            IsFavFilterPanelExpanded = favoritesExpanded;
        }
        finally
        {
            _suppressFilterExpandPersist = false;
        }
    }

    public async Task PersistFilterPanelStatesAsync(CancellationToken ct = default)
    {
        try
        {
            var current = await _settingsStore.LoadAsync(ct);
            if (current.HistoryFilterExpanded == IsSearchPanelExpanded &&
                current.FavoritesFilterExpanded == IsFavFilterPanelExpanded)
            {
                return;
            }

            await _settingsStore.SaveAsync(current with
            {
                HistoryFilterExpanded = IsSearchPanelExpanded,
                FavoritesFilterExpanded = IsFavFilterPanelExpanded
            }, ct);
        }
        catch
        {
            // Non-fatal local UI state persistence
        }
    }

    [RelayCommand]
    private void ToggleSearchPanel() => IsSearchPanelExpanded = !IsSearchPanelExpanded;

    [RelayCommand]
    private void ToggleBatchMode() => IsBatchMode = !IsBatchMode;

    [RelayCommand]
    private void SelectDateRange(string range)
    {
        SelectedNavIndex = 3;
        SelectedDateRange = range;
    }

    [RelayCommand]
    private void SelectDeviceFilter(string deviceId)
    {
        SelectedNavIndex = 3;
        SelectedDeviceFilterId = deviceId;
    }

    [RelayCommand]
    private void SelectBrowserChip(string browser)
    {
        SelectedBrowserFilter = browser;
    }

    [RelayCommand]
    private void ClearVisitSelection()
    {
        _selectedDayGroups.Clear();
        foreach (var group in HistoryDayGroups) group.SetDaySelectedSilent(false);
        _suppressItemSelectionCountUpdate = true;
        try
        {
            foreach (var item in HistoryItems) item.IsSelected = false;
        }
        finally
        {
            _suppressItemSelectionCountUpdate = false;
        }
        SelectedVisitCount = 0;
        OnPropertyChanged(nameof(IsStickyDaySelected));
    }

    private void OnDayGroupSelectionChanged(HistoryDayGroupViewModel group, bool isSelected)
    {
        if (isSelected)
            _selectedDayGroups.Add(group.LocalDate);
        else
            _selectedDayGroups.Remove(group.LocalDate);

        _suppressItemSelectionCountUpdate = true;
        try
        {
            foreach (var item in group.Items)
            {
                item.IsSelected = isSelected;
            }
        }
        finally
        {
            _suppressItemSelectionCountUpdate = false;
        }
        SelectedVisitCount = HistoryItems.Count(x => x.IsSelected);
        if (StickyDayGroup?.LocalDate == group.LocalDate)
        {
            OnPropertyChanged(nameof(IsStickyDaySelected));
        }
    }

    [RelayCommand]
    private void BatchDeleteSelected()
    {
        var selected = HistoryItems.Where(x => x.IsSelected).ToList();
        if (selected.Count == 0 || IsBusy) return;

        RequestConfirm(
            title: "批量删除历史记录",
            message: $"确定要将选中的 {selected.Count} 条记录移入回收站吗？",
            confirmLabel: "确认删除",
            onConfirm: async _ =>
            {
                if (IsBusy) return;
                IsBusy = true;
                try
                {
                    var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
                    await _historyRepository.SoftDeleteAsync(selected.Select(x => x.Id).ToList(), nowUs);
                    InvalidateHistoryState(_historyState);
                    InvalidateHistoryState(_trashState);
                    foreach (var item in selected)
                    {
                        _historyState.Items.Remove(item);
                        if (_historyState.DailyCounts.TryGetValue(item.LocalDate, out var dayCnt) && dayCnt > 0)
                            _historyState.DailyCounts[item.LocalDate] = dayCnt - 1;
                    }
                    _historyState.Total = Math.Max(_historyState.Items.Count, _historyState.Total - selected.Count);
                    if (ReferenceEquals(_historyState, _activeHistoryState)) { TotalHistoryCount = _historyState.Total; SelectedVisitCount = 0; }
                    RebuildHistoryGroups(_historyState);
                    StatusMessage = $"已批量软删除 {selected.Count} 条记录。";
                }
                catch (Exception ex)
                {
                    StatusMessage = $"批量删除失败：{ex.Message}";
                }
                finally
                {
                    IsBusy = false;
                }
            });
    }

    private void RebuildHistoryGroups(HistoryListState? listState = null)
    {
        var state = listState ?? _activeHistoryState;
        var previousStickyDate = StickyDayGroup?.LocalDate;
        state.Groups.Clear();
        HistoryRows.Clear();
        AppendHistoryGroups(state, state.Items);
        StickyDayGroup = state.Groups.FirstOrDefault(g => g.LocalDate == previousStickyDate);
        if (StickyDayGroup is null) IsStickyHeaderVisible = false;
    }

    private void AppendHistoryGroups(HistoryListState state, IReadOnlyList<VisitItemViewModel> added)
    {
        if (HistoryRows.LastOrDefault() is HistoryFooterRow) HistoryRows.RemoveAt(HistoryRows.Count - 1);
        var nextRowNumber = Math.Max(1, state.Items.Count - added.Count + 1);
        foreach (var day in added.GroupBy(x => x.LocalDate))
        {
            // Pages are ordered by descending visit time; only the last day can continue.
            var group = state.Groups.LastOrDefault();
            long? total = state.DailyCounts.TryGetValue(day.Key, out var count) ? count : null;
            var start = 0;
            if (group is not null && group.LocalDate == day.Key)
            {
                start = group.Items.Count;
                group.AppendItems(day, total);
                group.Items[start - 1].SetHistoryPosition(group, start - 1);
            }
            else
            {
                group = new HistoryDayGroupViewModel(day.Key, day.First().DateGroupKey, day, total,
                    state.SelectedDays.Contains(day.Key), OnDayGroupSelectionChanged);
                state.Groups.Add(group);
                HistoryRows.Add(group);
            }
            for (var i = start; i < group.Items.Count; i++)
            {
                var item = group.Items[i];
                item.RowNumber = nextRowNumber++;
                item.SetHistoryPosition(group, i);
                HistoryRows.Add(item);
                if (item.IsExpanded)
                {
                    HistoryRows.Add(new HistoryDetailRow(item));
                }
            }
        }
        if (state.Items.Count > 0) HistoryRows.Add(new HistoryFooterRow(state.HasMore));
        OnPropertyChanged(nameof(IsHistoryEmpty));
        OnPropertyChanged(nameof(ShowHistoryEmpty));
        OnPropertyChanged(nameof(VisibleHistoryCountLabel));
        OnPropertyChanged(nameof(ShowEndOfHistory));
    }

    public void ToggleHistoryVisitExpanded(VisitItemViewModel item)
    {
        item.IsExpanded = !item.IsExpanded;
    }

    private void SyncHistoryDetailRow(VisitItemViewModel item)
    {
        var index = HistoryRows.IndexOf(item);
        if (index < 0) return;

        var hasDetail = index + 1 < HistoryRows.Count &&
            HistoryRows[index + 1] is HistoryDetailRow detail &&
            ReferenceEquals(detail.Visit, item);

        if (item.IsExpanded && !hasDetail)
        {
            HistoryRows.Insert(index + 1, new HistoryDetailRow(item));
        }
        else if (!item.IsExpanded && hasDetail)
        {
            HistoryRows.RemoveAt(index + 1);
        }
    }

    private void InvalidateHistoryState(HistoryListState state)
    {
        state.Dirty = true;
        Interlocked.Increment(ref state.Generation);
        state.Searching = false;
        if (ReferenceEquals(state, _activeHistoryState))
        {
            IsSearching = false;
        }
        if (ReferenceEquals(state, _trashState)) { IsTrashLoading = false; IsTrashLoadingMore = false; }
    }

    partial void OnSelectedBrowserFilterChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        TriggerImmediateHistorySearch();
    }

    private void TriggerImmediateHistorySearch()
    {
        if (!IsConnected) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        IsSearching = true;
        _ = LoadHistoryAsync(reset: true, ct);
    }

    private void TriggerDebouncedHistorySearch()
    {
        var state = _activeHistoryState;
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, ct);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ReferenceEquals(state, _activeHistoryState)) return LoadHistoryAsync(reset: true, ct);
                    state.Dirty = true;
                    return Task.CompletedTask;
                });
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SelectHistoryTabAsync(CancellationToken ct)
    {
        SelectedNavIndex = 3;
        if ((!_historyState.Loaded || _historyState.Dirty) && !_historyState.Searching && HasActiveStorageConfiguration())
        {
            await LoadHistoryAsync(reset: true, ct);
        }
    }

    [RelayCommand]
    private Task RefreshHistoryAsync(CancellationToken ct) => LoadHistoryAsync(reset: true, ct);

    [RelayCommand]
    private Task LoadMoreHistoryAsync(CancellationToken ct) => TryLoadMoreHistoryAsync(ct);

    public async Task TryLoadMoreHistoryAsync(CancellationToken ct = default)
    {
        if (!IsConnected || !HasMoreHistory || IsSearching || IsLoadingMore || _nextHistoryCursor is null)
            return;

        var state = _activeHistoryState;
        if (Interlocked.CompareExchange(ref state.LoadMoreGate, 1, 0) != 0)
            return;

        IsLoadingMore = true;
        try
        {
            await LoadHistoryAsync(reset: false, ct);
        }
        finally
        {
            Interlocked.Exchange(ref state.LoadMoreGate, 0);
            if (ReferenceEquals(state, _activeHistoryState)) IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private void ToggleBackgroundCollection() => IsBackgroundPaused = !IsBackgroundPaused;

    [RelayCommand]
    private void CopyVisitTitle(VisitItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Title)) return;
        CopyTextRequested?.Invoke(item.Title);
        ShowToast("已复制页面标题。");
    }

    [RelayCommand]
    private void CopyVisitUrl(VisitItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Url)) return;
        CopyTextRequested?.Invoke(item.Url);
        ShowToast($"已复制链接：{item.Domain}");
    }

    [RelayCommand]
    private void CopyDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return;
        CopyTextRequested?.Invoke(domain);
        ShowToast($"已复制域名：{domain}");
    }

    public const string TursoConsoleUrl = "https://app.turso.tech/";

    [RelayCommand]
    private void CopyTursoToken()
    {
        if (string.IsNullOrWhiteSpace(TursoToken))
        {
            ShowToast("Auth Token 为空，无法复制。");
            return;
        }
        CopyTextRequested?.Invoke(TursoToken.Trim());
        ShowToast("已复制 Auth Token。");
    }

    [RelayCommand]
    private void CopyMysqlPassword()
    {
        if (string.IsNullOrWhiteSpace(MysqlPassword))
        {
            ShowToast("MySQL 密码为空，无法复制。");
            return;
        }
        CopyTextRequested?.Invoke(MysqlPassword);
        ShowToast("已复制 MySQL 密码。");
    }

    [RelayCommand]
    private async Task OpenTursoConsoleAsync(CancellationToken ct)
    {
        var ok = await _externalLauncher.OpenUrlAsync(TursoConsoleUrl, ct);
        if (!ok)
        {
            StatusMessage = $"无法打开 Turso 控制台，请手动访问 {TursoConsoleUrl}";
        }
    }

    private void ShowToast(string message) { }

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
    private void DeleteVisit(VisitItemViewModel? item)
    {
        if (item is null || IsBusy) return;

        RequestConfirm(
            title: "删除历史记录",
            message: $"确定要将「{item.Title}」移入回收站吗？",
            confirmLabel: "确认删除",
            onConfirm: async _ =>
            {
                if (IsBusy) return;
                IsBusy = true;
                try
                {
                    var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
                    await _historyRepository.SoftDeleteAsync([item.Id], nowUs);
                    InvalidateHistoryState(_historyState);
                    InvalidateHistoryState(_trashState);
                    _historyState.Items.Remove(item);
                    if (_historyState.DailyCounts.TryGetValue(item.LocalDate, out var dayCnt) && dayCnt > 0)
                        _historyState.DailyCounts[item.LocalDate] = dayCnt - 1;
                    _historyState.Total = Math.Max(_historyState.Items.Count, _historyState.Total - 1);
                    if (ReferenceEquals(_historyState, _activeHistoryState)) { TotalHistoryCount = _historyState.Total; SelectedVisitCount = _historyState.Items.Count(x => x.IsSelected); }
                    RebuildHistoryGroups(_historyState);
                    StatusMessage = "已移入回收站。";
                }
                catch (Exception ex)
                {
                    StatusMessage = $"删除失败：{ex.Message}";
                }
                finally
                {
                    IsBusy = false;
                }
            });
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

    private static TimeSpan TryParseHourMinute(string? text, TimeSpan fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var trimmed = text.Trim();
        if (TimeSpan.TryParseExact(trimmed, @"hh\:mm", null, out var ts) ||
            TimeSpan.TryParseExact(trimmed, @"h\:mm", null, out ts))
        {
            return ts;
        }
        return fallback;
    }

    private HistoryQuery BuildCurrentHistoryQuery(HistoryCursor? cursor)
    {
        long? fromUtcUs = null;
        long? toUtcUs = null;
        var offset = DateTimeOffset.Now.Offset;

        if (FilterStartDate.HasValue)
        {
            var sh = int.TryParse(FilterStartHour, out var h) ? h : 0;
            var sm = int.TryParse(FilterStartMinute, out var m) ? m : 0;
            var startLocal = new DateTimeOffset(FilterStartDate.Value.Date.AddHours(sh).AddMinutes(sm), offset);
            fromUtcUs = TimestampConverter.ToUnixUtcMicroseconds(startLocal);
        }

        if (FilterEndDate.HasValue)
        {
            var eh = int.TryParse(FilterEndHour, out var h) ? h : 23;
            var em = int.TryParse(FilterEndMinute, out var m) ? m : 59;
            var endExclusive = new DateTimeOffset(FilterEndDate.Value.Date.AddHours(eh).AddMinutes(em + 1), offset);
            toUtcUs = TimestampConverter.ToUnixUtcMicroseconds(endExclusive) - 1;
        }

        var searchField = SelectedSearchField switch
        {
            "标题" => SearchFieldKind.Title,
            "网址" => SearchFieldKind.Url,
            "域名" => SearchFieldKind.Domain,
            _ => SearchFieldKind.All
        };

        return new HistoryQuery(
            SearchText: string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim(),
            SearchField: searchField,
            DeviceId: ReferenceEquals(_activeHistoryState, _trashState) || SelectedDeviceFilterId == "all" ? null : SelectedDeviceFilterId,
            Browser: SelectedBrowserFilter == "全部" ? null : SelectedBrowserFilter,
            FromUtcUs: fromUtcUs,
            ToUtcUs: toUtcUs,
            Cursor: cursor,
            Limit: cursor is null ? 30 : 100,
            Trash: ReferenceEquals(_activeHistoryState, _trashState),
            DeletedFromUtcUs: ReferenceEquals(_activeHistoryState, _trashState) && DeletedStartDate.HasValue
                ? TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(DateTime.SpecifyKind(DeletedStartDate.Value.Date, DateTimeKind.Local))) : null,
            DeletedBeforeUtcUs: ReferenceEquals(_activeHistoryState, _trashState) && DeletedEndDate.HasValue
                ? TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(DateTime.SpecifyKind(DeletedEndDate.Value.Date.AddDays(1), DateTimeKind.Local))) : null);
    }

    private async Task LoadHistoryAsync(bool reset, CancellationToken ct, Task? devicesReady = null)
    {
        if (!HasActiveStorageConfiguration())
        {
            StatusMessage = "请先在「存储设置」中配置云端连接。";
            return;
        }

        var state = _activeHistoryState;
        var requestedTrash = ReferenceEquals(state, _trashState);
        long generation;
        if (reset)
        {
            generation = Interlocked.Increment(ref state.Generation);
            state.Dirty = true;
            state.Searching = true;
            if (ReferenceEquals(state, _activeHistoryState))
            {
                IsLoadingMore = false;
                IsStickyHeaderVisible = false;
                StickyDayGroup = null;
                HistoryScrollToTopRequested?.Invoke();
                IsSearching = true;
            }
        }
        else
        {
            generation = Interlocked.Read(ref state.Generation);
        }

        var cursor = reset ? null : state.Cursor;
        var query = BuildCurrentHistoryQuery(cursor) with { Trash = requestedTrash };

        try
        {
            if (generation != Interlocked.Read(ref state.Generation)) return;
            if (!reset && cursor is null)
            {
                return;
            }

            var page = await _historyRepository.QueryAsync(query, ct);
            ct.ThrowIfCancellationRequested();

            // Discard stale pagination result if a new search/reset started while in flight
            if (generation != Interlocked.Read(ref state.Generation))
            {
                return;
            }

            if (reset)
            {
                state.Items.Clear();
                state.SelectedDays.Clear();
                if (ReferenceEquals(state, _activeHistoryState)) SelectedVisitCount = 0;
            }

            var existingIds = reset
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(state.Items.Select(x => x.Id), StringComparer.Ordinal);

            var waitingForDevices = devicesReady is { IsCompleted: false };
            var deviceMap = waitingForDevices ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : Devices.ToDictionary(d => d.Id, d => d.Name, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(CurrentDeviceId) && !string.IsNullOrWhiteSpace(CurrentDeviceName))
                deviceMap.TryAdd(CurrentDeviceId, CurrentDeviceName);

            var addedItems = new List<VisitItemViewModel>(page.Items.Count);
            var anyAutoSelected = false;
            foreach (var v in page.Items)
            {
                if (!existingIds.Add(v.Id))
                    continue;

                var devName = deviceMap.TryGetValue(v.DeviceId, out var name) ? name : waitingForDevices ? "加载中…" : v.DeviceId;
                var vm = new VisitItemViewModel(v, devName);
                if (!reset && ReferenceEquals(state, _activeHistoryState) && IsBatchMode && state.SelectedDays.Contains(vm.LocalDate))
                {
                    vm.IsSelected = true;
                    anyAutoSelected = true;
                }
                vm.PropertyChanged += (_, args) =>
                {
                    if (ReferenceEquals(state, _activeHistoryState) && !_suppressItemSelectionCountUpdate && args.PropertyName == nameof(VisitItemViewModel.IsSelected))
                        SelectedVisitCount = state.Items.Count(x => x.IsSelected);
                    else if (ReferenceEquals(state, _activeHistoryState) && args.PropertyName == nameof(VisitItemViewModel.IsExpanded))
                        SyncHistoryDetailRow(vm);
                };
                state.Items.Add(vm);
                addedItems.Add(vm);
            }

            if (anyAutoSelected)
            {
                SelectedVisitCount = state.Items.Count(x => x.IsSelected);
            }

            if (page.DailyCounts is not null)
            {
                state.DailyCounts = new Dictionary<DateOnly, long>(page.DailyCounts);
            }
            else if (reset)
            {
                state.DailyCounts.Clear();
            }

            if (page.TotalCount.HasValue)
            {
                state.Total = page.TotalCount.Value;
            }
            else if (reset)
            {
                state.Total = state.Items.Count;
            }
            else if (state.Items.Count > state.Total)
            {
                state.Total = state.Items.Count;
            }

            state.Cursor = page.NextCursor;
            state.HasMore = page.HasMore;
            state.Loaded = true;
            state.Dirty = false;
            if (ReferenceEquals(state, _activeHistoryState)) { TotalHistoryCount = state.Total; HasMoreHistory = state.HasMore; }
            if (reset)
            {
                StickyDayGroup = null;
                IsStickyHeaderVisible = false;
                HistoryScrollToTopRequested?.Invoke();
                RebuildHistoryGroups(state);
            }
            else AppendHistoryGroups(state, addedItems);

            if (addedItems.Count > 0 && _faviconService is not null)
            {
                PopulateFaviconsAsync(addedItems);
            }

            if (addedItems.Count > 0 && _favoriteRepository is not null)
            {
                _ = PopulateFavoritedStatesAsync(addedItems);
            }
        }
        catch (OperationCanceledException)
        {
            // Stale search cancelled cleanly
        }
        catch (Exception ex)
        {
            if (generation == Interlocked.Read(ref state.Generation) && ReferenceEquals(state, _activeHistoryState))
            {
                StatusMessage = $"查询历史失败：{ex.Message}";
                if (IsTrashTabVisible) TrashError = $"加载回收站失败：{ex.Message}";
            }
        }
        finally
        {
            if (reset && generation == Interlocked.Read(ref state.Generation))
            {
                state.Searching = false;
                if (ReferenceEquals(state, _activeHistoryState)) IsSearching = false;
            }
        }
    }

    private void PopulateFaviconsAsync(IReadOnlyList<VisitItemViewModel> items)
    {
        if (_faviconService is null) return;

        foreach (var group in items.Where(x => !string.IsNullOrWhiteSpace(x.Domain))
                                   .GroupBy(x => x.Domain, StringComparer.OrdinalIgnoreCase))
        {
            var domain = group.Key;
            var targets = group.ToList();
            var sampleUrl = targets
                .Select(x => x.Url)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .OrderByDescending(u => Uri.TryCreate(u, UriKind.Absolute, out var parsed) && parsed.AbsolutePath.Length > 1)
                .FirstOrDefault();
            _ = Task.Run(async () =>
            {
                var bitmap = await _faviconService.GetFaviconAsync(domain, sampleUrl);
                if (bitmap is not null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        foreach (var item in targets)
                        {
                            item.Favicon = bitmap;
                        }
                    });
                }
            });
        }
    }

    private async Task PopulateFavoritedStatesAsync(IReadOnlyList<VisitItemViewModel> items)
    {
        if (_favoriteRepository is null) return;
        try
        {
            var map = await _favoriteRepository.GetByVisitIdsAsync(items.Select(x => x.Id).ToList());
            if (map.Count == 0) return;

            Dispatcher.UIThread.Post(() =>
            {
                foreach (var item in items)
                {
                    if (map.TryGetValue(item.Id, out var fav))
                    {
                        item.IsFavorited = true;
                        item.FavoriteId = fav.Id;
                    }
                }
            });
        }
        catch
        {
            // Non-fatal: favorite indicator is best-effort
        }
    }

    partial void OnHasMoreHistoryChanged(bool value)
        => OnPropertyChanged(nameof(ShowEndOfHistory));

    partial void OnIsLoadingMoreChanged(bool value)
        => OnPropertyChanged(nameof(ShowEndOfHistory));

    partial void OnTotalHistoryCountChanged(long value)
        => OnPropertyChanged(nameof(VisibleHistoryCountLabel));

    partial void OnIsMaximizedChanged(bool value) => OnPropertyChanged(nameof(MaximizeButtonLabel));

    partial void OnIsConnectedChanged(bool value)
    {
        NotifyStorageActionStateChanged();
        OnPropertyChanged(nameof(CanFilterHistory));
        OnPropertyChanged(nameof(CanExecuteHistorySearch));
    }

    partial void OnIsSearchingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanExecuteHistorySearch));
        OnPropertyChanged(nameof(IsHistoryLoading));
        OnPropertyChanged(nameof(ShowStickyHeader));
        OnPropertyChanged(nameof(ShowHistoryEmpty));
        OnPropertyChanged(nameof(ShowEndOfHistory));
    }

    partial void OnHasInaccessibleProfilesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPermissionBanner));
        OnPropertyChanged(nameof(ShowMacPermissionGuide));
    }

    private int _permissionScanInProgress;

    public async Task RefreshBrowserPermissionStateAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _permissionScanInProgress, 1) != 0) return;
        try
        {
            // Discovery can synchronously touch browser files; keep it off the UI thread.
            var profiles = await Task.Run(() => _browserDiscovery.DiscoverProfilesAsync(ct), ct);
            UpdateInaccessibleProfileState(profiles);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch
        {
            // Preserve the existing warning when a fresh scan cannot be completed.
        }
        finally { Volatile.Write(ref _permissionScanInProgress, 0); }
    }

    private void UpdateInaccessibleProfileState(IReadOnlyList<BrowserProfileInfo> profiles)
    {
        var inaccessible = profiles.Where(p => !p.IsAccessible).ToList();
        if (inaccessible.Count == 0)
        {
            HasInaccessibleProfiles = false;
            InaccessibleBrowsersSummary = string.Empty;
            return;
        }

        var browserNames = string.Join("、", inaccessible
            .Select(p => char.ToUpperInvariant(p.Browser[0]) + p.Browser[1..])
            .Distinct(StringComparer.OrdinalIgnoreCase));

        InaccessibleBrowsersSummary = _windowPlatform.SupportsFullDiskAccessGuide
            ? $"无法读取 {browserNames} 的历史记录。请打开「系统设置 → 隐私与安全性 → 完全磁盘访问权限」，找到 HistoryManager.app 开启开关（若未列出请点左下角「+」添加）。"
            : $"无法读取 {browserNames} 的历史记录，请检查浏览器数据目录的读取权限。";
        HasInaccessibleProfiles = true;
    }

    partial void OnSelectedNavIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsConnectionTabVisible));
        OnPropertyChanged(nameof(IsDevicesTabVisible));
        OnPropertyChanged(nameof(IsCollectionTabVisible));
        OnPropertyChanged(nameof(IsHistoryTabVisible));
        OnPropertyChanged(nameof(IsTrashTabVisible));
        OnPropertyChanged(nameof(IsHistoryListVisible));
        OnPropertyChanged(nameof(HistoryListTitle));
        OnPropertyChanged(nameof(EmptyHistoryMessage));
        OnPropertyChanged(nameof(HasTrashError));
        OnPropertyChanged(nameof(IsFavoritesTabVisible));
        OnPropertyChanged(nameof(IsManagementTabVisible));
    }

    [RelayCommand]
    private void SelectConnectionTab() => SelectedNavIndex = 0;

    [RelayCommand]
    private async Task SelectDevicesTabAsync(CancellationToken ct)
    {
        SelectedNavIndex = 1;
        if (IsConnected && HasActiveStorageConfiguration())
        {
            await RefreshDevicesCoreAsync(silent: true, ct);
        }
    }

    [RelayCommand]
    private async Task SelectCollectionTabAsync(CancellationToken ct)
    {
        SelectedNavIndex = 2;
        if (!await RefreshAgentProfilesAsync(ct) && DiscoveredProfiles.Count == 0)
            await DiscoverBrowsersAsync(ct);
    }

    private bool _readingProfiles;
    private async Task<bool> RefreshAgentProfilesAsync(CancellationToken ct = default)
    {
        if (!IsCollectionTabVisible || _readingProfiles) return false;
        _readingProfiles = true;
        try
        {
            var snapshot = await HeadlessSyncAgentHost.ReadProfilesAsync(ct);
            if (snapshot is null || !IsCollectionTabVisible) return false;
            var profiles = snapshot.Select(x => x.Profile).ToArray();
            if (!DiscoveredProfiles.Select(x => x.Profile).SequenceEqual(profiles))
            {
                DiscoveredProfiles.Clear();
                foreach (var profile in profiles) DiscoveredProfiles.Add(new BrowserProfileItemViewModel(profile));
                UpdateInaccessibleProfileState(profiles);
                RefreshCollectionProgress();
            }
            for (var i = 0; i < snapshot.Length; i++)
            {
                DiscoveredProfiles[i].LastCollectionText = snapshot[i].LastSuccess is { } time
                    ? $"最近成功采集：{time.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                    : "最近成功采集：暂无记录";
            }
            try { QueueSizeDisplay = $"{await _pendingQueue.GetCurrentSizeBytesAsync(ct):N0} B"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { QueueSizeDisplay = "—"; }
            return true;
        }
        finally { _readingProfiles = false; }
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
                DiscoveredProfiles.Add(new BrowserProfileItemViewModel(p));
            }

            RefreshCollectionProgress();

            UpdateInaccessibleProfileState(profiles);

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
            var accepted = await HeadlessSyncAgentHost.SendControlAsync(
                new("scan", profile.Browser, profile.ProfileId, resetCheckpoint), ct);
            CollectionLog = accepted
                ? "采集请求已交给后台服务，失败时会继续重试。"
                : "后台服务不可用或版本过旧，请启动后台服务后重试。";
            StatusMessage = CollectionLog;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Minimize() => MinimizeRequested?.Invoke();

    [RelayCommand]
    private void ToggleMaximize() => MaximizeRestoreRequested?.Invoke();

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    partial void OnThemeModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
        ThemeModeChanged?.Invoke(value);
    }

    [RelayCommand]
    private async Task SetThemeModeAsync(string mode, CancellationToken ct)
    {
        var normalized = mode is "light" or "dark" ? mode : "system";
        ThemeMode = normalized;
        try
        {
            var existing = await _settingsStore.LoadAsync(ct);
            await _settingsStore.SaveAsync(existing with { ThemeMode = normalized }, ct);
        }
        catch
        {
            // Keep in-memory theme even if settings write fails
        }
    }

    [RelayCommand]
    private void OpenPreferences()
    {
        RefreshFaviconCacheInfo();
        OpenPreferencesRequested?.Invoke(false);
    }

    [RelayCommand]
    private void OpenPreferencesUpdates()
    {
        RefreshFaviconCacheInfo();
        OpenPreferencesRequested?.Invoke(true);
    }

    public void RefreshFaviconCacheInfo()
    {
        if (_faviconService is null)
        {
            FaviconCacheInfo = "暂无缓存";
            return;
        }

        var (count, bytes) = _faviconService.GetCacheStats();
        FaviconCacheInfo = count == 0
            ? "当前无本地图标缓存"
            : $"已缓存 {count} 个网站图标 · 占用 {FormatByteSize(bytes)}";
    }

    [RelayCommand]
    private async Task ClearFaviconCacheAsync(CancellationToken ct)
    {
        if (_faviconService is null) return;
        try
        {
            var removed = await _faviconService.ClearCacheAsync(ct);
            RefreshFaviconCacheInfo();
            ShowToast(removed > 0
                ? $"已清除 {removed} 个本地图标缓存文件。"
                : "本地图标缓存已是空的。");
        }
        catch (Exception ex)
        {
            ShowToast($"清除缓存失败：{ex.Message}");
        }
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    partial void OnIsUpdateCheckingChanged(bool value) => OnPropertyChanged(nameof(CheckUpdateButtonLabel));
    partial void OnIsUpdateAvailableChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCheckUpdateButton));
        OnPropertyChanged(nameof(ShowSecondaryCheckUpdateButton));
        OnPropertyChanged(nameof(HasNewVersionBadge));
    }
    partial void OnIsUpdateDownloadedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCheckUpdateButton));
        OnPropertyChanged(nameof(ShowSecondaryCheckUpdateButton));
        OnPropertyChanged(nameof(ShowInstallUpdateButton));
        OnPropertyChanged(nameof(HasNewVersionBadge));
    }
    partial void OnIsUpdateInstallingChanged(bool value)
    {
        OnPropertyChanged(nameof(InstallUpdateButtonLabel));
        OnPropertyChanged(nameof(ShowCheckUpdateButton));
        OnPropertyChanged(nameof(ShowSecondaryCheckUpdateButton));
        OnPropertyChanged(nameof(ShowInstallUpdateButton));
    }
    partial void OnIsUpdateDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCheckUpdateButton));
        OnPropertyChanged(nameof(ShowSecondaryCheckUpdateButton));
        OnPropertyChanged(nameof(ShowUpdateStatusRow));
    }

    private void ApplyUpdateState(UpdateStateSnapshot snap)
    {
        IsUpdateChecking = snap.Status == AppUpdateStatus.Checking;
        IsUpdateAvailable = snap.Status == AppUpdateStatus.Available;
        IsUpdateDownloading = snap.Status == AppUpdateStatus.Downloading;
        IsUpdateDownloaded = snap.Status == AppUpdateStatus.Downloaded;
        IsUpdateInstalling = snap.Status == AppUpdateStatus.Installing;
        IsUpdateFailed = snap.Status == AppUpdateStatus.Failed;
        IsUpdateUpToDate = snap.Status == AppUpdateStatus.UpToDate;

        UpdateDownloadedPath = snap.DownloadedFilePath ?? string.Empty;
        LatestAvailableVersionLabel = string.IsNullOrWhiteSpace(snap.LatestVersion)
            ? "发现新版本"
            : $"发现新版本 v{snap.LatestVersion}";

        switch (snap.Status)
        {
            case AppUpdateStatus.Idle:
                UpdateStatusText = "点击「检查更新」获取最新版本";
                break;
            case AppUpdateStatus.Checking:
                UpdateStatusText = "正在连接 GitHub Releases 检查更新…";
                break;
            case AppUpdateStatus.UpToDate:
                UpdateStatusText = $"当前已是最新版本（v{snap.CurrentVersion}）";
                break;
            case AppUpdateStatus.NoRelease:
                UpdateStatusText = "仓库尚未发布正式版本。";
                break;
            case AppUpdateStatus.Available:
                var fileHint = string.IsNullOrWhiteSpace(snap.AssetFileName) ? "前往 Release 页面" : snap.AssetFileName;
                UpdateStatusText = $"发现新版本 v{snap.LatestVersion}（{fileHint}）";
                break;
            case AppUpdateStatus.Downloading:
                var p = snap.Progress;
                if (p is not null)
                {
                    if (p.Fraction.HasValue)
                    {
                        IsUpdateProgressIndeterminate = false;
                        UpdateProgressPercent = p.Fraction.Value * 100.0;
                        UpdateProgressDetail = $"正在下载 v{snap.LatestVersion} · {AppUpdateService.FormatBytes(p.BytesReceived)} / {AppUpdateService.FormatBytes(p.TotalBytes)}";
                    }
                    else
                    {
                        IsUpdateProgressIndeterminate = true;
                        UpdateProgressPercent = 0;
                        UpdateProgressDetail = $"正在下载 v{snap.LatestVersion} · 已接收 {AppUpdateService.FormatBytes(p.BytesReceived)}";
                    }
                    UpdateSpeedText = AppUpdateService.FormatSpeed(p.BytesPerSecond);
                }
                break;
            case AppUpdateStatus.Downloaded:
                UpdateStatusText = !string.IsNullOrWhiteSpace(snap.ErrorMessage)
                    ? snap.ErrorMessage
                    : OperatingSystem.IsMacOS()
                        ? $"v{snap.LatestVersion} 已下载。点击「重启安装」后应用将退出，请按系统安装向导完成更新。"
                        : $"v{snap.LatestVersion} 已下载完成，点击「重启安装」完成更新。";
                break;
            case AppUpdateStatus.Installing:
                UpdateStatusText = OperatingSystem.IsMacOS() ? "正在校验并打开系统安装程序…" : $"正在解压并准备重启安装 v{snap.LatestVersion}…";
                break;
            case AppUpdateStatus.Failed:
                UpdateStatusText = snap.ErrorMessage ?? "检查更新失败，请稍后重试。";
                break;
        }
    }

    [RelayCommand]
    private Task CheckForUpdatesAsync(CancellationToken ct)
        => _updateService?.CheckForUpdatesAsync(ct) ?? Task.CompletedTask;

    [RelayCommand]
    private Task StartUpdateDownloadAsync(CancellationToken ct)
        => _updateService?.StartDownloadAsync(ct) ?? Task.CompletedTask;

    [RelayCommand]
    private void CancelUpdateDownload() => _updateService?.CancelDownload();

    [RelayCommand]
    private void RevealDownloadedUpdate() => _updateService?.RevealDownloadedFile();

    [RelayCommand]
    private Task InstallAndRestartUpdateAsync(CancellationToken ct)
        => _updateService?.InstallAndRestartAsync(() => Dispatcher.UIThread.Post(() => CloseRequested?.Invoke()), ct)
           ?? Task.CompletedTask;

    public async Task<(double? Width, double? Height, bool IsMaximized)> LoadWindowBoundsAsync(CancellationToken ct = default)
    {
        try
        {
            var saved = await _settingsStore.LoadAsync(ct);
            return (saved.WindowWidth, saved.WindowHeight, saved.IsWindowMaximized);
        }
        catch
        {
            return (null, null, false);
        }
    }

    public async Task SaveWindowBoundsAsync(double width, double height, bool isMaximized, CancellationToken ct = default)
    {
        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0)
            return;

        try
        {
            var current = await _settingsStore.LoadAsync(ct);
            var roundedWidth = Math.Round(width);
            var roundedHeight = Math.Round(height);
            if (current.WindowWidth == roundedWidth &&
                current.WindowHeight == roundedHeight &&
                current.IsWindowMaximized == isMaximized)
            {
                return;
            }

            await _settingsStore.SaveAsync(current with
            {
                WindowWidth = roundedWidth,
                WindowHeight = roundedHeight,
                IsWindowMaximized = isMaximized
            }, ct);
        }
        catch
        {
            // Non-fatal local UI state persistence
        }
    }

    public async Task LoadSavedConnectionAsync(CancellationToken ct = default)
    {
        if (_hasLoadedInitialConnection)
            return;
        _hasLoadedInitialConnection = true;
        _ = RefreshBrowserPermissionStateAsync(ct);
        await EnsureBackgroundAgentAsync(ct);
        await RefreshCollectionFailureAsync();
        _failureRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _failureRefreshTimer.Tick += async (_, _) =>
        {
            await RefreshCollectionFailureAsync();
            RefreshCollectionProgress();
            if (IsCollectionTabVisible && !IsBusy) await RefreshAgentProfilesAsync();
        };
        _failureRefreshTimer.Start();

        // Start automatic update checks: once on startup + every 30 minutes
        _updateService?.StartPeriodicChecks(TimeSpan.FromMinutes(30));

        try
        {
            var settings = await _settingsStore.LoadAsync(ct);
            var collectionEnabled = await _collectionPreferences.ReadEnabledAsync(ct);
            _suppressAgentPauseSync = true;
            IsBackgroundPaused = !collectionEnabled;
            _suppressAgentPauseSync = false;
            OnPropertyChanged(nameof(BackgroundToggleLabel));
            OnPropertyChanged(nameof(IsBackgroundActive));
            ThemeMode = settings.ThemeMode is "light" or "dark" ? settings.ThemeMode : "system";
            ApplySavedFilterPanelStates(settings.HistoryFilterExpanded, settings.FavoritesFilterExpanded);
            SelectedCloudProvider = _cloudProviders.GetProvider(settings.CloudProviderId);

            // 默认开启开机启动；生产版本启动时检测系统登录项状态并按需自动同步，开发版本不检测。
            var desiredLaunchAtLogin = settings.LaunchAtLogin ?? true;
            _suppressLaunchAtLoginSync = true;
            IsLaunchAtLoginEnabled = desiredLaunchAtLogin;
            _suppressLaunchAtLoginSync = false;
            if (IsProductionBuild && _startupService is not null)
            {
                await SyncLaunchAtLoginOnStartupAsync(desiredLaunchAtLogin, ct);
            }
            if (!string.IsNullOrWhiteSpace(settings.TursoUrl))
            {
                TursoUrl = settings.TursoUrl;
            }
            if (!string.IsNullOrWhiteSpace(settings.MysqlHost))
            {
                MysqlHost = settings.MysqlHost;
            }
            MysqlPortText = (settings.MysqlPort is > 0 and <= 65535 ? settings.MysqlPort : 3306).ToString();
            if (!string.IsNullOrWhiteSpace(settings.MysqlDatabase))
            {
                MysqlDatabase = settings.MysqlDatabase;
            }
            if (!string.IsNullOrWhiteSpace(settings.MysqlUsername))
            {
                MysqlUsername = settings.MysqlUsername;
            }
            MysqlSslMode = string.IsNullOrWhiteSpace(settings.MysqlSslMode) ? "Preferred" : settings.MysqlSslMode;

            var savedToken = await _credentialStore.GetSecretAsync(SavedTursoConnectionProvider.TursoTokenSecretKey, ct);
            if (!string.IsNullOrWhiteSpace(savedToken))
            {
                TursoToken = savedToken;
            }
            var savedMysqlPwd = await _credentialStore.GetSecretAsync(MySqlConnectionStringHelper.MysqlPasswordSecretKey, ct);
            if (!string.IsNullOrEmpty(savedMysqlPwd))
            {
                MysqlPassword = savedMysqlPwd;
            }

            var (deviceId, deviceName) = await _identityService.GetOrCreateLocalIdentityAsync(ct: ct);
            CurrentDeviceId = deviceId;
            CurrentDeviceName = deviceName;

            var activeProvider = _cloudProviders.GetProvider(settings.CloudProviderId);
            ActiveCloudProviderId = StorageTargetKey.NormalizeProviderId(activeProvider.ProviderId);
            _activeStorageTargetKey = StorageTargetKey.Compute(settings);
            NotifyStorageActionStateChanged();

            var canAutoConnect = StorageTargetKey.NormalizeProviderId(activeProvider.ProviderId) == StorageTargetKey.MySqlProviderId
                ? HasActiveStorageConfiguration()
                : !string.IsNullOrWhiteSpace(TursoUrl) && !string.IsNullOrWhiteSpace(TursoToken);

            if (canAutoConnect)
            {
                StatusMessage = $"正在自动连接 {activeProvider.DisplayName} 并初始化...";
                try
                {
                    await InitializeHistoryWithProgressAsync(ct);
                    await RefreshConnectedDataAsync(ct, autoConnect: true);
                }
                catch (Exception connEx)
                {
                    IsConnected = false;
                    IsStorageSetupError = true;
                    StorageSetupModalError = $"无法连接到 {activeProvider.DisplayName}：{connEx.Message}";
                    IsStorageSetupModalVisible = true;
                    StatusMessage = $"自动连接失败，请检查配置：{connEx.Message}";
                }
            }
            else
            {
                IsConnected = false;
                IsStorageSetupError = false;
                StorageSetupModalError = StorageTargetKey.NormalizeProviderId(activeProvider.ProviderId) == StorageTargetKey.MySqlProviderId
                    ? "尚未配置 MySQL 存储，请填写主机、端口、数据库与用户名后连接。"
                    : "尚未配置云端存储，请填写 Turso URL 与 Auth Token 后连接。";
                IsStorageSetupModalVisible = true;
                StatusMessage = "请先完成存储配置并连接。";
            }
        }
        catch (Exception ex)
        {
            IsConnected = false;
            IsStorageSetupError = true;
            StorageSetupModalError = $"读取本地存储配置失败：{ex.Message}";
            IsStorageSetupModalVisible = true;
            StatusMessage = $"加载本地配置失败：{ex.Message}";
        }
        finally
        {
            FinishInitialHistoryLoading();
        }
    }

    private bool HasActiveStorageConfiguration()
    {
        if (StorageTargetKey.NormalizeProviderId(ActiveCloudProviderId) == StorageTargetKey.MySqlProviderId)
        {
            return !string.IsNullOrWhiteSpace(MysqlHost)
                && !string.IsNullOrWhiteSpace(MysqlDatabase)
                && !string.IsNullOrWhiteSpace(MysqlUsername);
        }

        return !string.IsNullOrWhiteSpace(TursoUrl);
    }

    private int ParseMysqlPort()
    {
        if (!int.TryParse(MysqlPortText?.Trim(), out var port) || port is <= 0 or > 65535)
            throw new ArgumentException("MySQL 端口必须是 1 到 65535 之间的整数。");
        return port;
    }

    private (CloudConnectionProfile Profile, string NormalizedDisplay) BuildConnectionProfile(ICloudStorageProvider provider)
    {
        if (StorageTargetKey.NormalizeProviderId(provider.ProviderId) == StorageTargetKey.MySqlProviderId)
        {
            var port = ParseMysqlPort();
            var cfg = MySqlConnectionStringHelper.ValidateAndNormalize(new MySqlConnectionConfig(
                MysqlHost,
                port,
                MysqlDatabase,
                MysqlUsername,
                MysqlSslMode));
            var endpointJson = MySqlConnectionStringHelper.SerializeEndpoint(cfg);
            var display = provider.NormalizeEndpoint(endpointJson);
            return (new CloudConnectionProfile(provider.ProviderId, endpointJson, MysqlPassword), display);
        }

        var normalizedEndpoint = provider.NormalizeEndpoint(TursoUrl);
        if (string.IsNullOrWhiteSpace(TursoToken))
            throw new ArgumentException("Auth Token 不能为空。");
        return (new CloudConnectionProfile(provider.ProviderId, TursoUrl.Trim(), TursoToken.Trim()), normalizedEndpoint);
    }

    private async Task<ConnectionSettings> SaveStorageSettingsAsync(
        ICloudStorageProvider provider,
        bool activateProvider,
        CancellationToken ct,
        bool notifyAgent = true)
    {
        var existing = await _settingsStore.LoadAsync(ct);
        var normalizedProviderId = StorageTargetKey.NormalizeProviderId(provider.ProviderId);
        var targetProviderId = activateProvider
            ? normalizedProviderId
            : StorageTargetKey.NormalizeProviderId(existing.CloudProviderId);

        ConnectionSettings updated;
        if (normalizedProviderId == StorageTargetKey.MySqlProviderId)
        {
            var port = ParseMysqlPort();
            var cfg = MySqlConnectionStringHelper.ValidateAndNormalize(new MySqlConnectionConfig(
                MysqlHost,
                port,
                MysqlDatabase,
                MysqlUsername,
                MysqlSslMode));
            updated = existing with
            {
                CloudProviderId = targetProviderId,
                MysqlHost = cfg.Host,
                MysqlPort = cfg.Port,
                MysqlDatabase = cfg.Database,
                MysqlUsername = cfg.Username,
                MysqlSslMode = cfg.SslMode
            };
            await _settingsStore.SaveAsync(updated, ct);
            if (string.IsNullOrEmpty(MysqlPassword))
                await _credentialStore.DeleteSecretAsync(MySqlConnectionStringHelper.MysqlPasswordSecretKey, ct);
            else
                await _credentialStore.SaveSecretAsync(MySqlConnectionStringHelper.MysqlPasswordSecretKey, MysqlPassword, ct);
        }
        else
        {
            updated = existing with
            {
                TursoUrl = TursoUrl.Trim(),
                CloudProviderId = targetProviderId
            };
            await _settingsStore.SaveAsync(updated, ct);
            await _credentialStore.SaveSecretAsync(SavedTursoConnectionProvider.TursoTokenSecretKey, TursoToken.Trim(), ct);
        }

        if (activateProvider)
        {
            ActiveCloudProviderId = normalizedProviderId;
            _activeStorageTargetKey = StorageTargetKey.Compute(updated);
            NotifyStorageActionStateChanged();
            if (notifyAgent)
            {
                // 通知后台同步进程立刻感知数据源切换并按新数据源水位重新开始采集
                _ = HeadlessSyncAgentHost.SendControlAsync(new("reload-storage"), CancellationToken.None);
            }
        }
        else if (string.Equals(normalizedProviderId, targetProviderId, StringComparison.OrdinalIgnoreCase))
        {
            // 修改的是当前已生效数据源的凭据/连接参数，刷新目标键并通知后台重载
            _activeStorageTargetKey = StorageTargetKey.Compute(updated);
            NotifyStorageActionStateChanged();
            if (notifyAgent)
            {
                _ = HeadlessSyncAgentHost.SendControlAsync(new("reload-storage"), CancellationToken.None);
            }
        }

        return updated;
    }

    [RelayCommand]
    private async Task TestConnectionOnlyAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        var logs = new List<string>();
        try
        {
            var provider = SelectedCloudProvider ?? _cloudProviders.GetProvider(null);
            logs.Add($"[测试连接] 正在校验并测试 {provider.DisplayName} 连接...");
            VerificationLog = string.Join(Environment.NewLine, logs);

            var (profile, normalizedDisplay) = BuildConnectionProfile(provider);
            logs.Add($"           Endpoint: {normalizedDisplay}");
            VerificationLog = string.Join(Environment.NewLine, logs);

            await provider.TestConnectionAsync(profile, ct);
            logs.Add($"[成功] {provider.DisplayName} 连接正常（未保存配置、未切换数据源）。");
            VerificationLog = string.Join(Environment.NewLine, logs);
            StatusMessage = $"{provider.DisplayName} 连接测试成功！";
        }
        catch (Exception ex)
        {
            logs.Add($"[失败] {ex.Message}");
            VerificationLog = string.Join(Environment.NewLine, logs);
            StatusMessage = $"连接测试失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveConnectionAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var provider = SelectedCloudProvider ?? _cloudProviders.GetProvider(null);
            var (_, normalizedDisplay) = BuildConnectionProfile(provider);
            var saved = await SaveStorageSettingsAsync(provider, activateProvider: false, ct);
            var activeDisplay = _cloudProviders.GetProvider(saved.CloudProviderId).DisplayName;
            var editingDifferent = !string.Equals(
                StorageTargetKey.NormalizeProviderId(provider.ProviderId),
                StorageTargetKey.NormalizeProviderId(saved.CloudProviderId),
                StringComparison.OrdinalIgnoreCase);

            VerificationLog = editingDifferent
                ? $"[保存连接] 已保存 {provider.DisplayName} 连接配置。\n           Endpoint: {normalizedDisplay}\n           当前生效数据源仍为 {activeDisplay}，如需切换请点击「切换」。"
                : $"[保存连接] 已保存 {provider.DisplayName} 连接配置，凭据已存入系统钥匙串。\n           Endpoint: {normalizedDisplay}";
            StatusMessage = editingDifferent
                ? $"已保存 {provider.DisplayName} 配置（未切换，当前仍使用 {activeDisplay}）。"
                : $"已保存 {provider.DisplayName} 连接配置，凭据已存入系统安全存储。";
        }
        catch (Exception ex)
        {
            VerificationLog = $"[保存失败] {ex.Message}";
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
        var provider = SelectedCloudProvider ?? _cloudProviders.GetProvider(null);

        string normalizedDisplay;
        try
        {
            (_, normalizedDisplay) = BuildConnectionProfile(provider);
        }
        catch (Exception ex)
        {
            VerificationLog = $"[错误] {ex.Message}";
            StatusMessage = $"配置校验失败：{ex.Message}";
            if (IsStorageSetupModalVisible || !IsConnected)
            {
                IsStorageSetupError = true;
                StorageSetupModalError = $"配置校验失败：{ex.Message}";
            }
            return;
        }

        var isSwitching = !IsStorageSetupModalVisible && IsConnected && IsSelectedStorageDifferentFromActive();
        if (isSwitching)
        {
            RequestConfirm(
                title: "切换数据源并重启软件",
                message: $"当前正在使用「{ActiveCloudProviderDisplayName}」，即将切换为「{provider.DisplayName}」（{normalizedDisplay}）。\n\n切换成功后，软件将自动关闭并重新打开。请先保存未完成的操作。重启后将使用新数据源独立同步。",
                confirmLabel: "切换并重启",
                expectedInput: "1",
                inputPrompt: "请输入 1 以确认切换数据源：",
                inputWatermark: "输入 1 确认",
                onConfirm: _ => ExecuteTestAndActivateAsync(provider, isSwitching: true, CancellationToken.None));
            return;
        }

        await ExecuteTestAndActivateAsync(provider, isSwitching: false, ct);
    }

    private async Task ExecuteTestAndActivateAsync(ICloudStorageProvider provider, bool isSwitching, CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        var logs = new List<string>();
        try
        {
            var (profile, normalizedDisplay) = BuildConnectionProfile(provider);

            logs.Add($"[1/4] 自动保存 {provider.DisplayName} 连接信息...");
            logs.Add($"      Endpoint: {normalizedDisplay}");
            VerificationLog = string.Join(Environment.NewLine, logs);
            // 先保存目标平台连接参数（暂不修改生效数据源），避免连接验证失败导致旧数据源受损
            await SaveStorageSettingsAsync(provider, activateProvider: false, ct);

            logs.Add($"[2/4] 验证 {provider.DisplayName} 连接...");
            VerificationLog = string.Join(Environment.NewLine, logs);
            await provider.TestConnectionAsync(profile, ct);
            logs.Add("      连接验证通过。");
            VerificationLog = string.Join(Environment.NewLine, logs);

            logs.Add("[3/4] 幂等初始化核心表 (devices / visits / favorites)...");
            VerificationLog = string.Join(Environment.NewLine, logs);
            await provider.InitializeSchemaAsync(profile, ct);
            logs.Add("      核心表与索引已就绪。");
            VerificationLog = string.Join(Environment.NewLine, logs);

            logs.Add($"[4/4] 停止旧数据源采集、切换为 {provider.DisplayName} 并注册本机设备...");
            VerificationLog = string.Join(Environment.NewLine, logs);
            // 先让后台进程同步停稳旧数据源采集并清理旧进度，再切换生效数据源，杜绝旧水位串写入新库
            await HeadlessSyncAgentHost.SendControlAsync(new("prepare-switch"), ct);
            var switchHeld = true;
            try
            {
                await SaveStorageSettingsAsync(provider, activateProvider: true, ct, notifyAgent: false);
                var registered = await _identityService.RegisterCurrentDeviceAsync(CurrentDeviceName, ct);
                CurrentDeviceId = registered.Id;
                CurrentDeviceName = registered.Name;
                logs.Add($"      本机已注册：{registered.Name} ({registered.Id})");
                logs.Add($"      已切换至 {provider.DisplayName}，后台同步服务已按新水位重新启动。");
                VerificationLog = string.Join(Environment.NewLine, logs);
            }
            finally
            {
                if (switchHeld)
                {
                    // 无论成功还是失败，都解除后台暂停锁并通知按当前生效配置重新加载
                    _ = HeadlessSyncAgentHost.SendControlAsync(new("reload-storage"), CancellationToken.None);
                }
            }

            if (isSwitching)
            {
                InvalidateHistoryState(_historyState);
                InvalidateHistoryState(_trashState);
                _favoritesDirty = true;
                _favoritesLoaded = false;
                HistorySyncProgress = string.Empty;
                if (RestartRequested?.Invoke() == true) return;
                logs.Add("数据源已切换，自动重启失败，请手动重启软件。");
                VerificationLog = string.Join(Environment.NewLine, logs);
                ShowToast("数据源已切换，自动重启失败，请手动重启软件。");
            }

            IsConnected = true;
            var wasSetupModalOpen = IsStorageSetupModalVisible;
            IsStorageSetupModalVisible = false;
            StorageSetupModalError = string.Empty;
            IsStorageSetupError = false;
            BackgroundStatus = HeadlessSyncAgentHost.IsAgentRunning() ? "后台服务已启动" : "后台服务未运行";
#if DEBUG
            if (Program.DebugAgentError is not null) BackgroundStatus = Program.DebugAgentError;
#endif
            StatusMessage = isSwitching
                ? $"已切换至 {provider.DisplayName}，后台服务已按新数据源独立水位重新开始采集！"
                : $"连接验证、建表与本机设备注册均已成功（{provider.DisplayName}）！";

            if (wasSetupModalOpen)
            {
                SelectedNavIndex = 3;
            }
            await RefreshConnectedDataAsync(ct);
            if (wasSetupModalOpen) ShowToast("存储连接成功！");
        }
        catch (Exception ex)
        {
            logs.Add($"[错误] {ex.Message}");
            VerificationLog = string.Join(Environment.NewLine, logs);
            StatusMessage = $"操作失败：{ex.Message}";
            if (IsStorageSetupModalVisible || !IsConnected)
            {
                IsStorageSetupError = true;
                StorageSetupModalError = $"连接失败：{ex.Message}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task RefreshDevicesAsync(CancellationToken ct) => RefreshDevicesCoreAsync(silent: false, ct);

    private async Task RefreshDevicesCoreAsync(bool silent, CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await LoadDevicesAsync(silent, ct); }
        finally { IsBusy = false; }
    }

    private void FinishInitialHistoryLoading()
    {
        if (!_initialConnectionLoading) return;
        _initialConnectionLoading = false;
        OnPropertyChanged(nameof(IsHistoryLoading));
        OnPropertyChanged(nameof(ShowStickyHeader));
        OnPropertyChanged(nameof(ShowHistoryEmpty));
        OnPropertyChanged(nameof(ShowEndOfHistory));
    }

    private async Task RegisterAndLoadDevicesAsync(CancellationToken ct)
    {
        var registered = await _identityService.RegisterCurrentDeviceAsync(CurrentDeviceName, ct);
        CurrentDeviceId = registered.Id;
        CurrentDeviceName = registered.Name;

        IsConnected = true;
        IsStorageSetupModalVisible = false;
        StorageSetupModalError = string.Empty;
        IsStorageSetupError = false;
        SelectedNavIndex = 3; // 全部历史
        StatusMessage = $"已自动连接到云端（{registered.Name}），正在加载历史并启动后台采集...";
        BackgroundStatus = HeadlessSyncAgentHost.IsAgentRunning() ? "后台服务已启动" : "后台服务未运行";
#if DEBUG
        if (Program.DebugAgentError is not null) BackgroundStatus = Program.DebugAgentError;
#endif
        await LoadDevicesAsync(silent: true, ct);
    }

    private async Task RefreshConnectedDataAsync(CancellationToken ct, bool autoConnect = false)
    {
        InvalidateHistoryState(_historyState);
        InvalidateHistoryState(_trashState);
        var devicesReady = autoConnect ? RegisterAndLoadDevicesAsync(ct) : LoadDevicesAsync(silent: true, ct);
        await LoadHistoryAsync(reset: true, ct, devicesReady);
        FinishInitialHistoryLoading();
        try
        {
            await devicesReady;
        }
        finally
        {
            // Update the existing rows in place, including when registration failed.
            var names = Devices.ToDictionary(d => d.Id, d => d.Name, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(CurrentDeviceId)) names.TryAdd(CurrentDeviceId, CurrentDeviceName);
            foreach (var item in HistoryItems)
                item.DeviceName = names.GetValueOrDefault(item.DeviceId, item.DeviceId);
        }
        InvalidateFavoritesState();
        if (IsFavoritesTabVisible)
        {
            await RefreshFavoriteGroupsAsync(ct);
            await LoadFavoritesAsync(reset: true, ct);
        }
    }

    private async Task LoadDevicesAsync(bool silent, CancellationToken ct)
    {
        try
        {
            var list = await _deviceRepository.ListAsync(ct);
            Devices.Clear();
            foreach (var d in list)
            {
                Devices.Add(new DeviceItemViewModel(d, CurrentDeviceId));
            }
            UpdateDeviceFilterSelection();
            if (!silent)
            {
                StatusMessage = $"已加载 {Devices.Count} 台设备。";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载设备列表失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void BeginEditDeviceName(DeviceItemViewModel? item) => item?.BeginEdit();

    [RelayCommand]
    private void CancelEditDeviceName(DeviceItemViewModel? item) => item?.CancelEdit();

    [RelayCommand]
    private async Task RenameDeviceAsync(DeviceItemViewModel? item, CancellationToken ct)
    {
        var candidate = item?.IsEditingName == true ? item.EditingName : item?.Name;
        if (item is null || IsBusy || string.IsNullOrWhiteSpace(candidate)) return;
        var trimmed = candidate.Trim();
        IsBusy = true;
        try
        {
            var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            await _deviceRepository.RenameAsync(item.Id, trimmed, nowUs, ct);
            item.Name = trimmed;
            item.EditingName = trimmed;
            item.IsEditingName = false;
            if (item.IsCurrentDevice)
            {
                CurrentDeviceName = trimmed;
                await _identityService.GetOrCreateLocalIdentityAsync(CurrentDeviceName, ct);
            }
            StatusMessage = $"设备已重命名为：{trimmed}";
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
    private void DeleteDevice(DeviceItemViewModel? item)
    {
        if (item is null || IsBusy) return;

        if (!item.IsDisabled)
        {
            StatusMessage = $"无法删除「{item.Name}」：删除前必须先手动停用该设备，请先点击「停用设备」。";
            return;
        }

        RequestConfirm(
            title: "删除设备",
            message: $"确定要删除已停用的设备「{item.Name}」吗？（仅当该设备下无关联历史记录时才可删除）",
            confirmLabel: "确认删除",
            onConfirm: async _ =>
            {
                if (IsBusy) return;
                IsBusy = true;
                try
                {
                    var deleted = await _deviceRepository.DeleteDisabledEmptyDeviceAsync(item.Id);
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
            });
    }
}
