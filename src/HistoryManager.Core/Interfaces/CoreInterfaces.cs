using HistoryManager.Core.Models;

namespace HistoryManager.Core.Interfaces;

public interface IHistoryRepository
{
    Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null);
    Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default);
    Task CommitCollectorBatchAsync(
        string deviceId,
        string browser,
        string profileId,
        CollectorProfileState updatedState,
        IReadOnlyList<Visit> visits,
        CancellationToken ct = default);
    Task<int> SoftDeleteAsync(IReadOnlyList<string> visitIds, long deletedAtUtcUs, CancellationToken ct = default);
    Task<int> RestoreAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default);
    Task<int> DeletePermanentlyAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default);
    Task<int> EmptyTrashAsync(CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default);
}

public interface IDeviceRepository
{
    Task<Device?> GetAsync(string deviceId, CancellationToken ct = default);
    Task<IReadOnlyList<Device>> ListAsync(CancellationToken ct = default);
    Task UpsertAsync(Device device, CancellationToken ct = default);
    Task RenameAsync(string deviceId, string newName, long updatedAtUtcUs, CancellationToken ct = default);
    Task SetDisabledAsync(string deviceId, long? disabledAtUtcUs, long updatedAtUtcUs, CancellationToken ct = default);
    Task TouchLastSeenAsync(string deviceId, long lastSeenAtUtcUs, CancellationToken ct = default);
    Task<bool> DeleteDisabledEmptyDeviceAsync(string deviceId, CancellationToken ct = default);
}

public interface IFavoriteRepository
{
    Task<IReadOnlyList<FavoriteGroup>> ListGroupsAsync(CancellationToken ct = default);
    Task<FavoriteGroup> CreateGroupAsync(string name, CancellationToken ct = default);
    Task RenameGroupAsync(string groupId, string newName, CancellationToken ct = default);
    Task DeleteGroupAsync(string groupId, bool deleteFavorites, CancellationToken ct = default);
    Task<PagedResult<FavoriteItem>> QueryFavoritesAsync(FavoriteQuery query, CancellationToken ct = default);
    Task<FavoriteItem> UpsertFavoriteAsync(FavoriteItem item, CancellationToken ct = default);
    Task DeleteFavoriteAsync(string favoriteId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, FavoriteItem>> GetByVisitIdsAsync(IReadOnlyList<string> visitIds, CancellationToken ct = default);
}

public interface IBrowserDiscovery
{
    Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default);
}

public interface IBrowserFaviconProvider
{
    Task<byte[]?> TryGetFaviconBytesAsync(string domain, string? pageUrl = null, CancellationToken ct = default);
}

public interface IHistoryCollector
{
    string BrowserName { get; }
    Task<CollectionBatchResult> CollectIncrementalAsync(
        string deviceId,
        BrowserProfileInfo profile,
        string databaseGeneration,
        long afterVisitId,
        int batchLimit,
        CancellationToken ct = default, CollectorAnchor? previousAnchor = null);
}

public interface IHistoryCollectionEstimator
{
    Task<long> CountRemainingAsync(BrowserProfileInfo profile, long afterVisitId, CancellationToken ct = default);
}

public interface ICredentialStore
{
    Task SaveSecretAsync(string key, string secret, CancellationToken ct = default);
    Task<string?> GetSecretAsync(string key, CancellationToken ct = default);
    Task DeleteSecretAsync(string key, CancellationToken ct = default);
}

public sealed record ConnectionSettings(
    string? TursoUrl,
    string? DeviceId = null,
    string? DeviceName = null,
    string CloudProviderId = "turso",
    string ThemeMode = "system",
    double? WindowWidth = null,
    double? WindowHeight = null,
    bool IsWindowMaximized = false,
    bool? LaunchAtLogin = null,
    bool HistoryFilterExpanded = true,
    bool FavoritesFilterExpanded = true,
    string? MysqlHost = null,
    int MysqlPort = 3306,
    string? MysqlDatabase = null,
    string? MysqlUsername = null,
    string MysqlSslMode = "Preferred");

public interface IConnectionSettingsStore
{
    Task<ConnectionSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(ConnectionSettings settings, CancellationToken ct = default);
}

public interface IPendingQueue
{
    Task EnqueueAsync(PendingBatch batch, CancellationToken ct = default) => EnqueueAsync(batch, null, ct);
    Task EnqueueAsync(PendingBatch batch, string? targetKey, CancellationToken ct = default);
    Task<PendingBatch?> PeekNextAsync(string browser, string profileId, CancellationToken ct = default) => PeekNextAsync(browser, profileId, null, ct);
    Task<PendingBatch?> PeekNextAsync(string browser, string profileId, string? targetKey, CancellationToken ct = default);
    Task MarkCommittedAsync(string batchId, CancellationToken ct = default);
    Task<long> GetCurrentSizeBytesAsync(CancellationToken ct = default);
}

public interface IWindowPlatform
{
    PlatformKind Platform { get; }
    bool WindowControlsOnLeft { get; }
    bool SupportsFullDiskAccessGuide { get; }
    void OpenFullDiskAccessSettings();
}

public interface IStartupService
{
    Task<bool> IsEnabledAsync(CancellationToken ct = default);
    Task SetEnabledAsync(bool enabled, CancellationToken ct = default);
    Task EnsureAgentRunningAsync(CancellationToken ct = default);
}

public interface IExternalLauncher
{
    bool IsAllowedUrl(string url);
    Task<bool> OpenUrlAsync(string url, CancellationToken ct = default);
}
