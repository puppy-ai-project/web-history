using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.App.ViewModels;

public partial class FavoriteGroupItemViewModel : ObservableObject
{
    public string Id { get; }
    public bool IsDefault { get; }
    public bool CanModify => !IsDefault;

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private long _recordCount;

    [ObservableProperty]
    private bool _isEditingName;

    [ObservableProperty]
    private string _editingName = string.Empty;

    public string RecordCountLabel => $"{RecordCount:N0} 条收藏";

    public FavoriteGroupItemViewModel(FavoriteGroup group)
    {
        Id = group.Id;
        IsDefault = group.IsDefault;
        _name = group.Name;
        _recordCount = group.RecordCount;
    }

    partial void OnRecordCountChanged(long value) => OnPropertyChanged(nameof(RecordCountLabel));

    public void BeginEdit()
    {
        if (IsDefault) return;
        EditingName = Name;
        IsEditingName = true;
    }

    public void CancelEdit()
    {
        EditingName = Name;
        IsEditingName = false;
    }

    public override string ToString() => Name;
}

public partial class FavoriteItemViewModel : ObservableObject
{
    public string Id { get; }
    public string? VisitId { get; }
    public string Url { get; }
    public string Domain { get; }
    public bool HasDomain { get; }
    public string DomainInitial { get; }
    public string Browser { get; }
    public string ProfileId { get; }
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string OriginalTitle { get; }
    public long VisitedAtUtcUs { get; }
    public long FavoritedAtUtcUs { get; }
    public string VisitedTimeLabel { get; }
    public string FavoritedTimeLabel { get; }
    public string SubtitleLabel { get; }
    public string DomainTimeLabel { get; }

    [ObservableProperty]
    private string _groupId;

    [ObservableProperty]
    private string _groupName;

    [ObservableProperty]
    private string _customTitle;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private Bitmap? _favicon;

    [ObservableProperty]
    private Avalonia.Thickness _rowBorderThickness = new(0, 0, 0, 1);

    [ObservableProperty]
    private int _rowNumber;

    public bool IsAlternateRow { get; private set; }
    public Avalonia.Thickness FavoriteOutline { get; private set; }

    public string RowNumberLabel => RowNumber > 0 ? RowNumber.ToString() : string.Empty;

    partial void OnRowNumberChanged(int value) => OnPropertyChanged(nameof(RowNumberLabel));

    internal void SetFavoritePosition(int index, int total)
    {
        RowNumber = index + 1;
        IsAlternateRow = index % 2 != 0;
        var top = index == 0;
        var bottom = index == total - 1;
        RowBorderThickness = bottom ? new Avalonia.Thickness(0) : new Avalonia.Thickness(0, 0, 0, 1);
        FavoriteOutline = new(0, top ? 1 : 0, 0, bottom ? 1 : 0);
        OnPropertyChanged(nameof(IsAlternateRow));
        OnPropertyChanged(nameof(FavoriteOutline));
    }

    public bool HasFavicon => Favicon is not null;

    partial void OnFaviconChanged(Bitmap? value) => OnPropertyChanged(nameof(HasFavicon));

    public FavoriteItemViewModel(FavoriteItem item, string groupName, string deviceName)
    {
        Id = item.Id;
        VisitId = item.VisitId;
        _groupId = item.GroupId;
        _groupName = groupName;
        _customTitle = BrowserTitle.Clean(item.CustomTitle);
        OriginalTitle = BrowserTitle.Clean(item.OriginalTitle) ?? _customTitle;
        Url = item.Url;
        Domain = item.Domain?.Trim() ?? string.Empty;
        HasDomain = !string.IsNullOrEmpty(Domain);
        DomainInitial = HasDomain ? char.ToUpperInvariant(Domain[0]).ToString() : "W";
        Browser = item.Browser;
        ProfileId = item.ProfileId;
        DeviceId = item.DeviceId;
        DeviceName = string.IsNullOrWhiteSpace(deviceName) ? item.DeviceId : deviceName;
        VisitedAtUtcUs = item.VisitedAtUtcUs;
        FavoritedAtUtcUs = item.FavoritedAtUtcUs;

        VisitedTimeLabel = TimestampConverter.ToLocalDateTimeOffset(item.VisitedAtUtcUs).ToString("yyyy-MM-dd HH:mm");
        FavoritedTimeLabel = TimestampConverter.ToLocalDateTimeOffset(item.FavoritedAtUtcUs).ToString("yyyy-MM-dd HH:mm");
        SubtitleLabel = HasDomain ? $"{Domain} · {DeviceName} · 收藏于 {FavoritedTimeLabel}" : $"{DeviceName} · 收藏于 {FavoritedTimeLabel}";
        DomainTimeLabel = HasDomain ? $"{Domain} · 收藏于 {FavoritedTimeLabel}" : $"收藏于 {FavoritedTimeLabel}";
    }
}

public sealed record GroupFilterOption(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed record FavoriteHeaderRow;

public sealed record FavoriteDetailRow(FavoriteItemViewModel Favorite);

public sealed record FavoritesFooterRow(bool HasMore);

public partial class MainWindowViewModel
{
    private HistoryCursor? _nextFavoritesCursor;
    private long _favoritesGeneration;
    private int _favoritesLoadMoreGate;
    private bool _favoritesLoaded;
    private bool _favoritesDirty = true;
    private Func<bool, Task>? _pendingConfirmAction;
    private VisitItemViewModel? _favoriteModalSourceVisit;
    private FavoriteItemViewModel? _favoriteModalEditingItem;
    private string? _favoriteModalExistingId;

    public bool IsFavoritesTabVisible => SelectedNavIndex == 4;

    // Capsule Sub-Tab under Favorites: 0 = 收藏列表, 1 = 分组管理
    [ObservableProperty]
    private int _favoritesSubTabIndex;

    public bool IsFavoritesListSubTab => FavoritesSubTabIndex == 0;
    public bool IsFavoritesGroupsSubTab => FavoritesSubTabIndex == 1;

    partial void OnFavoritesSubTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsFavoritesListSubTab));
        OnPropertyChanged(nameof(IsFavoritesGroupsSubTab));
    }

    // Favorites List State
    public ObservableCollection<FavoriteItemViewModel> FavoriteItems { get; } = [];
    public ObservableCollection<object> FavoriteRows { get; } = [];
    public ObservableCollection<FavoriteGroupItemViewModel> FavoriteGroups { get; } = [];
    public ObservableCollection<GroupFilterOption> FavoriteGroupFilterOptions { get; } = [new("all", "全部分组")];

    [ObservableProperty]
    private long _totalFavoritesCount;

    [ObservableProperty]
    private bool _hasMoreFavorites;

    [ObservableProperty]
    private bool _isLoadingFavorites;

    [ObservableProperty]
    private bool _isFavoritesLoadingMore;

    public bool IsFavoritesEmpty => _favoritesLoaded && FavoriteItems.Count == 0 && !IsLoadingFavorites;
    public bool IsFavoritesInitialLoading => IsLoadingFavorites;
    public bool ShowFavoritesContent => _favoritesLoaded && FavoriteItems.Count > 0 && !IsFavoritesInitialLoading;
    public bool ShowLoadMoreFavoritesButton => HasMoreFavorites && !IsFavoritesLoadingMore && !IsLoadingFavorites;
    public string VisibleFavoritesCountLabel => TotalFavoritesCount > FavoriteItems.Count
        ? $"共 {TotalFavoritesCount:N0} 条收藏（已加载 {FavoriteItems.Count:N0}）"
        : $"共 {TotalFavoritesCount:N0} 条收藏";

    // Favorites Search Filters
    [ObservableProperty]
    private bool _isFavFilterPanelExpanded = true;

    public string FavFilterToggleLabel => IsFavFilterPanelExpanded ? "收起筛选" : "展开筛选";

    [ObservableProperty]
    private string _favSearchField = "全部";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFavSearchQuery))]
    private string _favSearchQuery = string.Empty;

    public bool HasFavSearchQuery => !string.IsNullOrEmpty(FavSearchQuery);

    [RelayCommand]
    private void ClearFavSearchQuery()
    {
        FavSearchQuery = string.Empty;
    }

    [ObservableProperty]
    private GroupFilterOption? _favSelectedGroupFilter;

    [ObservableProperty]
    private string _favSelectedBrowserFilter = "全部";

    [ObservableProperty]
    private DateTime? _favVisitedStartDate;

    [ObservableProperty]
    private DateTime? _favVisitedEndDate;

    [ObservableProperty]
    private DateTime? _favFavoritedStartDate;

    [ObservableProperty]
    private DateTime? _favFavoritedEndDate;

    public bool HasFavFilters =>
        !string.IsNullOrWhiteSpace(FavSearchQuery) ||
        (FavSelectedGroupFilter is not null && FavSelectedGroupFilter.Id != "all") ||
        FavSelectedBrowserFilter != "全部" ||
        FavVisitedStartDate.HasValue || FavVisitedEndDate.HasValue ||
        FavFavoritedStartDate.HasValue || FavFavoritedEndDate.HasValue;

    // Group Management State
    [ObservableProperty]
    private string _newGroupName = string.Empty;

    // Add / Edit Favorite Modal State
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    private bool _isFavoriteModalVisible;

    [ObservableProperty]
    private bool _canRemoveFavoriteInModal;

    [ObservableProperty]
    private string _favoriteModalHeader = "添加到收藏";

    [ObservableProperty]
    private string _favoriteModalTitle = string.Empty;

    [ObservableProperty]
    private string _favoriteModalUrl = string.Empty;

    [ObservableProperty]
    private FavoriteGroupItemViewModel? _favoriteModalSelectedGroup;

    // Unified Confirmation Modal State
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    private bool _isConfirmModalVisible;

    [ObservableProperty]
    private string _confirmModalTitle = "确认删除";

    [ObservableProperty]
    private string _confirmModalMessage = string.Empty;

    [ObservableProperty]
    private string _confirmModalConfirmLabel = "确认删除";

    [ObservableProperty]
    private bool _showConfirmCheckbox;

    [ObservableProperty]
    private string _confirmModalCheckboxLabel = string.Empty;

    [ObservableProperty]
    private bool _confirmModalCheckboxChecked;

    [ObservableProperty]
    private bool _showConfirmTextInput;

    [ObservableProperty]
    private string _confirmModalInputPrompt = string.Empty;

    [ObservableProperty]
    private string _confirmModalInputText = string.Empty;

    [ObservableProperty]
    private string _confirmModalInputWatermark = string.Empty;

    private string? _confirmExpectedInput;

    public bool CanConfirmModalOk =>
        !ShowConfirmTextInput ||
        string.Equals(ConfirmModalInputText?.Trim(), _confirmExpectedInput, StringComparison.Ordinal);

    partial void OnIsFavFilterPanelExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(FavFilterToggleLabel));
        if (!_suppressFilterExpandPersist)
        {
            _ = PersistFilterPanelStatesAsync();
        }
    }
    partial void OnTotalFavoritesCountChanged(long value) => OnPropertyChanged(nameof(VisibleFavoritesCountLabel));
    partial void OnHasMoreFavoritesChanged(bool value) => OnPropertyChanged(nameof(ShowLoadMoreFavoritesButton));
    partial void OnIsLoadingFavoritesChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFavoritesEmpty));
        OnPropertyChanged(nameof(IsFavoritesInitialLoading));
        OnPropertyChanged(nameof(ShowFavoritesContent));
        OnPropertyChanged(nameof(ShowLoadMoreFavoritesButton));
    }
    partial void OnIsFavoritesLoadingMoreChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLoadMoreFavoritesButton));
    }
    partial void OnFavSearchQueryChanged(string value) => OnPropertyChanged(nameof(HasFavFilters));
    partial void OnFavSelectedGroupFilterChanged(GroupFilterOption? value) => OnPropertyChanged(nameof(HasFavFilters));
    partial void OnFavSelectedBrowserFilterChanged(string value) => OnPropertyChanged(nameof(HasFavFilters));
    partial void OnFavVisitedStartDateChanged(DateTime? value) => OnPropertyChanged(nameof(HasFavFilters));
    partial void OnFavVisitedEndDateChanged(DateTime? value) => OnPropertyChanged(nameof(HasFavFilters));
    partial void OnFavFavoritedStartDateChanged(DateTime? value) => OnPropertyChanged(nameof(HasFavFilters));
    partial void OnFavFavoritedEndDateChanged(DateTime? value) => OnPropertyChanged(nameof(HasFavFilters));

    partial void OnConfirmModalInputTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanConfirmModalOk));
        ConfirmModalOkCommand.NotifyCanExecuteChanged();
    }

    private void RequestConfirm(
        string title,
        string message,
        Func<bool, Task> onConfirm,
        string confirmLabel = "确认删除",
        string? checkboxLabel = null,
        bool checkboxDefaultChecked = false,
        string? expectedInput = null,
        string? inputPrompt = null,
        string? inputWatermark = null)
    {
        ConfirmModalTitle = title;
        ConfirmModalMessage = message;
        ConfirmModalConfirmLabel = confirmLabel;
        ShowConfirmCheckbox = !string.IsNullOrWhiteSpace(checkboxLabel);
        ConfirmModalCheckboxLabel = checkboxLabel ?? string.Empty;
        ConfirmModalCheckboxChecked = checkboxDefaultChecked;
        _confirmExpectedInput = expectedInput;
        ShowConfirmTextInput = !string.IsNullOrEmpty(expectedInput);
        ConfirmModalInputPrompt = inputPrompt ?? string.Empty;
        ConfirmModalInputWatermark = inputWatermark ?? string.Empty;
        ConfirmModalInputText = string.Empty;
        OnPropertyChanged(nameof(CanConfirmModalOk));
        ConfirmModalOkCommand.NotifyCanExecuteChanged();
        _pendingConfirmAction = onConfirm;
        IsConfirmModalVisible = true;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmModalOk))]
    private async Task ConfirmModalOkAsync()
    {
        if (!CanConfirmModalOk) return;
        var action = _pendingConfirmAction;
        var checkedFlag = ConfirmModalCheckboxChecked;
        IsConfirmModalVisible = false;
        _pendingConfirmAction = null;
        _confirmExpectedInput = null;
        ShowConfirmTextInput = false;
        ConfirmModalInputText = string.Empty;

        if (action is not null)
        {
            await action(checkedFlag);
        }
    }

    [RelayCommand]
    private void CancelConfirmModal()
    {
        IsConfirmModalVisible = false;
        _pendingConfirmAction = null;
        _confirmExpectedInput = null;
        ShowConfirmTextInput = false;
        ConfirmModalInputText = string.Empty;
    }

    private void InvalidateFavoritesState()
    {
        Interlocked.Increment(ref _favoritesGeneration);
        _favoritesLoaded = false;
        _favoritesDirty = true;
        _nextFavoritesCursor = null;
        IsLoadingFavorites = false;
        IsFavoritesLoadingMore = false;
    }

    [RelayCommand]
    private async Task SelectFavoritesTabAsync(CancellationToken ct)
    {
        if (IsFavoritesTabVisible) return;
        SelectedNavIndex = 4;
        if (IsConnected && _favoriteRepository is not null && (!_favoritesLoaded || _favoritesDirty) && !IsLoadingFavorites)
        {
            await LoadFavoritesAsync(reset: true, ct);
        }
    }

    [RelayCommand]
    private void SelectFavoritesListSubTab()
    {
        FavoritesSubTabIndex = 0;
        if (IsConnected && _favoriteRepository is not null && (!_favoritesLoaded || _favoritesDirty) && !IsLoadingFavorites)
        {
            _ = LoadFavoritesAsync(reset: true, CancellationToken.None);
        }
    }

    [RelayCommand]
    private void SelectFavoritesGroupsSubTab()
    {
        FavoritesSubTabIndex = 1;
        if (IsConnected && _favoriteRepository is not null)
        {
            _ = RefreshFavoriteGroupsAsync(CancellationToken.None);
        }
    }

    [RelayCommand]
    private void ToggleFavFilterPanel() => IsFavFilterPanelExpanded = !IsFavFilterPanelExpanded;

    [RelayCommand]
    private Task ExecuteFavoriteSearchAsync(CancellationToken ct) => LoadFavoritesAsync(reset: true, ct);

    [RelayCommand]
    private Task LoadMoreFavoritesAsync(CancellationToken ct) => TryLoadMoreFavoritesAsync(ct);

    public async Task TryLoadMoreFavoritesAsync(CancellationToken ct = default)
    {
        if (_favoriteRepository is null || !IsConnected || !HasMoreFavorites || IsLoadingFavorites || IsFavoritesLoadingMore || _nextFavoritesCursor is null)
            return;

        if (Interlocked.CompareExchange(ref _favoritesLoadMoreGate, 1, 0) != 0)
            return;

        try
        {
            await LoadFavoritesAsync(reset: false, ct);
        }
        finally
        {
            Interlocked.Exchange(ref _favoritesLoadMoreGate, 0);
        }
    }

    public void ToggleFavoriteExpanded(FavoriteItemViewModel item)
    {
        item.IsExpanded = !item.IsExpanded;
    }

    private void SyncFavoriteDetailRow(FavoriteItemViewModel item)
    {
        var index = FavoriteRows.IndexOf(item);
        if (index < 0) return;

        var hasDetail = index + 1 < FavoriteRows.Count &&
            FavoriteRows[index + 1] is FavoriteDetailRow detail &&
            ReferenceEquals(detail.Favorite, item);

        if (item.IsExpanded && !hasDetail)
        {
            FavoriteRows.Insert(index + 1, new FavoriteDetailRow(item));
        }
        else if (!item.IsExpanded && hasDetail)
        {
            FavoriteRows.RemoveAt(index + 1);
        }
    }

    private void RebuildFavoriteRows()
    {
        FavoriteRows.Clear();
        if (FavoriteItems.Count == 0) return;

        FavoriteRows.Add(new FavoriteHeaderRow());
        for (var i = 0; i < FavoriteItems.Count; i++)
        {
            var item = FavoriteItems[i];
            item.SetFavoritePosition(i, FavoriteItems.Count);
            FavoriteRows.Add(item);
            if (item.IsExpanded)
            {
                FavoriteRows.Add(new FavoriteDetailRow(item));
            }
        }
        FavoriteRows.Add(new FavoritesFooterRow(HasMoreFavorites));
    }

    private void AppendFavoriteRows(IReadOnlyList<FavoriteItemViewModel> added)
    {
        if (FavoriteRows.Count == 0 && FavoriteItems.Count > 0)
        {
            RebuildFavoriteRows();
            return;
        }
        if (FavoriteRows.LastOrDefault() is FavoritesFooterRow) FavoriteRows.RemoveAt(FavoriteRows.Count - 1);

        var start = FavoriteItems.Count - added.Count;
        if (start > 0) FavoriteItems[start - 1].SetFavoritePosition(start - 1, FavoriteItems.Count);

        for (var i = Math.Max(0, start); i < FavoriteItems.Count; i++)
        {
            var item = FavoriteItems[i];
            item.SetFavoritePosition(i, FavoriteItems.Count);
            FavoriteRows.Add(item);
            if (item.IsExpanded)
            {
                FavoriteRows.Add(new FavoriteDetailRow(item));
            }
        }
        if (FavoriteItems.Count > 0) FavoriteRows.Add(new FavoritesFooterRow(HasMoreFavorites));
    }

    [RelayCommand]
    private Task ClearFavoriteFiltersAsync(CancellationToken ct)
    {
        FavSearchField = "全部";
        FavSearchQuery = string.Empty;
        FavSelectedGroupFilter = FavoriteGroupFilterOptions.FirstOrDefault();
        FavSelectedBrowserFilter = "全部";
        FavVisitedStartDate = null;
        FavVisitedEndDate = null;
        FavFavoritedStartDate = null;
        FavFavoritedEndDate = null;
        return LoadFavoritesAsync(reset: true, ct);
    }

    public async Task RefreshFavoriteGroupsAsync(CancellationToken ct = default)
    {
        if (_favoriteRepository is null || !IsConnected) return;
        try
        {
            var groups = await _favoriteRepository.ListGroupsAsync(ct);
            var selectedFilterId = FavSelectedGroupFilter?.Id ?? "all";

            FavoriteGroups.Clear();
            FavoriteGroupFilterOptions.Clear();
            FavoriteGroupFilterOptions.Add(new GroupFilterOption("all", "全部分组"));

            foreach (var g in groups)
            {
                FavoriteGroups.Add(new FavoriteGroupItemViewModel(g));
                FavoriteGroupFilterOptions.Add(new GroupFilterOption(g.Id, g.Name));
            }

            FavSelectedGroupFilter = FavoriteGroupFilterOptions.FirstOrDefault(x => x.Id == selectedFilterId)
                                     ?? FavoriteGroupFilterOptions.FirstOrDefault();
        }
        catch (Exception ex)
        {
            ShowToast($"加载收藏分组失败：{ex.Message}");
        }
    }

    public async Task LoadFavoritesAsync(bool reset, CancellationToken ct = default)
    {
        if (_favoriteRepository is null || !IsConnected) return;
        if (!reset && (IsLoadingFavorites || IsFavoritesLoadingMore || !HasMoreFavorites || _nextFavoritesCursor is null)) return;

        var generation = reset ? Interlocked.Increment(ref _favoritesGeneration) : Interlocked.Read(ref _favoritesGeneration);
        var cursor = reset ? null : _nextFavoritesCursor;

        if (reset)
        {
            FavoritesScrollToTopRequested?.Invoke();
            IsFavoritesLoadingMore = false;
            IsLoadingFavorites = true;
        }
        else
        {
            IsFavoritesLoadingMore = true;
        }

        try
        {
            if (reset && FavoriteGroups.Count == 0)
            {
                await RefreshFavoriteGroupsAsync(ct);
            }

            if (generation != Interlocked.Read(ref _favoritesGeneration)) return;
            if (!reset && cursor is null) return;

            var page = await _favoriteRepository.QueryFavoritesAsync(BuildCurrentFavoriteQuery(cursor), ct);
            ct.ThrowIfCancellationRequested();
            if (generation != Interlocked.Read(ref _favoritesGeneration)) return;

            if (reset)
            {
                FavoritesScrollToTopRequested?.Invoke();
                FavoriteItems.Clear();
            }

            var groupMap = FavoriteGroups.ToDictionary(g => g.Id, g => g.Name, StringComparer.OrdinalIgnoreCase);
            var deviceMap = Devices.ToDictionary(d => d.Id, d => d.Name, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(CurrentDeviceId) && !string.IsNullOrWhiteSpace(CurrentDeviceName))
                deviceMap.TryAdd(CurrentDeviceId, CurrentDeviceName);

            var existingIds = new HashSet<string>(FavoriteItems.Select(x => x.Id), StringComparer.Ordinal);
            var added = new List<FavoriteItemViewModel>(page.Items.Count);
            foreach (var f in page.Items)
            {
                if (!existingIds.Add(f.Id)) continue;
                var groupName = groupMap.TryGetValue(f.GroupId, out var gn) ? gn : FavoriteGroup.DefaultGroupName;
                var devName = deviceMap.TryGetValue(f.DeviceId, out var dn) ? dn : f.DeviceId;
                var vm = new FavoriteItemViewModel(f, groupName, devName);
                vm.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(FavoriteItemViewModel.IsExpanded))
                        SyncFavoriteDetailRow(vm);
                };
                FavoriteItems.Add(vm);
                added.Add(vm);
            }

            if (added.Count > 0 && _faviconService is not null)
            {
                PopulateFavoriteFaviconsAsync(added);
            }

            if (page.TotalCount.HasValue)
                TotalFavoritesCount = page.TotalCount.Value;
            else if (reset)
                TotalFavoritesCount = FavoriteItems.Count;

            _nextFavoritesCursor = page.NextCursor;
            HasMoreFavorites = page.HasMore;
            _favoritesLoaded = true;
            _favoritesDirty = false;

            if (reset) RebuildFavoriteRows();
            else AppendFavoriteRows(added);

            OnPropertyChanged(nameof(IsFavoritesEmpty));
            OnPropertyChanged(nameof(ShowFavoritesContent));
            OnPropertyChanged(nameof(VisibleFavoritesCountLabel));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation == Interlocked.Read(ref _favoritesGeneration))
                ShowToast($"加载收藏列表失败：{ex.Message}");
        }
        finally
        {
            if (generation == Interlocked.Read(ref _favoritesGeneration))
            {
                if (reset) IsLoadingFavorites = false;
                else IsFavoritesLoadingMore = false;
                OnPropertyChanged(nameof(IsFavoritesEmpty));
                OnPropertyChanged(nameof(ShowFavoritesContent));
                OnPropertyChanged(nameof(VisibleFavoritesCountLabel));
            }
        }
    }

    private void PopulateFavoriteFaviconsAsync(IReadOnlyList<FavoriteItemViewModel> items)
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
                        foreach (var item in targets) item.Favicon = bitmap;
                    });
                }
            });
        }
    }

    private FavoriteQuery BuildCurrentFavoriteQuery(HistoryCursor? cursor)
    {
        var offset = DateTimeOffset.Now.Offset;

        long? visitedFrom = FavVisitedStartDate.HasValue
            ? TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(FavVisitedStartDate.Value.Date, offset))
            : null;
        long? visitedTo = FavVisitedEndDate.HasValue
            ? TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(FavVisitedEndDate.Value.Date.AddDays(1), offset)) - 1
            : null;

        long? favFrom = FavFavoritedStartDate.HasValue
            ? TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(FavFavoritedStartDate.Value.Date, offset))
            : null;
        long? favTo = FavFavoritedEndDate.HasValue
            ? TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(FavFavoritedEndDate.Value.Date.AddDays(1), offset)) - 1
            : null;

        var searchField = FavSearchField switch
        {
            "标题" => SearchFieldKind.Title,
            "网址" => SearchFieldKind.Url,
            "域名" => SearchFieldKind.Domain,
            _ => SearchFieldKind.All
        };

        return new FavoriteQuery(
            SearchText: string.IsNullOrWhiteSpace(FavSearchQuery) ? null : FavSearchQuery.Trim(),
            SearchField: searchField,
            GroupId: FavSelectedGroupFilter is { Id: not "all" } g ? g.Id : null,
            Browser: FavSelectedBrowserFilter == "全部" ? null : FavSelectedBrowserFilter,
            VisitedFromUtcUs: visitedFrom,
            VisitedToUtcUs: visitedTo,
            FavoritedFromUtcUs: favFrom,
            FavoritedToUtcUs: favTo,
            Cursor: cursor,
            Limit: 100);
    }

    // Open Add/Edit Favorite Modal from History Row
    [RelayCommand]
    private async Task OpenFavoriteModalForVisitAsync(VisitItemViewModel? visit, CancellationToken ct)
    {
        if (visit is null || _favoriteRepository is null || !IsConnected) return;

        if (FavoriteGroups.Count == 0)
            await RefreshFavoriteGroupsAsync(ct);

        _favoriteModalSourceVisit = visit;
        _favoriteModalEditingItem = null;
        _favoriteModalExistingId = visit.FavoriteId;

        if (visit.IsFavorited && !string.IsNullOrWhiteSpace(visit.FavoriteId))
        {
            var existingMap = await _favoriteRepository.GetByVisitIdsAsync([visit.Id], ct);
            if (existingMap.TryGetValue(visit.Id, out var existing))
            {
                _favoriteModalExistingId = existing.Id;
                CanRemoveFavoriteInModal = true;
                FavoriteModalHeader = "编辑收藏";
                FavoriteModalTitle = existing.CustomTitle;
                FavoriteModalUrl = existing.Url;
                FavoriteModalSelectedGroup = FavoriteGroups.FirstOrDefault(g => g.Id == existing.GroupId)
                                             ?? FavoriteGroups.FirstOrDefault();
                IsFavoriteModalVisible = true;
                return;
            }
        }

        CanRemoveFavoriteInModal = false;
        FavoriteModalHeader = "添加到收藏";
        FavoriteModalTitle = visit.Title;
        FavoriteModalUrl = visit.Url;
        FavoriteModalSelectedGroup = FavoriteGroups.FirstOrDefault(g => g.IsDefault)
                                     ?? FavoriteGroups.FirstOrDefault();
        IsFavoriteModalVisible = true;
    }

    // Open Edit Favorite Modal from Favorites List
    [RelayCommand]
    private async Task OpenFavoriteModalForEditAsync(FavoriteItemViewModel? fav, CancellationToken ct)
    {
        if (fav is null || _favoriteRepository is null || !IsConnected) return;

        if (FavoriteGroups.Count == 0)
            await RefreshFavoriteGroupsAsync(ct);

        _favoriteModalSourceVisit = null;
        _favoriteModalEditingItem = fav;
        _favoriteModalExistingId = fav.Id;
        CanRemoveFavoriteInModal = true;

        FavoriteModalHeader = "编辑收藏";
        FavoriteModalTitle = fav.CustomTitle;
        FavoriteModalUrl = fav.Url;
        FavoriteModalSelectedGroup = FavoriteGroups.FirstOrDefault(g => g.Id == fav.GroupId)
                                     ?? FavoriteGroups.FirstOrDefault();
        IsFavoriteModalVisible = true;
    }

    [RelayCommand]
    private async Task SaveFavoriteModalAsync(CancellationToken ct)
    {
        if (_favoriteRepository is null) return;
        var title = string.IsNullOrWhiteSpace(FavoriteModalTitle) ? FavoriteModalUrl : FavoriteModalTitle.Trim();
        var group = FavoriteModalSelectedGroup ?? FavoriteGroups.FirstOrDefault();
        var groupId = group?.Id ?? FavoriteGroup.DefaultGroupId;
        var groupName = group?.Name ?? FavoriteGroup.DefaultGroupName;
        var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);

        try
        {
            FavoriteItem toSave;
            if (_favoriteModalEditingItem is not null)
            {
                var cur = _favoriteModalEditingItem;
                toSave = new FavoriteItem(
                    Id: cur.Id,
                    VisitId: cur.VisitId,
                    GroupId: groupId,
                    CustomTitle: title,
                    OriginalTitle: cur.OriginalTitle,
                    Url: cur.Url,
                    Domain: cur.Domain,
                    Browser: cur.Browser,
                    ProfileId: cur.ProfileId,
                    DeviceId: cur.DeviceId,
                    VisitedAtUtcUs: cur.VisitedAtUtcUs,
                    FavoritedAtUtcUs: cur.FavoritedAtUtcUs,
                    UpdatedAtUtcUs: nowUs);
            }
            else if (_favoriteModalSourceVisit is not null)
            {
                var v = _favoriteModalSourceVisit;
                var favId = string.IsNullOrWhiteSpace(_favoriteModalExistingId)
                    ? Guid.NewGuid().ToString("D")
                    : _favoriteModalExistingId;
                toSave = new FavoriteItem(
                    Id: favId,
                    VisitId: v.Id,
                    GroupId: groupId,
                    CustomTitle: title,
                    OriginalTitle: v.Title,
                    Url: v.Url,
                    Domain: v.Domain,
                    Browser: v.Browser,
                    ProfileId: v.ProfileId,
                    DeviceId: v.DeviceId,
                    VisitedAtUtcUs: v.VisitedAtUtcUs,
                    FavoritedAtUtcUs: nowUs,
                    UpdatedAtUtcUs: nowUs);
            }
            else
            {
                IsFavoriteModalVisible = false;
                return;
            }

            var saved = await _favoriteRepository.UpsertFavoriteAsync(toSave, ct);

            if (_favoriteModalSourceVisit is not null)
            {
                _favoriteModalSourceVisit.IsFavorited = true;
                _favoriteModalSourceVisit.FavoriteId = saved.Id;
                _favoritesDirty = true;
            }

            if (_favoriteModalEditingItem is not null)
            {
                _favoriteModalEditingItem.CustomTitle = BrowserTitle.Clean(saved.CustomTitle);
                _favoriteModalEditingItem.GroupId = saved.GroupId;
                _favoriteModalEditingItem.GroupName = groupName;
            }

            IsFavoriteModalVisible = false;
            await RefreshFavoriteGroupsAsync(ct);
            if (IsFavoritesTabVisible)
                await LoadFavoritesAsync(reset: true, ct);

            ShowToast($"已收藏至「{groupName}」。");
        }
        catch (Exception ex)
        {
            ShowToast($"保存收藏失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void CancelFavoriteModal()
    {
        IsFavoriteModalVisible = false;
        CanRemoveFavoriteInModal = false;
        _favoriteModalSourceVisit = null;
        _favoriteModalEditingItem = null;
        _favoriteModalExistingId = null;
    }

    [RelayCommand]
    private void RemoveFavoriteFromModal()
    {
        if (_favoriteRepository is null || string.IsNullOrWhiteSpace(_favoriteModalExistingId)) return;
        var favId = _favoriteModalExistingId;
        var title = string.IsNullOrWhiteSpace(FavoriteModalTitle) ? FavoriteModalUrl : FavoriteModalTitle.Trim();
        var sourceVisit = _favoriteModalSourceVisit;
        var editingItem = _favoriteModalEditingItem;

        RequestConfirm(
            title: "取消收藏",
            message: $"确定要取消收藏「{title}」吗？取消收藏不会删除原浏览历史记录。",
            confirmLabel: "确认取消收藏",
            onConfirm: async _ =>
            {
                try
                {
                    await _favoriteRepository.DeleteFavoriteAsync(favId);

                    if (sourceVisit is not null)
                    {
                        sourceVisit.IsFavorited = false;
                        sourceVisit.FavoriteId = null;
                    }

                    var historyMatch = HistoryItems.FirstOrDefault(v => v.FavoriteId == favId);
                    if (historyMatch is not null)
                    {
                        historyMatch.IsFavorited = false;
                        historyMatch.FavoriteId = null;
                    }

                    var favMatch = editingItem ?? FavoriteItems.FirstOrDefault(f => f.Id == favId);
                    if (favMatch is not null)
                    {
                        FavoriteItems.Remove(favMatch);
                        UpdateFavoriteRowBorders();
                        TotalFavoritesCount = Math.Max(FavoriteItems.Count, TotalFavoritesCount - 1);
                        OnPropertyChanged(nameof(IsFavoritesEmpty));
                        OnPropertyChanged(nameof(ShowFavoritesContent));
                        OnPropertyChanged(nameof(VisibleFavoritesCountLabel));
                    }

                    CancelFavoriteModal();
                    await RefreshFavoriteGroupsAsync();
                    ShowToast("已取消收藏。");
                }
                catch (Exception ex)
                {
                    ShowToast($"取消收藏失败：{ex.Message}");
                }
            });
    }

    // Favorite Item Actions
    [RelayCommand]
    private void CopyFavoriteUrl(FavoriteItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Url)) return;
        CopyTextRequested?.Invoke(item.Url);
        ShowToast($"已复制链接：{item.Domain}");
    }

    [RelayCommand]
    private void CopyFavoriteTitle(FavoriteItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.CustomTitle)) return;
        CopyTextRequested?.Invoke(item.CustomTitle);
        ShowToast("已复制收藏标题。");
    }

    [RelayCommand]
    private void CopyFavoriteOriginalTitle(FavoriteItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.OriginalTitle)) return;
        CopyTextRequested?.Invoke(item.OriginalTitle);
        ShowToast("已复制原标题。");
    }

    private void UpdateFavoriteRowBorders()
    {
        RebuildFavoriteRows();
    }

    [RelayCommand]
    private async Task OpenFavoriteUrlAsync(FavoriteItemViewModel? item, CancellationToken ct)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Url)) return;
        var ok = await _externalLauncher.OpenUrlAsync(item.Url, ct);
        if (!ok) ShowToast("安全拦截：仅允许打开 http:// 或 https:// 链接。");
    }

    [RelayCommand]
    private void DeleteFavorite(FavoriteItemViewModel? item)
    {
        if (item is null || _favoriteRepository is null) return;
        RequestConfirm(
            title: "移除收藏",
            message: $"确定要移除收藏「{item.CustomTitle}」吗？移除收藏不会删除原浏览历史记录。",
            confirmLabel: "确认移除",
            onConfirm: async _ =>
            {
                try
                {
                    await _favoriteRepository.DeleteFavoriteAsync(item.Id);
                    FavoriteItems.Remove(item);
                    UpdateFavoriteRowBorders();
                    TotalFavoritesCount = Math.Max(FavoriteItems.Count, TotalFavoritesCount - 1);
                    OnPropertyChanged(nameof(IsFavoritesEmpty));
                    OnPropertyChanged(nameof(ShowFavoritesContent));
                    OnPropertyChanged(nameof(VisibleFavoritesCountLabel));

                    if (!string.IsNullOrWhiteSpace(item.VisitId))
                    {
                        var historyMatch = HistoryItems.FirstOrDefault(v => v.Id == item.VisitId);
                        if (historyMatch is not null)
                        {
                            historyMatch.IsFavorited = false;
                            historyMatch.FavoriteId = null;
                        }
                    }

                    await RefreshFavoriteGroupsAsync();
                    ShowToast("已移除收藏。");
                }
                catch (Exception ex)
                {
                    ShowToast($"移除收藏失败：{ex.Message}");
                }
            });
    }

    // Favorite Group Management Commands
    [RelayCommand]
    private async Task CreateFavoriteGroupAsync(CancellationToken ct)
    {
        if (_favoriteRepository is null || string.IsNullOrWhiteSpace(NewGroupName)) return;
        var name = NewGroupName.Trim();
        if (FavoriteGroups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowToast($"分组「{name}」已存在。");
            return;
        }

        try
        {
            await _favoriteRepository.CreateGroupAsync(name, ct);
            NewGroupName = string.Empty;
            await RefreshFavoriteGroupsAsync(ct);
            ShowToast($"已新增分组「{name}」。");
        }
        catch (Exception ex)
        {
            ShowToast($"新增分组失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void BeginEditGroupName(FavoriteGroupItemViewModel? group) => group?.BeginEdit();

    [RelayCommand]
    private void CancelEditGroupName(FavoriteGroupItemViewModel? group) => group?.CancelEdit();

    [RelayCommand]
    private async Task RenameFavoriteGroupAsync(FavoriteGroupItemViewModel? group, CancellationToken ct)
    {
        if (group is null || group.IsDefault || _favoriteRepository is null) return;
        var trimmed = group.EditingName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return;

        try
        {
            await _favoriteRepository.RenameGroupAsync(group.Id, trimmed, ct);
            group.Name = trimmed;
            group.IsEditingName = false;
            _favoritesDirty = true;
            await RefreshFavoriteGroupsAsync(ct);
            ShowToast($"分组已重命名为「{trimmed}」。");
        }
        catch (Exception ex)
        {
            ShowToast($"重命名分组失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void DeleteFavoriteGroup(FavoriteGroupItemViewModel? group)
    {
        if (group is null || _favoriteRepository is null) return;
        if (group.IsDefault)
        {
            ShowToast("默认分组不能删除。");
            return;
        }

        if (group.RecordCount > 0)
        {
            RequestConfirm(
                title: "删除收藏分组",
                message: $"分组「{group.Name}」下共有 {group.RecordCount:N0} 条收藏记录。默认仅删除分组，并将这些记录移至「默认分组」。",
                confirmLabel: "确认删除",
                checkboxLabel: $"同时移除该分组下的 {group.RecordCount:N0} 条收藏记录",
                checkboxDefaultChecked: false,
                onConfirm: async deleteRecords => await ExecuteDeleteGroupAsync(group, deleteRecords));
        }
        else
        {
            RequestConfirm(
                title: "删除收藏分组",
                message: $"确定要删除空分组「{group.Name}」吗？",
                confirmLabel: "确认删除",
                onConfirm: async _ => await ExecuteDeleteGroupAsync(group, deleteRecords: false));
        }
    }

    private async Task ExecuteDeleteGroupAsync(FavoriteGroupItemViewModel group, bool deleteRecords)
    {
        if (_favoriteRepository is null) return;
        try
        {
            await _favoriteRepository.DeleteGroupAsync(group.Id, deleteFavorites: deleteRecords);
            await RefreshFavoriteGroupsAsync();
            if (IsFavoritesTabVisible)
                await LoadFavoritesAsync(reset: true);
            ShowToast(deleteRecords
                ? $"已删除分组「{group.Name}」及其下的收藏记录。"
                : $"已删除分组「{group.Name}」，记录已移至「默认分组」。");
        }
        catch (Exception ex)
        {
            ShowToast($"删除分组失败：{ex.Message}");
        }
    }
}
