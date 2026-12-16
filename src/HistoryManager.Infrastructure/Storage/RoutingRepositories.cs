using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using HistoryManager.Infrastructure.MySql;
using HistoryManager.Infrastructure.Turso;

namespace HistoryManager.Infrastructure.Storage;

/// <summary>
/// 按当前 settings.CloudProviderId 动态将仓储调用路由至 Turso 或 MySQL 实现，支持运行期热切换数据源。
/// </summary>
public sealed class RoutingDeviceRepository : IDeviceRepository
{
    private readonly IConnectionSettingsStore _settingsStore;
    private readonly TursoDeviceRepository _turso;
    private readonly MySqlDeviceRepository _mysql;

    public RoutingDeviceRepository(
        IConnectionSettingsStore settingsStore,
        TursoDeviceRepository turso,
        MySqlDeviceRepository mysql)
    {
        _settingsStore = settingsStore;
        _turso = turso;
        _mysql = mysql;
    }

    private async Task<IDeviceRepository> ResolveAsync(CancellationToken ct)
    {
        var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        return StorageTargetKey.NormalizeProviderId(settings.CloudProviderId) == StorageTargetKey.MySqlProviderId
            ? _mysql
            : _turso;
    }

    public async Task<Device?> GetAsync(string deviceId, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).GetAsync(deviceId, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).ListAsync(ct).ConfigureAwait(false);

    public async Task UpsertAsync(Device device, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).UpsertAsync(device, ct).ConfigureAwait(false);

    public async Task RenameAsync(string deviceId, string newName, long updatedAtUtcUs, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).RenameAsync(deviceId, newName, updatedAtUtcUs, ct).ConfigureAwait(false);

    public async Task SetDisabledAsync(string deviceId, long? disabledAtUtcUs, long updatedAtUtcUs, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).SetDisabledAsync(deviceId, disabledAtUtcUs, updatedAtUtcUs, ct).ConfigureAwait(false);

    public async Task TouchLastSeenAsync(string deviceId, long lastSeenAtUtcUs, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).TouchLastSeenAsync(deviceId, lastSeenAtUtcUs, ct).ConfigureAwait(false);

    public async Task<bool> DeleteDisabledEmptyDeviceAsync(string deviceId, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).DeleteDisabledEmptyDeviceAsync(deviceId, ct).ConfigureAwait(false);
}

public sealed class RoutingHistoryRepository : IHistoryRepository
{
    private readonly IConnectionSettingsStore _settingsStore;
    private readonly TursoHistoryRepository _turso;
    private readonly MySqlHistoryRepository _mysql;

    public RoutingHistoryRepository(
        IConnectionSettingsStore settingsStore,
        TursoHistoryRepository turso,
        MySqlHistoryRepository mysql)
    {
        _settingsStore = settingsStore;
        _turso = turso;
        _mysql = mysql;
    }

    private async Task<IHistoryRepository> ResolveAsync(CancellationToken ct)
    {
        var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        return StorageTargetKey.NormalizeProviderId(settings.CloudProviderId) == StorageTargetKey.MySqlProviderId
            ? _mysql
            : _turso;
    }

    public async Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).InitializeSchemaAsync(ct, migrationProgress).ConfigureAwait(false);

    public async Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).QueryAsync(query, ct).ConfigureAwait(false);

    public async Task CommitCollectorBatchAsync(
        string deviceId,
        string browser,
        string profileId,
        CollectorProfileState updatedState,
        IReadOnlyList<Visit> visits,
        CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false))
            .CommitCollectorBatchAsync(deviceId, browser, profileId, updatedState, visits, ct)
            .ConfigureAwait(false);

    public async Task<int> SoftDeleteAsync(IReadOnlyList<string> visitIds, long deletedAtUtcUs, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).SoftDeleteAsync(visitIds, deletedAtUtcUs, ct).ConfigureAwait(false);

    public async Task<int> RestoreAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).RestoreAsync(visitIds, ct).ConfigureAwait(false);

    public async Task<int> DeletePermanentlyAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).DeletePermanentlyAsync(visitIds, ct).ConfigureAwait(false);

    public async Task<int> EmptyTrashAsync(CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).EmptyTrashAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).GetDistinctBrowsersAsync(ct).ConfigureAwait(false);
}

public sealed class RoutingFavoriteRepository : IFavoriteRepository
{
    private readonly IConnectionSettingsStore _settingsStore;
    private readonly TursoFavoriteRepository _turso;
    private readonly MySqlFavoriteRepository _mysql;

    public RoutingFavoriteRepository(
        IConnectionSettingsStore settingsStore,
        TursoFavoriteRepository turso,
        MySqlFavoriteRepository mysql)
    {
        _settingsStore = settingsStore;
        _turso = turso;
        _mysql = mysql;
    }

    private async Task<IFavoriteRepository> ResolveAsync(CancellationToken ct)
    {
        var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        return StorageTargetKey.NormalizeProviderId(settings.CloudProviderId) == StorageTargetKey.MySqlProviderId
            ? _mysql
            : _turso;
    }

    public async Task<IReadOnlyList<FavoriteGroup>> ListGroupsAsync(CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).ListGroupsAsync(ct).ConfigureAwait(false);

    public async Task<FavoriteGroup> CreateGroupAsync(string name, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).CreateGroupAsync(name, ct).ConfigureAwait(false);

    public async Task RenameGroupAsync(string groupId, string newName, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).RenameGroupAsync(groupId, newName, ct).ConfigureAwait(false);

    public async Task DeleteGroupAsync(string groupId, bool deleteFavorites, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).DeleteGroupAsync(groupId, deleteFavorites, ct).ConfigureAwait(false);

    public async Task<PagedResult<FavoriteItem>> QueryFavoritesAsync(FavoriteQuery query, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).QueryFavoritesAsync(query, ct).ConfigureAwait(false);

    public async Task<FavoriteItem> UpsertFavoriteAsync(FavoriteItem item, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).UpsertFavoriteAsync(item, ct).ConfigureAwait(false);

    public async Task DeleteFavoriteAsync(string favoriteId, CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).DeleteFavoriteAsync(favoriteId, ct).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, FavoriteItem>> GetByVisitIdsAsync(
        IReadOnlyList<string> visitIds,
        CancellationToken ct = default)
        => await (await ResolveAsync(ct).ConfigureAwait(false)).GetByVisitIdsAsync(visitIds, ct).ConfigureAwait(false);
}
