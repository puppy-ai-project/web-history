using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.App.ViewModels;

public sealed record TrashDetailRow(VisitItemViewModel Visit);

public sealed record TrashFooterRow(bool HasMore);

public partial class MainWindowViewModel
{
    private bool _suppressTrashSelectionUpdates;
    public ObservableCollection<VisitItemViewModel> TrashItems => _trashState.Items;
    public ObservableCollection<HistoryDayGroupViewModel> TrashDayGroups => _trashState.Groups;
    public ObservableCollection<object> TrashRows { get; } = new();
    public IReadOnlyList<string> TrashBrowserOptions { get; } = ["全部", "chrome", "edge", "brave", "firefox", "safari"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrashSearchQuery))]
    private string _trashSearchQuery = string.Empty;

    public bool HasTrashSearchQuery => !string.IsNullOrEmpty(TrashSearchQuery);

    [RelayCommand]
    private void ClearTrashSearchQuery()
    {
        TrashSearchQuery = string.Empty;
    }
    [ObservableProperty] private string _trashSearchField = "全部";
    [ObservableProperty] private string _trashSelectedBrowser = "全部";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTrashVisitedFilter))] private DateTime? _trashVisitedStartDate;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTrashVisitedFilter))] private DateTime? _trashVisitedEndDate;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTrashVisitedFilter))] private string _trashVisitedStartHour = "00";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTrashVisitedFilter))] private string _trashVisitedStartMinute = "00";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTrashVisitedFilter))] private string _trashVisitedEndHour = "23";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTrashVisitedFilter))] private string _trashVisitedEndMinute = "59";
    [ObservableProperty] private bool _isTrashBatchMode;
    [ObservableProperty] private int _trashSelectedCount;
    [ObservableProperty] private bool _isTrashLoading;
    [ObservableProperty] private bool _isTrashLoadingMore;
    [ObservableProperty] private bool _trashHasMore;
    [ObservableProperty] private long _trashTotalCount;

    [ObservableProperty] private bool _isTrashStickyHeaderVisible;
    [ObservableProperty] private string _trashStickyDateHeaderTitle = string.Empty;
    [ObservableProperty] private string _trashStickyDateHeaderCount = string.Empty;
    [ObservableProperty] private HistoryDayGroupViewModel? _trashStickyDayGroup;

    public bool ShowTrashStickyHeader => IsTrashStickyHeaderVisible && !IsTrashLoading;

    public bool IsTrashStickyDaySelected
    {
        get => TrashStickyDayGroup?.IsDaySelected ?? false;
        set
        {
            if (TrashStickyDayGroup is not null && TrashStickyDayGroup.IsDaySelected != value)
            {
                TrashStickyDayGroup.IsDaySelected = value;
                OnPropertyChanged();
            }
        }
    }

    partial void OnIsTrashStickyHeaderVisibleChanged(bool value) => OnPropertyChanged(nameof(ShowTrashStickyHeader));
    partial void OnTrashStickyDayGroupChanged(HistoryDayGroupViewModel? value) => OnPropertyChanged(nameof(IsTrashStickyDaySelected));

    public bool ShowTrashEmpty => _trashState.Loaded && !IsTrashLoading && TrashItems.Count == 0 && !HasTrashError;
    public bool ShowLoadMoreTrashButton => TrashHasMore && !IsTrashLoadingMore && !IsTrashLoading;
    public bool CanEmptyTrash => IsConnected && !IsTrashLoading && (TrashTotalCount > 0 || TrashItems.Count > 0);
    public bool HasTrashVisitedFilter => TrashVisitedStartDate.HasValue || TrashVisitedEndDate.HasValue || TrashVisitedStartHour != "00" || TrashVisitedStartMinute != "00" || TrashVisitedEndHour != "23" || TrashVisitedEndMinute != "59";
    public bool HasTrashSelection => TrashSelectedCount > 0;
    public string TrashSelectedLabel => $"已选择 {TrashSelectedCount} 项";
    public string TrashBatchModeLabel => IsTrashBatchMode ? "退出批量" : "批量操作";
    public string TrashCountLabel => TrashTotalCount > TrashItems.Count ? $"共 {TrashTotalCount:N0} 条记录（已加载 {TrashItems.Count:N0}）" : $"共 {TrashTotalCount:N0} 条记录";

    partial void OnIsTrashLoadingChanged(bool value) { OnPropertyChanged(nameof(ShowTrashEmpty)); OnPropertyChanged(nameof(ShowLoadMoreTrashButton)); OnPropertyChanged(nameof(CanEmptyTrash)); OnPropertyChanged(nameof(ShowTrashStickyHeader)); }
    partial void OnIsTrashLoadingMoreChanged(bool value) => OnPropertyChanged(nameof(ShowLoadMoreTrashButton));
    partial void OnTrashHasMoreChanged(bool value) => OnPropertyChanged(nameof(ShowLoadMoreTrashButton));
    partial void OnTrashErrorChanged(string value) => OnPropertyChanged(nameof(ShowTrashEmpty));
    partial void OnTrashSelectedCountChanged(int value) { OnPropertyChanged(nameof(HasTrashSelection)); OnPropertyChanged(nameof(TrashSelectedLabel)); }
    partial void OnIsTrashBatchModeChanged(bool value)
    {
        OnPropertyChanged(nameof(TrashBatchModeLabel));
        if (!value) ClearTrashSelection();
    }
    partial void OnTrashTotalCountChanged(long value) { OnPropertyChanged(nameof(TrashCountLabel)); OnPropertyChanged(nameof(CanEmptyTrash)); }

    [RelayCommand]
    private void ToggleTrashBatchMode() => IsTrashBatchMode = !IsTrashBatchMode;

    [RelayCommand]
    private void ClearTrashSelection()
    {
        _trashState.SelectedDays.Clear();
        foreach (var group in TrashDayGroups) group.SetDaySelectedSilent(false);
        _suppressTrashSelectionUpdates = true;
        try { foreach (var item in TrashItems) item.IsSelected = false; }
        finally { _suppressTrashSelectionUpdates = false; }
        TrashSelectedCount = 0;
        OnPropertyChanged(nameof(IsTrashStickyDaySelected));
    }

    [RelayCommand]
    private Task SearchTrashAsync(CancellationToken ct) => LoadTrashAsync(reset: true, ct);

    [RelayCommand]
    private void ClearTrashVisitedFilter()
    {
        TrashVisitedStartDate = null; TrashVisitedEndDate = null;
        TrashVisitedStartHour = "00"; TrashVisitedStartMinute = "00"; TrashVisitedEndHour = "23"; TrashVisitedEndMinute = "59";
        _ = LoadTrashAsync(reset: true, CancellationToken.None);
    }

    [RelayCommand]
    private Task LoadMoreTrashAsync(CancellationToken ct) => TryLoadMoreTrashAsync(ct);

    public async Task TryLoadMoreTrashAsync(CancellationToken ct = default)
    {
        if (!IsConnected || !TrashHasMore || IsTrashLoading || IsTrashLoadingMore || _trashState.Cursor is null)
            return;

        if (Interlocked.CompareExchange(ref _trashState.LoadMoreGate, 1, 0) != 0)
            return;

        try
        {
            await LoadTrashAsync(reset: false, ct);
        }
        finally
        {
            Interlocked.Exchange(ref _trashState.LoadMoreGate, 0);
        }
    }

    public void ToggleTrashVisitExpanded(VisitItemViewModel item)
    {
        item.IsExpanded = !item.IsExpanded;
    }

    private void SyncTrashDetailRow(VisitItemViewModel item)
    {
        var index = TrashRows.IndexOf(item);
        if (index < 0) return;

        var hasDetail = index + 1 < TrashRows.Count &&
            TrashRows[index + 1] is TrashDetailRow detail &&
            ReferenceEquals(detail.Visit, item);

        if (item.IsExpanded && !hasDetail)
        {
            TrashRows.Insert(index + 1, new TrashDetailRow(item));
        }
        else if (!item.IsExpanded && hasDetail)
        {
            TrashRows.RemoveAt(index + 1);
        }
    }

    private void OnTrashDaySelectionChanged(HistoryDayGroupViewModel group, bool selected)
    {
        if (selected) _trashState.SelectedDays.Add(group.LocalDate);
        else _trashState.SelectedDays.Remove(group.LocalDate);
        _suppressTrashSelectionUpdates = true;
        try { foreach (var item in group.Items) item.IsSelected = selected; }
        finally { _suppressTrashSelectionUpdates = false; }
        TrashSelectedCount = TrashItems.Count(x => x.IsSelected);
        if (TrashStickyDayGroup?.LocalDate == group.LocalDate)
            OnPropertyChanged(nameof(IsTrashStickyDaySelected));
    }

    private void RebuildTrashGroups()
    {
        var previousStickyDate = TrashStickyDayGroup?.LocalDate;
        TrashDayGroups.Clear();
        TrashRows.Clear();
        AppendTrashGroups(TrashItems);
        TrashStickyDayGroup = TrashDayGroups.FirstOrDefault(g => g.LocalDate == previousStickyDate);
        if (TrashStickyDayGroup is null) IsTrashStickyHeaderVisible = false;
    }

    private void AppendTrashGroups(IReadOnlyList<VisitItemViewModel> added)
    {
        if (TrashRows.LastOrDefault() is TrashFooterRow) TrashRows.RemoveAt(TrashRows.Count - 1);
        var nextRowNumber = Math.Max(1, TrashItems.Count - added.Count + 1);
        foreach (var day in added.GroupBy(x => x.LocalDate))
        {
            var group = TrashDayGroups.LastOrDefault();
            long? total = _trashState.DailyCounts.TryGetValue(day.Key, out var count) && count > 0 ? count : null;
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
                    _trashState.SelectedDays.Contains(day.Key), OnTrashDaySelectionChanged);
                TrashDayGroups.Add(group);
                TrashRows.Add(group);
            }
            for (var i = start; i < group.Items.Count; i++)
            {
                var item = group.Items[i];
                item.RowNumber = nextRowNumber++;
                item.SetHistoryPosition(group, i);
                TrashRows.Add(item);
                if (item.IsExpanded)
                {
                    TrashRows.Add(new TrashDetailRow(item));
                }
            }
        }
        if (TrashItems.Count > 0) TrashRows.Add(new TrashFooterRow(TrashHasMore));
        OnPropertyChanged(nameof(ShowTrashEmpty));
        OnPropertyChanged(nameof(TrashCountLabel));
    }

    private static long StartOfLocalDay(DateTime date) => TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(DateTime.SpecifyKind(date.Date, DateTimeKind.Local)));
    private static long TrashVisitTime(DateTime date, string hour, string minute, bool end)
    {
        var h = int.TryParse(hour, out var parsedHour) ? Math.Clamp(parsedHour, 0, 23) : end ? 23 : 0;
        var m = int.TryParse(minute, out var parsedMinute) ? Math.Clamp(parsedMinute, 0, 59) : end ? 59 : 0;
        var local = date.Date.AddHours(h).AddMinutes(m + (end ? 1 : 0));
        return TimestampConverter.ToUnixUtcMicroseconds(new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local))) - (end ? 1 : 0);
    }

    private HistoryQuery BuildTrashQuery(HistoryCursor? cursor)
    {
        var searchField = TrashSearchField switch { "标题" => SearchFieldKind.Title, "网址" => SearchFieldKind.Url, "域名" => SearchFieldKind.Domain, _ => SearchFieldKind.All };
        return new HistoryQuery(
            SearchText: string.IsNullOrWhiteSpace(TrashSearchQuery) ? null : TrashSearchQuery.Trim(),
            SearchField: searchField,
            Browser: TrashSelectedBrowser == "全部" ? null : TrashSelectedBrowser,
            FromUtcUs: TrashVisitedStartDate.HasValue ? TrashVisitTime(TrashVisitedStartDate.Value, TrashVisitedStartHour, TrashVisitedStartMinute, false) : null,
            ToUtcUs: TrashVisitedEndDate.HasValue ? TrashVisitTime(TrashVisitedEndDate.Value, TrashVisitedEndHour, TrashVisitedEndMinute, true) : null,
            Cursor: cursor, Limit: 100, Trash: true,
            DeletedFromUtcUs: DeletedStartDate.HasValue ? StartOfLocalDay(DeletedStartDate.Value) : null,
            DeletedBeforeUtcUs: DeletedEndDate.HasValue ? StartOfLocalDay(DeletedEndDate.Value.AddDays(1)) : null);
    }

    private async Task LoadTrashAsync(bool reset, CancellationToken ct)
    {
        if (!IsConnected || (!reset && (!TrashHasMore || _trashState.Cursor is null || IsTrashLoading || IsTrashLoadingMore))) return;
        var state = _trashState;
        var generation = reset ? Interlocked.Increment(ref state.Generation) : Interlocked.Read(ref state.Generation);
        var query = BuildTrashQuery(reset ? null : state.Cursor);
        if (reset)
        {
            IsTrashStickyHeaderVisible = false;
            TrashStickyDayGroup = null;
            TrashScrollToTopRequested?.Invoke();
            state.Searching = true;
            state.Dirty = true;
            IsTrashLoadingMore = false;
            IsTrashLoading = true;
            TrashError = string.Empty;
        }
        else IsTrashLoadingMore = true;
        try
        {
            var page = await _historyRepository.QueryAsync(query, ct);
            ct.ThrowIfCancellationRequested();
            if (generation != Interlocked.Read(ref state.Generation)) return;
            if (reset) { TrashItems.Clear(); state.SelectedDays.Clear(); TrashSelectedCount = 0; }
            var ids = TrashItems.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var devices = Devices.ToDictionary(x => x.Id, x => x.Name, StringComparer.OrdinalIgnoreCase);
            var added = new List<VisitItemViewModel>();
            foreach (var visit in page.Items)
            {
                if (!ids.Add(visit.Id)) continue;
                var item = new VisitItemViewModel(visit, devices.GetValueOrDefault(visit.DeviceId, visit.DeviceId));
                if (!reset && IsTrashBatchMode && state.SelectedDays.Contains(item.LocalDate)) item.IsSelected = true;
                item.PropertyChanged += (_, args) =>
                {
                    if (!_suppressTrashSelectionUpdates && args.PropertyName == nameof(VisitItemViewModel.IsSelected))
                        TrashSelectedCount = TrashItems.Count(x => x.IsSelected);
                    else if (args.PropertyName == nameof(VisitItemViewModel.IsExpanded))
                        SyncTrashDetailRow(item);
                };
                TrashItems.Add(item);
                added.Add(item);
            }
            if (added.Count > 0 && _faviconService is not null) PopulateFaviconsAsync(added);
            if (page.DailyCounts is not null) state.DailyCounts = new(page.DailyCounts);
            else if (reset) state.DailyCounts.Clear();
            state.Total = page.TotalCount ?? (reset ? TrashItems.Count : Math.Max(state.Total, TrashItems.Count));
            state.Cursor = page.NextCursor;
            state.HasMore = page.HasMore;
            state.Loaded = true;
            state.Dirty = false;
            TrashTotalCount = state.Total;
            TrashHasMore = state.HasMore;
            if (reset)
            {
                TrashStickyDayGroup = null;
                IsTrashStickyHeaderVisible = false;
                TrashScrollToTopRequested?.Invoke();
                RebuildTrashGroups();
            }
            else
            {
                AppendTrashGroups(added);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (generation == Interlocked.Read(ref state.Generation)) TrashError = $"加载回收站失败：{ex.Message}"; }
        finally
        {
            if (generation == Interlocked.Read(ref state.Generation))
            {
                if (reset) { state.Searching = false; IsTrashLoading = false; }
                else IsTrashLoadingMore = false;
                OnPropertyChanged(nameof(ShowTrashEmpty));
                OnPropertyChanged(nameof(TrashCountLabel));
            }
        }
    }
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SelectTrashTabAsync(CancellationToken ct)
    {
        if (IsTrashTabVisible) return;
        SelectedNavIndex = 5;
        TrashError = string.Empty;
        if ((!_trashState.Loaded || _trashState.Dirty) && !_trashState.Searching)
            await LoadTrashAsync(reset: true, ct);
    }

    [RelayCommand]
    private void RestoreTrashItem(VisitItemViewModel? item)
    {
        if (item is not null) ConfirmRestore([item]);
    }

    [RelayCommand]
    private void RestoreSelectedTrash() => ConfirmRestore(TrashItems.Where(x => x.IsSelected).ToList());

    private void ConfirmRestore(IReadOnlyList<VisitItemViewModel> items)
    {
        if (items.Count == 0 || IsBusy) return;
        RequestConfirm("恢复记录", $"确定恢复选中的 {items.Count} 条记录到历史列表吗？",
            async _ => await UpdateTrashAsync(items, permanent: false, CancellationToken.None), "确认恢复");
    }

    [RelayCommand]
    private void DeleteTrashItem(VisitItemViewModel? item)
    {
        if (item is not null) ConfirmPermanentDeletion([item]);
    }

    [RelayCommand]
    private void DeleteSelectedTrash() => ConfirmPermanentDeletion(TrashItems.Where(x => x.IsSelected).ToList());

    [RelayCommand]
    private void EmptyTrash()
    {
        if (!CanEmptyTrash || IsBusy) return;
        RequestConfirm(
            title: "清空回收站",
            message: "确定要永久清空回收站中的全部记录吗？此操作不可撤销，清空后所有记录均无法恢复。",
            onConfirm: async _ => await ExecuteEmptyTrashAsync(CancellationToken.None),
            confirmLabel: "确认清空",
            expectedInput: "1",
            inputPrompt: "请输入 1 以确认清空回收站：",
            inputWatermark: "输入 1 确认");
    }

    private async Task ExecuteEmptyTrashAsync(CancellationToken ct)
    {
        if (IsBusy || !IsConnected) return;
        IsBusy = true;
        TrashError = string.Empty;
        try
        {
            await _historyRepository.EmptyTrashAsync(ct);
            InvalidateHistoryState(_trashState);
            TrashItems.Clear();
            TrashDayGroups.Clear();
            TrashRows.Clear();
            TrashStickyDayGroup = null;
            IsTrashStickyHeaderVisible = false;
            _trashState.SelectedDays.Clear();
            TrashSelectedCount = 0;
            TrashTotalCount = 0;
            TrashHasMore = false;
            IsTrashBatchMode = false;
            if (IsTrashTabVisible) await LoadTrashAsync(reset: true, ct);
            ShowToast("已清空回收站。");
        }
        catch (Exception ex)
        {
            TrashError = $"清空回收站失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanEmptyTrash));
        }
    }

    private void ConfirmPermanentDeletion(IReadOnlyList<VisitItemViewModel> items)
    {
        if (items.Count == 0 || IsBusy) return;
        RequestConfirm("永久删除", $"确定永久删除选中的 {items.Count} 条记录吗？删除后无法恢复。",
            async _ => await UpdateTrashAsync(items, permanent: true, CancellationToken.None), "永久删除");
    }

    private async Task UpdateTrashAsync(IReadOnlyList<VisitItemViewModel> items, bool permanent, CancellationToken ct)
    {
        if (items.Count == 0 || IsBusy || !IsTrashTabVisible) return;
        IsBusy = true;
        TrashError = string.Empty;
        try
        {
            var ids = items.Select(x => x.Id).ToArray();
            if (permanent) await _historyRepository.DeletePermanentlyAsync(ids, ct);
            else { await _historyRepository.RestoreAsync(ids, ct); InvalidateHistoryState(_historyState); }
            InvalidateHistoryState(_trashState);
            if (IsTrashTabVisible) await LoadTrashAsync(reset: true, ct);
        }
        catch (Exception ex) { TrashError = $"{(permanent ? "永久删除" : "恢复")}失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }


}
