namespace HistoryManager.Core.Models;

public enum PlatformKind
{
    Windows,
    MacOS
}

public enum VisitSourceType
{
    Local,
    Synced,
    Unknown
}

public sealed record Device(
    string Id,
    string Name,
    PlatformKind Platform,
    string CollectorsJson,
    int SchemaVersion,
    long CreatedAtUtcUs,
    long UpdatedAtUtcUs,
    long? LastSeenAtUtcUs,
    long? DisabledAtUtcUs);

public sealed record Visit(
    string Id,
    string DeviceId,
    string Browser,
    string ProfileId,
    string DatabaseGeneration,
    long VisitId,
    string RawVisitTime,
    long VisitedAtUtcUs,
    string? Url,
    string? Title,
    string? Domain,
    long? DurationUs,
    VisitSourceType SourceType,
    long CreatedAtUtcUs,
    long? DeletedAtUtcUs,
    string? CollectorVersion = null);

public sealed record CollectorAnchor(long Id, string RawTime, string? Fingerprint = null, long? FileCreatedTicks = null);

public sealed record CollectorProfileState(
    string ProfileId,
    string Generation,
    long LastVisitId,
    long LastScanAtUtcUs,
    bool Enabled,
    CollectorAnchor? Anchor,
    string? DisplayName = null);

public sealed record BrowserProfileInfo(
    string Browser,
    string ProfileId,
    string DisplayName,
    string HistoryFilePath,
    bool IsAccessible,
    string? InaccessibleReason = null);

public sealed record HistoryCursor(long VisitedAtUtcUs, string Id);

public enum SearchFieldKind
{
    All,
    Title,
    Url,
    Domain
}

public sealed record HistoryQuery(
    string? SearchText = null,
    SearchFieldKind SearchField = SearchFieldKind.All,
    string? DeviceId = null,
    string? Browser = null,
    string? ProfileId = null,
    string? Domain = null,
    long? FromUtcUs = null,
    long? ToUtcUs = null,
    HistoryCursor? Cursor = null,
    int Limit = 100,
    int? TimezoneOffsetMinutes = null,
    bool Trash = false,
    long? DeletedFromUtcUs = null,
    long? DeletedBeforeUtcUs = null);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    HistoryCursor? NextCursor,
    bool HasMore,
    long? TotalCount = null,
    IReadOnlyDictionary<DateOnly, long>? DailyCounts = null);

public sealed record PendingBatch(
    string BatchId,
    string Browser,
    string ProfileId,
    string DatabaseGeneration,
    long NewLastVisitId,
    CollectorAnchor? NewAnchor,
    IReadOnlyList<Visit> Visits,
    long CreatedAtUtcUs);

public sealed record CollectionBatchResult(
    IReadOnlyList<Visit> LocalVisits,
    int SkippedNonLocalCount,
    int SkippedUnknownSourceCount,
    long ScannedMaxVisitId,
    CollectorAnchor? LatestAnchor,
    bool SchemaCompatible,
    string? WarningMessage = null,
    string? ResetGeneration = null);

public sealed record FavoriteGroup(
    string Id,
    string Name,
    bool IsDefault,
    long CreatedAtUtcUs,
    long UpdatedAtUtcUs,
    long RecordCount = 0)
{
    public const string DefaultGroupId = "default";
    public const string DefaultGroupName = "默认分组";
}

public sealed record FavoriteItem(
    string Id,
    string? VisitId,
    string GroupId,
    string CustomTitle,
    string? OriginalTitle,
    string Url,
    string? Domain,
    string Browser,
    string ProfileId,
    string DeviceId,
    long VisitedAtUtcUs,
    long FavoritedAtUtcUs,
    long UpdatedAtUtcUs);

public sealed record FavoriteQuery(
    string? SearchText = null,
    SearchFieldKind SearchField = SearchFieldKind.All,
    string? GroupId = null,
    string? DeviceId = null,
    string? Browser = null,
    long? VisitedFromUtcUs = null,
    long? VisitedToUtcUs = null,
    long? FavoritedFromUtcUs = null,
    long? FavoritedToUtcUs = null,
    HistoryCursor? Cursor = null,
    int Limit = 100);
