using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.App.ViewModels;

public partial class MainWindowViewModel
{
    private bool _suppressTrashSelectionUpdates;
    public ObservableCollection<VisitItemViewModel> TrashItems => _trashState.Items;
    public ObservableCollection<HistoryDayGroupViewModel> TrashDayGroups => _trashState.Groups;
    public IReadOnlyList<string> TrashBrowserOptions { get; } = ["全部", "chrome", "edge", "brave", "firefox", "safari"];

    [ObservableProperty] private string _trashSearchQuery = string.Empty;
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

    public bool ShowTrashEmpty => _trashState.Loaded && !IsTrashLoading && TrashItems.Count == 0 && !HasTrashError;
    public bool ShowLoadMoreTrashButton => TrashHasMore && !IsTrashLoadingMore && !IsTrashLoading;
    public bool CanEmptyTrash => IsConnected && !IsTrashLoading && (TrashTotalCount > 0 || TrashItems.Count > 0);
    public bool HasTrashVisitedFilter => TrashVisitedStartDate.HasValue || TrashVisitedEndDate.HasValue || TrashVisitedStartHour != "00" || TrashVisitedStartMinute != "00" || TrashVisitedEndHour != "23" || TrashVisitedEndMinute != "59";
    public bool HasTrashSelection => TrashSelectedCount > 0;
    public string TrashSelectedLabel => $"已选择 {TrashSelectedCount} 项";
    public string TrashBatchModeLabel => IsTrashBatchMode ? "退出批量" : "批量操作";
    public string TrashCountLabel => TrashTotalCount > TrashItems.Count ? $"共 {TrashTotalCount:N0} 条记录（已加载 {TrashItems.Count:N0}）" : $"共 {TrashTotalCount:N0} 条记录";

    partial void OnIsTrashLoadingChanged(bool value) { OnPropertyChanged(nameof(ShowTrashEmpty)); OnPropertyChanged(nameof(ShowLoadMoreTrashButton)); OnPropertyChanged(nameof(CanEmptyTrash)); }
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
    private Task LoadMoreTrashAsync(CancellationToken ct) => LoadTrashAsync(reset: false, ct);

    private void OnTrashDaySelectionChanged(HistoryDayGroupViewModel group, bool selected)
    {
        if (selected) _trashState.SelectedDays.Add(group.LocalDate);
        else _trashState.SelectedDays.Remove(group.LocalDate);
        _suppressTrashSelectionUpdates = true;
        try { foreach (var item in group.Items) item.IsSelected = selected; }
        finally { _suppressTrashSelectionUpdates = false; }
        TrashSelectedCount = TrashItems.Count(x => x.IsSelected);
    }

    private void RebuildTrashGroups()
    {
        TrashDayGroups.Clear();
        var rowNumber = 1;
        foreach (var group in TrashItems.GroupBy(x => x.LocalDate))
        {
            foreach (var item in group) item.RowNumber = rowNumber++;
            _trashState.DailyCounts.TryGetValue(group.Key, out var total);
            TrashDayGroups.Add(new HistoryDayGroupViewModel(group.Key, group.First().DateGroupKey, group,
                total > 0 ? total : null, _trashState.SelectedDays.Contains(group.Key), OnTrashDaySelectionChanged));
        }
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
        if (reset) { TrashScrollToTopRequested?.Invoke(); state.Searching = true; state.Dirty = true; IsTrashLoadingMore = false; IsTrashLoading = true; TrashError = string.Empty; }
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
                item.PropertyChanged += (_, args) => { if (!_suppressTrashSelectionUpdates && args.PropertyName == nameof(VisitItemViewModel.IsSelected)) TrashSelectedCount = TrashItems.Count(x => x.IsSelected); };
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
            if (reset) RebuildTrashGroups();
            else
            {
                var nextRowNumber = Math.Max(1, TrashItems.Count - added.Count + 1);
                foreach (var item in added) item.RowNumber = nextRowNumber++;
                foreach (var chunk in added.Chunk(20))
                {
                    if (generation != Interlocked.Read(ref state.Generation)) return;
                    foreach (var group in chunk.GroupBy(x => x.LocalDate))
                    {
                        var existing = TrashDayGroups.FirstOrDefault(x => x.LocalDate == group.Key);
                        long? total = state.DailyCounts.TryGetValue(group.Key, out var count) ? count : null;
                        if (existing is not null) existing.AppendItems(group, total);
                        else TrashDayGroups.Add(new HistoryDayGroupViewModel(group.Key, group.First().DateGroupKey, group, total,
                            state.SelectedDays.Contains(group.Key), OnTrashDaySelectionChanged));
                    }
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
                OnPropertyChanged(nameof(ShowTrashEmpty));
                OnPropertyChanged(nameof(TrashCountLabel));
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
