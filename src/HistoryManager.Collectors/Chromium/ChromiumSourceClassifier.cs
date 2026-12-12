using HistoryManager.Core.Models;

namespace HistoryManager.Collectors.Chromium;

/// <summary>
/// Chromium visit source classifier verified against real Chrome History DB:
/// - If originator_cache_guid is non-empty -> Synced (remote device).
/// - If visit_source row exists:
///   - 0 (SOURCE_SYNCED) -> Synced
///   - 1 (SOURCE_BROWSED) or 2 (SOURCE_EXTENSION) -> Local
///   - other (3..5 imported) -> Unknown
/// - In modern Chrome, normal local browsed visits omit the visit_source row (NULL)
///   and have an empty originator_cache_guid (''). When originator_cache_guid column
///   is present and empty, and no non-local visit_source row exists -> Local.
/// - If originator_cache_guid column is absent and visit_source is NULL -> Unknown.
/// </summary>
public static class ChromiumSourceClassifier
{
    public const int SourceSynced = 0;
    public const int SourceBrowsed = 1;
    public const int SourceExtension = 2;

    public static VisitSourceType Classify(
        bool hasOriginatorColumn,
        string? originatorCacheGuid,
        bool hasVisitSourceTable,
        int? visitSourceValue)
    {
        if (hasOriginatorColumn && !string.IsNullOrWhiteSpace(originatorCacheGuid))
        {
            return VisitSourceType.Synced;
        }

        if (hasVisitSourceTable && visitSourceValue.HasValue)
        {
            return visitSourceValue.Value switch
            {
                SourceSynced => VisitSourceType.Synced,
                SourceBrowsed or SourceExtension => VisitSourceType.Local,
                _ => VisitSourceType.Unknown
            };
        }

        if (hasOriginatorColumn && string.IsNullOrWhiteSpace(originatorCacheGuid))
        {
            return VisitSourceType.Local;
        }

        return VisitSourceType.Unknown;
    }
}
