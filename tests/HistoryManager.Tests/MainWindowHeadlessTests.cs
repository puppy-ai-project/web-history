using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using HistoryManager.App;
using HistoryManager.App.Controls;
using HistoryManager.App.ViewModels;
using HistoryManager.App.Views;
using HistoryManager.Core.Models;
using HistoryManager.Core.Interfaces;
using HistoryManager.Platform;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(HistoryManager.Tests.TestAppBuilder))]

namespace HistoryManager.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class MainWindowHeadlessTests
{
    [AvaloniaFact]
    public async Task LoadingMoreAppendsToExistingGroupsInHistoryAndTrash()
    {
        var history = new TestHistory();
        history.QueryOverride = query => Task.FromResult(query.Cursor is null
            ? new PagedResult<Visit>([MakeVisit(query.Trash ? "t1" : "h1", query.Trash)], new HistoryCursor(1, "1"), true)
            : new PagedResult<Visit>([MakeVisit(query.Trash ? "t2" : "h2", query.Trash)], null, false));
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        var originalGroup = Assert.Single(vm.HistoryDayGroups);
        var firstItem = Assert.Single(originalGroup.Items);
        await vm.TryLoadMoreHistoryAsync();
        Assert.Same(originalGroup, Assert.Single(vm.HistoryDayGroups));
        Assert.Equal(2, originalGroup.Items.Count);
        Assert.Equal(new Thickness(0, 0, 0, 1), firstItem.RowBorderThickness);
        Assert.Equal(new Thickness(0), originalGroup.Items[^1].RowBorderThickness);
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        var trashGroup = Assert.Single(vm.TrashDayGroups);
        await vm.LoadMoreTrashCommand.ExecuteAsync(null);
        Assert.Same(trashGroup, Assert.Single(vm.TrashDayGroups));
        Assert.Equal(2, trashGroup.Items.Count);
    }

    [AvaloniaFact]
    public void HistoryAndTrashHaveIndependentPageControls()
    {
        var vm = CreateTestViewModel(PlatformKind.MacOS);
        var window = new MainWindow(vm);
        window.Show();
        window.UpdateLayout();
        var history = window.FindControl<Grid>("HistoryListPage")!;
        var trash = window.FindControl<Grid>("TrashListPage")!;
        var historyScroll = history.GetVisualDescendants().OfType<ScrollViewer>().First(x => x.Name == "HistoryScrollViewer");
        vm.SelectedNavIndex = 5;
        window.UpdateLayout();
        var trashScroll = trash.GetVisualDescendants().OfType<ScrollViewer>().First(x => x.Name == "TrashScrollViewer");
        Assert.NotSame(historyScroll, trashScroll);
        window.Close();
    }

    [AvaloniaFact]
    public void ListLoadingSkeletonsAndLoadMorePillsBindToLoadingStates()
    {
        var vm = CreateTestViewModel(PlatformKind.MacOS);
        var window = new MainWindow(vm);
        window.Show();
        window.UpdateLayout();

        var historySkeleton = window.FindControl<ListLoadingSkeleton>("HistoryLoadingSkeleton");
        var historyMore = window.FindControl<LoadingMorePill>("HistoryLoadingMorePill");
        var trashSkeleton = window.FindControl<ListLoadingSkeleton>("TrashLoadingSkeleton");
        var trashMore = window.FindControl<LoadingMorePill>("TrashLoadingMorePill");
        var favoritesSkeleton = window.FindControl<ListLoadingSkeleton>("FavoritesLoadingSkeleton");
        var favoritesMore = window.FindControl<LoadingMorePill>("FavoritesLoadingMorePill");

        Assert.NotNull(historySkeleton);
        Assert.NotNull(historyMore);
        Assert.NotNull(trashSkeleton);
        Assert.NotNull(trashMore);
        Assert.NotNull(favoritesSkeleton);
        Assert.NotNull(favoritesMore);

        // 历史记录加载态与加载更多状态切换
        vm.IsSearching = true;
        window.UpdateLayout();
        Assert.True(historySkeleton!.IsVisible);
        Assert.False(historyMore!.IsVisible);

        vm.IsSearching = false;
        vm.IsLoadingMore = true;
        window.UpdateLayout();
        Assert.True(historyMore.IsVisible);

        vm.IsLoadingMore = false;
        window.UpdateLayout();
        Assert.False(historyMore.IsVisible);

        // 回收站加载与加载更多状态切换
        vm.IsTrashLoading = true;
        vm.TrashHasMore = true;
        window.UpdateLayout();
        Assert.True(trashSkeleton!.IsVisible);
        Assert.False(vm.ShowLoadMoreTrashButton);

        vm.IsTrashLoading = false;
        vm.IsTrashLoadingMore = true;
        window.UpdateLayout();
        Assert.False(trashSkeleton.IsVisible);
        Assert.True(trashMore!.IsVisible);
        Assert.False(vm.ShowLoadMoreTrashButton);

        vm.IsTrashLoadingMore = false;
        window.UpdateLayout();
        Assert.False(trashMore.IsVisible);
        Assert.True(vm.ShowLoadMoreTrashButton);

        // 收藏列表首次加载态显示骨架屏（不显示时间列）
        Assert.False(favoritesSkeleton!.ShowTimeColumn);
        vm.IsLoadingFavorites = true;
        window.UpdateLayout();
        Assert.True(vm.IsFavoritesInitialLoading);
        Assert.True(favoritesSkeleton.IsVisible);
        Assert.False(vm.ShowFavoritesContent);

        vm.IsLoadingFavorites = false;
        window.UpdateLayout();
        Assert.False(favoritesSkeleton.IsVisible);

        window.Close();
    }

    [AvaloniaFact]
    public void ScrollToTopButtonsAttachToListsAndToggleShownClass()
    {
        var vm = CreateTestViewModel(PlatformKind.MacOS);
        var window = new MainWindow(vm);
        window.Show();
        window.UpdateLayout();

        var historyTop = window.FindControl<ScrollToTopButton>("HistoryScrollToTopButton");
        var trashTop = window.FindControl<ScrollToTopButton>("TrashScrollToTopButton");
        var favTop = window.FindControl<ScrollToTopButton>("FavoritesScrollToTopButton");

        Assert.NotNull(historyTop);
        Assert.NotNull(trashTop);
        Assert.NotNull(favTop);

        Assert.NotNull(historyTop!.TargetScrollViewer);
        Assert.NotNull(trashTop!.TargetScrollViewer);
        Assert.NotNull(favTop!.TargetScrollViewer);
        Assert.NotSame(historyTop.TargetScrollViewer, trashTop.TargetScrollViewer);
        Assert.NotSame(historyTop.TargetScrollViewer, favTop.TargetScrollViewer);

        var shell = historyTop.FindControl<Border>("ShellBorder");
        Assert.NotNull(shell);
        Assert.False(historyTop.IsShown);
        Assert.DoesNotContain("shown", shell!.Classes);
        Assert.False(shell.IsHitTestVisible);

        historyTop.IsShown = true;
        window.UpdateLayout();
        Assert.Contains("shown", shell.Classes);
        Assert.True(shell.IsHitTestVisible);

        historyTop.IsShown = false;
        window.UpdateLayout();
        Assert.DoesNotContain("shown", shell.Classes);
        Assert.False(shell.IsHitTestVisible);

        window.Close();
    }

    [AvaloniaFact]
    public async Task EmptyTrashRequiresTypingOneToConfirm()
    {
        var history = new TestHistory();
        var trashRecords = new List<Visit> { MakeVisit("t1", deleted: true) };
        history.QueryOverride = query => Task.FromResult(new PagedResult<Visit>(
            query.Trash ? trashRecords.ToList() : [],
            null,
            false,
            TotalCount: query.Trash ? trashRecords.Count : 0));
        history.OnEmptyTrash = () => trashRecords.Clear();

        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        await vm.SelectTrashTabCommand.ExecuteAsync(null);

        Assert.True(vm.CanEmptyTrash);
        vm.EmptyTrashCommand.Execute(null);
        Assert.True(vm.IsConfirmModalVisible);
        Assert.True(vm.ShowConfirmTextInput);
        Assert.False(vm.CanConfirmModalOk);
        Assert.False(vm.ConfirmModalOkCommand.CanExecute(null));

        // 输入非 1 不可确认
        vm.ConfirmModalInputText = "2";
        Assert.False(vm.CanConfirmModalOk);
        Assert.False(vm.ConfirmModalOkCommand.CanExecute(null));

        // 输入 1 允许确认并清空回收站
        vm.ConfirmModalInputText = "1";
        Assert.True(vm.CanConfirmModalOk);
        Assert.True(vm.ConfirmModalOkCommand.CanExecute(null));

        await vm.ConfirmModalOkCommand.ExecuteAsync(null);
        Assert.Equal(1, history.EmptyTrashCalls);
        Assert.False(vm.IsConfirmModalVisible);
        Assert.Empty(vm.TrashItems);
        Assert.False(vm.CanEmptyTrash);
    }

    [AvaloniaFact]
    public async Task ReturningToHistoryAfterVisitingAnotherPageNeverShowsTrashItems()
    {
        var history = new TestHistory();
        history.QueryOverride = query => Task.FromResult(new PagedResult<Visit>([MakeVisit(query.Trash ? "trash" : "history", query.Trash)], null, false));
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        Assert.Equal("trash", Assert.Single(vm.TrashItems).Id);
        var queries = history.Queries;
        await vm.SelectFavoritesTabCommand.ExecuteAsync(null);
        await vm.SelectHistoryTabCommand.ExecuteAsync(null);
        Assert.Equal("history", Assert.Single(vm.HistoryItems).Id);
        Assert.Equal(queries, history.Queries);
    }

    [AvaloniaFact]
    public async Task HistoryAndTrashKeepIndependentResultsAndFiltersWithoutReloading()
    {
        var history = new TestHistory();
        history.QueryOverride = query => Task.FromResult(new PagedResult<Visit>([MakeVisit(query.Trash ? "trash" : "history", query.Trash)], null, false));
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        vm.SearchQuery = "history filter";
        vm.ExecuteSearchCommand.Execute(null);
        var historyItems = vm.HistoryItems;
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        Assert.NotSame(historyItems, vm.TrashItems);
        Assert.Equal("", vm.TrashSearchQuery);
        vm.TrashSearchQuery = "trash filter";
        await vm.SearchTrashCommand.ExecuteAsync(null);
        var trashItems = vm.TrashItems;
        var count = history.Queries;
        await vm.SelectHistoryTabCommand.ExecuteAsync(null);
        Assert.Same(historyItems, vm.HistoryItems);
        Assert.Equal("history filter", vm.SearchQuery);
        Assert.Equal("history", Assert.Single(vm.HistoryItems).Id);
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        Assert.Same(trashItems, vm.TrashItems);
        Assert.Equal("trash filter", vm.TrashSearchQuery);
        Assert.Equal("trash", Assert.Single(vm.TrashItems).Id);
        Assert.Equal(count, history.Queries);
    }

    [AvaloniaFact]
    public async Task LateTrashQueryCannotReplaceHistoryAfterSwitchingPages()
    {
        var history = new TestHistory();
        var trashStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trashResult = new TaskCompletionSource<PagedResult<Visit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        history.QueryOverride = query =>
        {
            if (!query.Trash) return Task.FromResult(new PagedResult<Visit>([MakeVisit("history", false)], null, false));
            trashStarted.TrySetResult();
            return trashResult.Task;
        };
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        var trashLoad = vm.SelectTrashTabCommand.ExecuteAsync(null);
        await trashStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.SelectHistoryTabCommand.ExecuteAsync(null);
        trashResult.TrySetResult(new PagedResult<Visit>([MakeVisit("trash", true)], null, false));
        await trashLoad;
        Assert.True(vm.IsHistoryTabVisible);
        Assert.Equal("history", Assert.Single(vm.HistoryItems).Id);
        var queries = history.Queries;
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        Assert.Equal("trash", Assert.Single(vm.TrashItems).Id);
        Assert.Equal(queries, history.Queries);
    }

    [AvaloniaFact]
    public async Task RestoringFromTrashInvalidatesHistoryButOrdinaryNavigationDoesNot()
    {
        var history = new TestHistory();
        history.QueryOverride = query => Task.FromResult(new PagedResult<Visit>([MakeVisit(query.Trash ? "trash" : "history", query.Trash)], null, false));
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        vm.RestoreTrashItemCommand.Execute(Assert.Single(vm.TrashItems));
        await vm.ConfirmModalOkCommand.ExecuteAsync(null);
        var before = history.Queries;
        await vm.SelectHistoryTabCommand.ExecuteAsync(null);
        Assert.Equal(before + 1, history.Queries);
        Assert.False(history.LastQuery!.Trash);
        before = history.Queries;
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        await vm.SelectHistoryTabCommand.ExecuteAsync(null);
        Assert.Equal(before, history.Queries);
    }

    private static Visit MakeVisit(string id, bool deleted) => new(id, "d", "chrome", "p", "g", 1, "1", 1, "https://example.com", id, "example.com", null, VisitSourceType.Local, 1, deleted ? 2 : null);

    [AvaloniaFact]
    public async Task EmptyListShowsLoadingOnFirstQueryAndUsesCacheWhenReturningFromTrash()
    {
        var history = new TestHistory();
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        Assert.True(vm.IsHistoryLoading);
        Assert.False(vm.ShowHistoryEmpty);
        await vm.LoadSavedConnectionAsync();
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        history.QueryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        history.QueryRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = vm.TestAndInitializeCommand.ExecuteAsync(null);
        await history.QueryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsHistoryLoading);
        Assert.False(vm.ShowHistoryEmpty);
        history.QueryRelease.TrySetResult();
        await connecting;
        Assert.True(vm.ShowHistoryEmpty);
        history.QueryRelease = null;
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        var queries = history.Queries;
        await vm.SelectHistoryTabCommand.ExecuteAsync(null);
        Assert.Equal(queries, history.Queries);
        Assert.False(vm.IsHistoryLoading);
        Assert.True(vm.ShowHistoryEmpty);
    }

    [AvaloniaFact]
    public async Task TrashRestoreRequiresConfirmationAndDisplaysDeletionTime()
    {
        var history = new TestHistory();
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        var visit = new Visit("v", "d", "chrome", "p", "g", 1, "1", 1, "https://example.com", "Example", "example.com", null, VisitSourceType.Local, 1, 2_000_000);
        var item = new VisitItemViewModel(visit, "test");
        Assert.True(item.HasDeletedTime);
        Assert.Equal(HistoryManager.Core.Rules.TimestampConverter.ToLocalDateTimeOffset(visit.DeletedAtUtcUs!.Value).ToString("yyyy-MM-dd HH:mm:ss"), item.DeletedTimeLabel);
        vm.RestoreTrashItemCommand.Execute(item);
        Assert.True(vm.IsConfirmModalVisible);
        Assert.Equal(0, history.Restores);
        await vm.ConfirmModalOkCommand.ExecuteAsync(null);
        Assert.Equal(1, history.Restores);
        item.IsSelected = true;
        vm.TrashItems.Add(item);
        vm.RestoreSelectedTrashCommand.Execute(null);
        Assert.True(vm.IsConfirmModalVisible);
        Assert.Equal(1, history.Restores);
        vm.CancelConfirmModalCommand.Execute(null);
        Assert.Equal(1, history.Restores);
    }

    [AvaloniaFact]
    public async Task TrashNavigationLoadsDeletedRecordsAndHistoryNavigationRestoresNormalQuery()
    {
        var history = new TestHistory();
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(), historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        await vm.SelectTrashTabCommand.ExecuteAsync(null);
        Assert.True(vm.IsTrashTabVisible);
        Assert.True(history.LastQuery!.Trash);
        vm.DeletedStartDate = new DateTime(2026, 12, 1);
        vm.DeletedEndDate = new DateTime(2026, 12, 3);
        await vm.SearchTrashCommand.ExecuteAsync(null);
        Assert.NotNull(history.LastQuery!.DeletedFromUtcUs);
        Assert.NotNull(history.LastQuery!.DeletedBeforeUtcUs);
        var queries = history.Queries;
        await vm.SelectHistoryTabCommand.ExecuteAsync(null);
        Assert.True(vm.IsHistoryTabVisible);
        Assert.Equal(queries, history.Queries);
    }

    [AvaloniaFact]
    public async Task SuccessfulConnectionReloadsDevicesHistoryAndFavoritesWhileBusy()
    {
        var devices = new TestDevices();
        var history = new TestHistory();
        var favorites = new TestFavorites();
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: devices, historyOverride: history, favoriteOverride: favorites, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        vm.IsStorageSetupModalVisible = true;

        await vm.TestAndInitializeCommand.ExecuteAsync(null);

        Assert.True(vm.IsConnected);
        Assert.Single(vm.Devices);
        Assert.True(history.Queries > 0);
        Assert.Equal(0, favorites.GroupQueries);
        Assert.Equal(0, favorites.FavoriteQueries);

        await vm.SelectFavoritesTabCommand.ExecuteAsync(null);
        Assert.Equal(1, favorites.GroupQueries);
        Assert.Equal(1, favorites.FavoriteQueries);

        vm.SelectHistoryTabCommand.Execute(null);
        await vm.SelectFavoritesTabCommand.ExecuteAsync(null);
        Assert.Equal(1, favorites.FavoriteQueries);

        var priorQueries = history.Queries;
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        Assert.True(history.Queries > priorQueries);
        Assert.True(favorites.FavoriteQueries > 1);
    }

    [AvaloniaFact]
    public async Task AgentMigrationProgressAppearsInHistoryWindow()
    {
        var host = $"migration-{Guid.NewGuid():N}.example.com";
        var vm = CreateTestViewModel(PlatformKind.MacOS, historyOverride: new TestHistory(),
            providerOverride: new TestProvider());
        vm.TursoUrl = "https://" + host;
        vm.TursoToken = "test";
        await vm.SaveConnectionCommand.ExecuteAsync(null);
        var agent = new TestHistory { MigrationGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var owner = HistoryManager.Infrastructure.Sync.HistorySchemaStartup.InitializeAsync(
            agent, "turso:" + host, CancellationToken.None);
        var window = new MainWindow(vm);
        try
        {
            window.Show();
            var bar = window.FindControl<ProgressBar>("MigrationProgressBar")!;
            for (var n = 0; n < 60 && !bar.IsEffectivelyVisible; n++) await Task.Delay(50);
            window.UpdateLayout();
            Assert.True(bar.IsEffectivelyVisible);
            Assert.True(bar.Bounds.Width > 0);
            Assert.Equal(40, bar.Value);
            Assert.Contains("40%", vm.HistoryLoadingText);
            agent.MigrationGate.SetResult();
            await owner;
            for (var n = 0; n < 60 && bar.IsEffectivelyVisible; n++) await Task.Delay(50);
            Assert.False(bar.IsEffectivelyVisible);
        }
        finally
        {
            agent.MigrationGate.TrySetResult();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task StartupOverlapsRegistrationAndHistoryAndShowsResultsBeforeFavorites()
    {
        var devices = new TestDevices { RegistrationGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var history = new TestHistory
        {
            QueryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            QueryOverride = _ => Task.FromResult(new PagedResult<Visit>([MakeVisit("early", false)], null, false))
        };
        var favorites = new TestFavorites { GroupsGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: devices, historyOverride: history,
            favoriteOverride: favorites, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.SaveConnectionCommand.ExecuteAsync(null);
        var startup = vm.LoadSavedConnectionAsync();
        try
        {
            await history.QueryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(vm.IsHistoryLoading);
            var early = Assert.Single(vm.HistoryItems);
            Assert.Equal("加载中…", early.DeviceName);
            devices.RegistrationGate.SetResult();
            await startup.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(vm.IsHistoryLoading);
            Assert.Same(early, Assert.Single(vm.HistoryItems));
            Assert.Equal("d", early.DeviceName);
            Assert.Single(vm.Devices);
            Assert.Equal(1, history.Queries);
            Assert.Equal(0, favorites.GroupQueries);
            Assert.Equal(0, favorites.FavoriteQueries);
        }
        finally
        {
            devices.RegistrationGate.TrySetResult();
            favorites.GroupsGate.TrySetResult();
            await startup;
        }
    }

    [AvaloniaFact]
    public async Task HistoryStartsWithThirtyThenPagesByOneHundredWithoutGaps()
    {
        var visits = Enumerable.Range(1, 205).Select(i => MakeVisit(i.ToString(), false)).ToArray();
        var requests = new List<(int Offset, int Limit)>();
        var history = new TestHistory
        {
            QueryOverride = query =>
            {
                var start = query.Cursor is null ? 0 : int.Parse(query.Cursor.Id);
                requests.Add((start, query.Limit));
                var rows = visits.Skip(start).Take(query.Limit).ToArray();
                var more = start + rows.Length < visits.Length;
                return Task.FromResult(new PagedResult<Visit>(rows,
                    more ? new HistoryCursor(1, rows[^1].Id) : null, more));
            }
        };
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(),
            historyOverride: history, providerOverride: new TestProvider());
        vm.TursoUrl = "https://example.com";
        vm.TursoToken = "token";
        await vm.TestAndInitializeCommand.ExecuteAsync(null);
        Assert.Equal(30, vm.HistoryItems.Count);
        await vm.TryLoadMoreHistoryAsync();
        Assert.Equal(130, vm.HistoryItems.Count);
        await vm.TryLoadMoreHistoryAsync();
        Assert.False(vm.HasMoreHistory);
        Assert.Equal(visits.Select(v => v.Id), vm.HistoryItems.Select(v => v.Id));
        Assert.Equal(new[] { (0, 30), (30, 100), (130, 100) }, requests);
    }

    [AvaloniaFact]
    public async Task HistoryRecyclesRowsAcrossDaysAndPreservesSelectionAndExpansion()
    {
        var visits = Enumerable.Range(1, 300).Select(i => MakeVisit(i.ToString(), false) with
            { VisitedAtUtcUs = i <= 150 ? 86400000000L : 1L }).ToArray();
        var history = new TestHistory { QueryOverride = _ => Task.FromResult(new PagedResult<Visit>(visits, null, false)) };
        var vm = CreateTestViewModel(PlatformKind.MacOS, deviceOverride: new TestDevices(),
            historyOverride: history, providerOverride: new TestProvider());
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            vm.TursoUrl = "https://example.com";
            vm.TursoToken = "token";
            await vm.TestAndInitializeCommand.ExecuteAsync(null);
            window.UpdateLayout();
            var list = window.FindControl<ListBox>("HistoryList")!;
            var scroll = window.FindControl<ScrollToTopButton>("HistoryScrollToTopButton")!.TargetScrollViewer!;
            Assert.IsType<VirtualizingStackPanel>(list.ItemsPanelRoot);
            Assert.Equal(303, list.ItemCount);
            var initial = list.GetRealizedContainers().ToArray();
            Assert.InRange(initial.Length, 2, 30);
            Assert.Same(vm.HistoryDayGroups[0], initial[0].DataContext);
            var first = vm.HistoryItems[0];
            var collapsedHeight = list.ContainerFromIndex(1)!.Bounds.Height;
            first.IsExpanded = true;
            vm.IsBatchMode = true;
            vm.HistoryDayGroups[0].IsDaySelected = true;
            window.UpdateLayout();
            Assert.Equal(150, vm.SelectedVisitCount);
            Assert.Equal(collapsedHeight, list.ContainerFromIndex(1)!.Bounds.Height);
            Assert.IsType<HistoryDetailRow>(list.ContainerFromIndex(2)!.DataContext);
            Assert.True(list.ContainerFromIndex(2)!.Bounds.Height > 0);
            list.ScrollIntoView(list.ItemCount - 1);
            window.UpdateLayout();
            var last = list.GetRealizedContainers().ToArray();
            Assert.InRange(last.Length, 2, 30);
            Assert.DoesNotContain(last, c => ReferenceEquals(c.DataContext, first));
            Assert.Contains(last, c => c.DataContext is HistoryFooterRow { HasMore: false });
            Assert.True(scroll.Offset.Y > 0);
            Assert.Same(vm.HistoryDayGroups[1], vm.StickyDayGroup);
            Assert.False(vm.IsStickyDaySelected);
            Assert.False(vm.HistoryItems[^1].IsExpanded);
            list.ScrollIntoView(0);
            window.UpdateLayout();
            Assert.Same(first, list.ContainerFromIndex(1)!.DataContext);
            Assert.True(first.IsExpanded);
            Assert.IsType<HistoryDetailRow>(list.ContainerFromIndex(2)!.DataContext);
            Assert.True(list.ContainerFromIndex(2)!.Bounds.Height > 0);
            Assert.True(first.IsSelected);
            Assert.False(vm.IsStickyHeaderVisible);
            Assert.NotEmpty(initial.Intersect(list.GetRealizedContainers()));
        }
        finally { window.Close(); }
    }

    private sealed class TestProvider : ICloudStorageProvider
    {
        public string ProviderId => "test";
        public string DisplayName => "test";
        public string NormalizeEndpoint(string rawEndpoint) => rawEndpoint;
        public Task TestConnectionAsync(CloudConnectionProfile profile, CancellationToken ct = default) => Task.CompletedTask;
        public Task InitializeSchemaAsync(CloudConnectionProfile profile, CancellationToken ct = default) => Task.CompletedTask;
    }
    private sealed class TestDevices : IDeviceRepository
    {
        private Device? _device;
        public Task<Device?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult(_device);
        public Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Device>>(_device is null ? [] : [_device]);
        public TaskCompletionSource? RegistrationGate;
        public async Task UpsertAsync(Device device, CancellationToken ct = default)
        {
            if (RegistrationGate != null) await RegistrationGate.Task.WaitAsync(ct);
            _device = device;
        }
        public Task RenameAsync(string id, string name, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetDisabledAsync(string id, long? time, long updated, CancellationToken ct = default) => throw new NotSupportedException();
        public Task TouchLastSeenAsync(string id, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteDisabledEmptyDeviceAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class TestHistory : IHistoryRepository
    {
        public int Queries;
        public int Restores;
        public int EmptyTrashCalls;
        public Action? OnEmptyTrash;
        public HistoryQuery? LastQuery;
        public TaskCompletionSource? QueryStarted;
        public TaskCompletionSource? QueryRelease;
        public Func<HistoryQuery, Task<PagedResult<Visit>>>? QueryOverride;
        public TaskCompletionSource? MigrationGate;
        public Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null)
        {
            if (MigrationGate == null) return Task.CompletedTask;
            migrationProgress?.Invoke(400, 1000);
            return MigrationGate.Task.WaitAsync(ct);
        }
        public async Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default) { Queries++; LastQuery = query; QueryStarted?.TrySetResult(); if (QueryRelease is not null) await QueryRelease.Task.WaitAsync(ct); return QueryOverride is null ? new PagedResult<Visit>([], null, false) : await QueryOverride(query); }
        public Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task CommitCollectorBatchAsync(string id, string browser, string profile, CollectorProfileState state, IReadOnlyList<Visit> visits, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> SoftDeleteAsync(IReadOnlyList<string> ids, long time, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> RestoreAsync(IReadOnlyList<string> ids, CancellationToken ct = default) { Restores++; return Task.FromResult(ids.Count); }
        public Task<int> DeletePermanentlyAsync(IReadOnlyList<string> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> EmptyTrashAsync(CancellationToken ct = default) { EmptyTrashCalls++; OnEmptyTrash?.Invoke(); return Task.FromResult(1); }
    }
    private sealed class TestFavorites : IFavoriteRepository
    {
        public int GroupQueries;
        public int FavoriteQueries;
        public TaskCompletionSource? GroupsGate;
        public TaskCompletionSource GroupsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<FavoriteGroup>> ListGroupsAsync(CancellationToken ct = default)
        {
            GroupQueries++;
            GroupsStarted.TrySetResult();
            if (GroupsGate != null) await GroupsGate.Task.WaitAsync(ct);
            return [];
        }
        public Task<PagedResult<FavoriteItem>> QueryFavoritesAsync(FavoriteQuery query, CancellationToken ct = default) { FavoriteQueries++; return Task.FromResult(new PagedResult<FavoriteItem>([], null, false)); }
        public Task<FavoriteGroup> CreateGroupAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameGroupAsync(string id, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteGroupAsync(string id, bool deleteFavorites, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FavoriteItem> UpsertFavoriteAsync(FavoriteItem item, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteFavoriteAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, FavoriteItem>> GetByVisitIdsAsync(IReadOnlyList<string> ids, CancellationToken ct = default) => throw new NotSupportedException();
    }
    [AvaloniaFact]
    public void MainWindow_MacUsesNativeFrameWithCustomControlsOnLeft()
    {
        var vm = CreateTestViewModel(PlatformKind.MacOS);
        var window = new MainWindow(vm);
        window.Show();

        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(SystemDecorations.Full, window.SystemDecorations);
            Assert.True(window.ExtendClientAreaToDecorationsHint);
            Assert.Equal(Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome, window.ExtendClientAreaChromeHints);
            Assert.Equal(0, window.ExtendClientAreaTitleBarHeightHint);
        }

        var leftControls = window.FindControl<StackPanel>("LeftWindowControls");
        var rightControls = window.FindControl<StackPanel>("RightWindowControls");
        var closeBtn = window.FindControl<Button>("MacCloseButton");

        Assert.NotNull(leftControls);
        Assert.NotNull(rightControls);
        Assert.NotNull(closeBtn);
        Assert.True(leftControls.IsVisible);
        Assert.False(rightControls.IsVisible);
        Assert.Equal("关闭窗口", AutomationProperties.GetName(closeBtn));

        window.Close();
    }

    [AvaloniaFact]
    public void FullScreenChromeTracksWindowStateAndRestoresCustomFrame()
    {
        var vm = CreateTestViewModel(PlatformKind.MacOS);
        var window = new MainWindow(vm);
        window.Show();
        var frame = window.FindControl<Border>("WindowChromeBorder")!;
        var grips = window.FindControl<Grid>("ResizeGrips")!;
        var minimize = window.FindControl<Button>("MacMinimizeButton")!;
        window.WindowState = WindowState.FullScreen;
        Assert.Equal("退出全屏", vm.MaximizeButtonLabel);
        Assert.False(frame.IsVisible);
        Assert.False(grips.IsVisible);
        Assert.False(minimize.IsEnabled);
        Assert.Equal(new CornerRadius(0), frame.CornerRadius);
        window.WindowState = WindowState.Normal;
        Assert.True(frame.IsVisible);
        Assert.True(grips.IsVisible);
        Assert.True(minimize.IsEnabled);
        Assert.Equal(new CornerRadius(12), frame.CornerRadius);
        window.WindowState = WindowState.Maximized;
        Assert.Equal("进入全屏", vm.MaximizeButtonLabel);
        if (OperatingSystem.IsMacOS())
        {
            window.FindControl<Button>("MacMaximizeButton")!.Command!.Execute(null);
            Assert.Equal(WindowState.FullScreen, window.WindowState);
            window.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.F,
                KeyModifiers = KeyModifiers.Control | KeyModifiers.Meta
            });
            Assert.Equal(WindowState.Normal, window.WindowState);
        }
        window.Close();
    }

    [AvaloniaFact]
    public void DoubleClickingTitleBarZoomsAndRestoresWithoutFullScreen()
    {
        var window = new MainWindow(CreateTestViewModel(PlatformKind.MacOS));
        window.Show();
        try
        {
            window.UpdateLayout();
            var title = window.FindControl<Grid>("TitleBarHost")!;
            void DoubleClick()
            {
                var pointer = new Pointer(1, PointerType.Mouse, true);
                var press = new PointerPressedEventArgs(title, pointer, window, new Point(320, 20), 0,
                    new PointerPointProperties(), KeyModifiers.None, 2);
                title.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, press));
            }
            DoubleClick();
            Assert.Equal(WindowState.Maximized, window.WindowState);
            DoubleClick();
            Assert.Equal(WindowState.Normal, window.WindowState);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MainWindow_WindowsPlacesControlsOnRight()
    {
        var vm = CreateTestViewModel(PlatformKind.Windows);
        var window = new MainWindow(vm);
        window.Show();

        var leftControls = window.FindControl<StackPanel>("LeftWindowControls");
        var rightControls = window.FindControl<StackPanel>("RightWindowControls");

        Assert.NotNull(leftControls);
        Assert.NotNull(rightControls);
        Assert.Equal(SystemDecorations.None, window.SystemDecorations);
        Assert.False(window.ExtendClientAreaToDecorationsHint);
        Assert.False(leftControls.IsVisible);
        Assert.True(rightControls.IsVisible);
        vm.ToggleMaximizeCommand.Execute(null);
        Assert.Equal(WindowState.Maximized, window.WindowState);
        Assert.Equal("还原窗口", vm.MaximizeButtonLabel);
        vm.ToggleMaximizeCommand.Execute(null);
        Assert.Equal(WindowState.Normal, window.WindowState);

        window.Close();
    }

    [AvaloniaFact]
    public void PreferencesNavigationShowsOnlySelectedCategory()
    {
        var preferences = new PreferencesWindow();
        var general = preferences.FindControl<StackPanel>("GeneralPage")!;
        var collection = preferences.FindControl<StackPanel>("CollectionPage")!;
        var history = preferences.FindControl<StackPanel>("HistoryPage")!;
        var about = preferences.FindControl<StackPanel>("AboutPage")!;
        preferences.SelectCollectionTab();
        Assert.True(collection.IsVisible);
        Assert.False(general.IsVisible);
        Assert.False(history.IsVisible);
        Assert.False(about.IsVisible);
        preferences.SelectHistoryTab();
        Assert.True(history.IsVisible);
        Assert.False(collection.IsVisible);
        preferences.SelectAboutTab();
        Assert.True(about.IsVisible);
        Assert.False(history.IsVisible);
        preferences.SelectGeneralTab();
        Assert.True(general.IsVisible);
        Assert.False(about.IsVisible);
    }

    [AvaloniaFact]
    public async Task PermissionWarningRefreshesWithoutNavigating()
    {
        var discovery = new MutablePermissionDiscovery();
        var vm = CreateTestViewModel(PlatformKind.MacOS, discovery);
        var previousTab = vm.SelectedNavIndex;
        await vm.RefreshBrowserPermissionStateAsync();
        Assert.True(vm.ShowPermissionBanner);
        Assert.Contains("Chrome", vm.InaccessibleBrowsersSummary);
        Assert.Equal(previousTab, vm.SelectedNavIndex);
        discovery.Accessible = true;
        await vm.RefreshBrowserPermissionStateAsync();
        Assert.False(vm.ShowPermissionBanner);
    }

    [AvaloniaFact]
    public async Task FilterPanelExpandedStatesPersistAndRestoreOnStartup()
    {
        var settingsStore = new InMemorySettingsStore();
        var vm1 = CreateTestViewModel(PlatformKind.MacOS, settingsOverride: settingsStore);

        Assert.True(vm1.IsSearchPanelExpanded);
        Assert.True(vm1.IsFavFilterPanelExpanded);

        vm1.ToggleSearchPanelCommand.Execute(null);
        vm1.ToggleFavFilterPanelCommand.Execute(null);
        await vm1.PersistFilterPanelStatesAsync();

        var saved = await settingsStore.LoadAsync();
        Assert.False(saved.HistoryFilterExpanded);
        Assert.False(saved.FavoritesFilterExpanded);

        var vm2 = CreateTestViewModel(PlatformKind.MacOS, settingsOverride: settingsStore);
        await vm2.LoadSavedConnectionAsync();

        Assert.False(vm2.IsSearchPanelExpanded);
        Assert.False(vm2.IsFavFilterPanelExpanded);
    }

    [AvaloniaFact]
    public async Task LaunchAtLoginDefaultsToEnabledAndRespectsBuildMode()
    {
        var startup = new FakeStartupService { SystemEnabled = false };
        var vm = CreateTestViewModel(PlatformKind.MacOS, startupOverride: startup);

        Assert.True(vm.IsLaunchAtLoginEnabled);
        await vm.LoadSavedConnectionAsync();
        Assert.True(vm.IsLaunchAtLoginEnabled);

        if (vm.IsProductionBuild)
        {
            Assert.Equal(1, startup.CheckCount);
            Assert.True(Assert.Single(startup.SetEnabledCalls));
            Assert.True(startup.SystemEnabled);
        }
        else
        {
            // 开发版本不检测也不注册系统开机启动项
            Assert.Equal(0, startup.CheckCount);
            Assert.Empty(startup.SetEnabledCalls);
        }
    }

    [AvaloniaFact]
    public async Task SyncLaunchAtLoginOnStartupDetectsAndRegistersWhenMissing()
    {
        var startup = new FakeStartupService { SystemEnabled = false };
        var vm = CreateTestViewModel(PlatformKind.MacOS, startupOverride: startup);

        // 开启且系统未注册 -> 自动加入系统开机启动项
        await vm.SyncLaunchAtLoginOnStartupAsync(desiredLaunchAtLogin: true);
        Assert.Equal(1, startup.CheckCount);
        Assert.Equal([true], startup.SetEnabledCalls);
        Assert.True(startup.SystemEnabled);
        Assert.Equal(1, startup.EnsureAgentCalls);

        // 再次检测且系统已注册 -> 不重复写入
        await vm.SyncLaunchAtLoginOnStartupAsync(desiredLaunchAtLogin: true);
        Assert.Equal(2, startup.CheckCount);
        Assert.Single(startup.SetEnabledCalls);
        Assert.Equal(2, startup.EnsureAgentCalls);

        // 已关闭且系统仍注册 -> 同步移除
        await vm.SyncLaunchAtLoginOnStartupAsync(desiredLaunchAtLogin: false);
        Assert.Equal(3, startup.CheckCount);
        Assert.Equal([true, false], startup.SetEnabledCalls);
        Assert.False(startup.SystemEnabled);
    }

    [AvaloniaFact]
    public void BrowserIconLoadsAllEmbeddedOfficialIconsAndFallsBackForUnknown()
    {
        foreach (var browser in new[] { "chrome", "edge", "brave", "firefox", "safari", "Chrome", "SAFARI" })
        {
            var icon = BrowserIcon.GetEmbeddedIcon(browser);
            Assert.NotNull(icon);
        }

        Assert.Null(BrowserIcon.GetEmbeddedIcon("unknown-browser"));

        var control = new BrowserIcon { Browser = "chrome", IconSize = 14 };
        var window = new Window { Content = control };
        window.Show();
        window.UpdateLayout();

        var img = control.FindControl<Image>("IconImage")!;
        var fallback = control.FindControl<Border>("FallbackBadge")!;
        Assert.True(img.IsVisible);
        Assert.NotNull(img.Source);
        Assert.False(fallback.IsVisible);

        control.Browser = "custom-browser";
        window.UpdateLayout();
        Assert.False(img.IsVisible);
        Assert.True(fallback.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void DeviceTagComputesDeterministicColorAndCopyDomainWorks()
    {
        // 相同设备名始终计算同一色相，不同设备名可得到不同配色
        Assert.Equal(DeviceTag.ComputeHue("公司"), DeviceTag.ComputeHue(" 公司 "));
        Assert.NotEqual(DeviceTag.ComputeHue("公司"), DeviceTag.ComputeHue("家里1"));
        var distinctHues = new[] { "公司", "家里1", "家里", "MacBook Pro", "iMac" }
            .Select(DeviceTag.ComputeHue)
            .Distinct()
            .Count();
        Assert.Equal(5, distinctHues);

        var tag = new DeviceTag { DeviceName = "公司" };
        var window = new Window { Content = tag };
        window.Show();
        window.UpdateLayout();
        Assert.True(tag.IsVisible);
        Assert.Equal("公司", tag.FindControl<TextBlock>("TagText")!.Text);
        Assert.NotNull(tag.FindControl<Border>("TagBorder")!.Background);
        window.Close();

        var vm = CreateTestViewModel(PlatformKind.MacOS);
        string? copied = null;
        vm.CopyTextRequested += text => copied = text;
        vm.CopyDomainCommand.Execute("scp-admin.zhumanggroup.com");
        Assert.Equal("scp-admin.zhumanggroup.com", copied);

        // 验证 CopyIconButton 点击后切换为对勾反馈
        var copyBtn = new CopyIconButton
        {
            Command = vm.CopyDomainCommand,
            CommandParameter = "withqq.com",
            ToolTipText = "复制域名"
        };
        var copyWindow = new Window { Content = copyBtn };
        copyWindow.Show();
        copyWindow.UpdateLayout();
        Assert.False(copyBtn.IsCopied);
        Assert.True(copyBtn.FindControl<PathIcon>("CopyIcon")!.IsVisible);
        Assert.False(copyBtn.FindControl<PathIcon>("CheckIcon")!.IsVisible);

        copyBtn.TriggerCopy();
        copyWindow.UpdateLayout();
        Assert.Equal("withqq.com", copied);
        Assert.True(copyBtn.IsCopied);
        Assert.False(copyBtn.FindControl<PathIcon>("CopyIcon")!.IsVisible);
        Assert.True(copyBtn.FindControl<PathIcon>("CheckIcon")!.IsVisible);
        copyWindow.Close();
    }

    [AvaloniaFact]
    public void DomainFallbackBadgeComputesDeterministicColorFromFullDomain()
    {
        var hueGithub = App.Controls.DomainFallbackBadge.ComputeHue("github.com");
        var hueGithubUpper = App.Controls.DomainFallbackBadge.ComputeHue("  GITHUB.COM ");
        var hueGoogle = App.Controls.DomainFallbackBadge.ComputeHue("google.com");
        var hueGitlab = App.Controls.DomainFallbackBadge.ComputeHue("gitlab.com");

        Assert.Equal(hueGithub, hueGithubUpper);
        Assert.NotEqual(hueGithub, hueGoogle);
        Assert.NotEqual(hueGithub, hueGitlab);

        var badgeA = new App.Controls.DomainFallbackBadge { Domain = "github.com", Initial = "G" };
        var badgeB = new App.Controls.DomainFallbackBadge { Domain = "google.com", Initial = "G" };
        var host = new Window
        {
            Content = new StackPanel { Children = { badgeA, badgeB } }
        };
        host.Show();
        host.UpdateLayout();

        var bgA = Assert.IsType<Avalonia.Media.SolidColorBrush>(badgeA.FindControl<Border>("BadgeBorder")!.Background);
        var bgB = Assert.IsType<Avalonia.Media.SolidColorBrush>(badgeB.FindControl<Border>("BadgeBorder")!.Background);
        var fgA = Assert.IsType<Avalonia.Media.SolidColorBrush>(badgeA.FindControl<TextBlock>("InitialText")!.Foreground);
        var fgB = Assert.IsType<Avalonia.Media.SolidColorBrush>(badgeB.FindControl<TextBlock>("InitialText")!.Foreground);

        Assert.Equal("G", badgeA.FindControl<TextBlock>("InitialText")!.Text);
        Assert.NotEqual(bgA.Color, bgB.Color);
        Assert.NotEqual(fgA.Color, fgB.Color);
        host.Close();
    }

    [AvaloniaFact]
    public void FileUrlWithoutDomainHidesDomainAndSeparator()
    {
        var fileUrl = "file:///Users/ipuppy/dev/bkv2/doc/spec.md?shiming-session=abc";
        var fileVisit = new Visit(
            "v-file", "dev-1", "chrome", "Default", "gen-1", 1, "hash-1",
            1_765_785_600_000_000, fileUrl, "接口协议-V1.3.md",
            Core.Rules.QuerySanitizer.ExtractDomain(fileUrl), null,
            VisitSourceType.Local, 1_765_785_600_000_000, null);

        var fileVm = new VisitItemViewModel(fileVisit, "公司");
        Assert.False(fileVm.HasDomain);
        Assert.Equal(string.Empty, fileVm.Domain);
        Assert.Equal(fileVm.FullTimeLabel, fileVm.DomainTimeLabel);
        Assert.DoesNotContain("·", fileVm.DomainTimeLabel);

        var fileFav = new FavoriteItemViewModel(
            new FavoriteItem(
                Id: "fav-file",
                VisitId: "v-file",
                GroupId: "g-1",
                Url: fileUrl,
                Domain: Core.Rules.QuerySanitizer.ExtractDomain(fileUrl),
                CustomTitle: "接口协议",
                OriginalTitle: "接口协议",
                Browser: "chrome",
                ProfileId: "Default",
                DeviceId: "dev-1",
                VisitedAtUtcUs: 1_765_785_600_000_000,
                FavoritedAtUtcUs: 1_765_785_600_000_000,
                UpdatedAtUtcUs: 1_765_785_600_000_000),
            "默认分组",
            "公司");
        Assert.False(fileFav.HasDomain);
        Assert.StartsWith("收藏于 ", fileFav.DomainTimeLabel);
        Assert.DoesNotContain("·", fileFav.DomainTimeLabel);

        var webVisit = fileVisit with { Id = "v-web", Url = "https://withqq.com/", Domain = "withqq.com" };
        var webVm = new VisitItemViewModel(webVisit, "公司");
        Assert.True(webVm.HasDomain);
        Assert.StartsWith("withqq.com · ", webVm.DomainTimeLabel);
    }

    private sealed class MutablePermissionDiscovery : Core.Interfaces.IBrowserDiscovery
    {
        public bool Accessible;
        public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BrowserProfileInfo>>([new("chrome", "test", "test", "test", Accessible)]);
    }

    private static MainWindowViewModel CreateTestViewModel(PlatformKind platformKind, Core.Interfaces.IBrowserDiscovery? discoveryOverride = null,
        IDeviceRepository? deviceOverride = null, IHistoryRepository? historyOverride = null, IFavoriteRepository? favoriteOverride = null, ICloudStorageProvider? providerOverride = null,
        IConnectionSettingsStore? settingsOverride = null, IStartupService? startupOverride = null)
    {
        var platform = new DefaultWindowPlatform(platformKind);
        var turso = new Infrastructure.Turso.TursoPipelineClient(new HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Turso.TursoPipelineClient>.Instance);
        var registry = new Infrastructure.Turso.CloudProviderRegistry([providerOverride ?? new Infrastructure.Turso.TursoCloudStorageProvider(turso)]);
        var settings = settingsOverride ?? new InMemorySettingsStore();
        var creds = new InMemoryCredentialStore();
        var connProvider = new Infrastructure.Turso.SavedTursoConnectionProvider(settings, creds);
        var deviceRepo = deviceOverride ?? new Infrastructure.Turso.TursoDeviceRepository(turso, connProvider);
        var historyRepo = historyOverride ?? new Infrastructure.Turso.TursoHistoryRepository(turso, connProvider, deviceRepo);
        var identity = new Infrastructure.Settings.InstallationIdentityService(settings, deviceRepo, platform);
        var discovery = discoveryOverride ?? new Collectors.Chromium.ChromiumBrowserDiscovery([]);
        var queue = new Infrastructure.Queue.EncryptedSqlitePendingQueue(Path.Combine(Path.GetTempPath(), $"hm_ui_test_{Guid.NewGuid():N}.db"), creds);
        var orchestrator = new Infrastructure.Sync.HistorySyncOrchestrator(deviceRepo, historyRepo, queue, Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Sync.HistorySyncOrchestrator>.Instance);
        var exporter = new Infrastructure.Export.HistoryExporter(historyRepo);
        var launcher = new Platform.DefaultExternalLauncher();
        var bg = new App.Services.BackgroundCollectionService(discovery, identity, deviceRepo, orchestrator, Microsoft.Extensions.Logging.Abstractions.NullLogger<App.Services.BackgroundCollectionService>.Instance);
        return new MainWindowViewModel(platform, registry, settings, creds, deviceRepo, historyRepo, identity, discovery, queue, orchestrator, exporter, launcher, bg, startupService: startupOverride, favoriteRepository: favoriteOverride);
    }

    private sealed class FakeStartupService : IStartupService
    {
        public bool SystemEnabled;
        public int CheckCount;
        public int EnsureAgentCalls;
        public List<bool> SetEnabledCalls { get; } = [];
        public Task<bool> IsEnabledAsync(CancellationToken ct = default) { CheckCount++; return Task.FromResult(SystemEnabled); }
        public Task SetEnabledAsync(bool enabled, CancellationToken ct = default) { SetEnabledCalls.Add(enabled); SystemEnabled = enabled; return Task.CompletedTask; }
        public Task EnsureAgentRunningAsync(CancellationToken ct = default) { EnsureAgentCalls++; return Task.CompletedTask; }
    }

    private sealed class InMemorySettingsStore : Core.Interfaces.IConnectionSettingsStore
    {
        private Core.Interfaces.ConnectionSettings _settings = new(null);
        public Task<Core.Interfaces.ConnectionSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(_settings);
        public Task SaveAsync(Core.Interfaces.ConnectionSettings settings, CancellationToken ct = default) { _settings = settings; return Task.CompletedTask; }
    }

    private sealed class InMemoryCredentialStore : Core.Interfaces.ICredentialStore
    {
        private readonly Dictionary<string, string> _map = new();
        public Task SaveSecretAsync(string key, string secret, CancellationToken ct = default) { _map[key] = secret; return Task.CompletedTask; }
        public Task<string?> GetSecretAsync(string key, CancellationToken ct = default) => Task.FromResult(_map.TryGetValue(key, out var v) ? v : null);
        public Task DeleteSecretAsync(string key, CancellationToken ct = default) { _map.Remove(key); return Task.CompletedTask; }
    }
}
