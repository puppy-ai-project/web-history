using System.Text;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.Infrastructure.Turso;

public sealed class TursoFavoriteRepository : IFavoriteRepository
{
    private readonly ITursoPipelineClient _client;
    private readonly ITursoConnectionProvider _connectionProvider;

    public TursoFavoriteRepository(
        ITursoPipelineClient client,
        ITursoConnectionProvider connectionProvider)
    {
        _client = client;
        _connectionProvider = connectionProvider;
    }

    public async Task<IReadOnlyList<FavoriteGroup>> ListGroupsAsync(CancellationToken ct = default)
    {
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    """
                    SELECT g.id, g.name, g.is_default, g.created_at, g.updated_at, COUNT(f.id) AS cnt
                    FROM favorite_groups g
                    LEFT JOIN favorites f ON f.group_id = g.id
                    GROUP BY g.id, g.name, g.is_default, g.created_at, g.updated_at
                    ORDER BY g.is_default DESC, g.created_at ASC, g.name ASC
                    """)
            ],
            ct);

        var rows = results.FirstOrDefault()?.Rows ?? [];
        return rows.Select(MapGroup).ToList();
    }

    public async Task<FavoriteGroup> CreateGroupAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("分组名称不能为空。", nameof(name));

        var trimmed = name.Trim();
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
        var id = Guid.NewGuid().ToString("D");

        await _client.ExecuteTransactionAsync(
            uri,
            token,
            [
                new TursoStatement(
                    """
                    INSERT INTO favorite_groups (id, name, is_default, created_at, updated_at)
                    VALUES (?, ?, 0, ?, ?)
                    """,
                    [
                        TursoArg.Text(id),
                        TursoArg.Text(trimmed),
                        TursoArg.Integer(nowUs),
                        TursoArg.Integer(nowUs)
                    ])
            ],
            ct);

        return new FavoriteGroup(id, trimmed, IsDefault: false, nowUs, nowUs, RecordCount: 0);
    }

    public async Task RenameGroupAsync(string groupId, string newName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        if (string.Equals(groupId, FavoriteGroup.DefaultGroupId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("默认分组不能重命名。");
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("分组名称不能为空。", nameof(newName));

        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);

        await _client.ExecuteTransactionAsync(
            uri,
            token,
            [
                new TursoStatement(
                    "UPDATE favorite_groups SET name = ?, updated_at = ? WHERE id = ? AND is_default = 0",
                    [TursoArg.Text(newName.Trim()), TursoArg.Integer(nowUs), TursoArg.Text(groupId)])
            ],
            ct);
    }

    public async Task DeleteGroupAsync(string groupId, bool deleteFavorites, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        if (string.Equals(groupId, FavoriteGroup.DefaultGroupId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("默认分组不能删除。");

        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);

        var statements = new List<TursoStatement>(2);
        if (deleteFavorites)
        {
            statements.Add(new TursoStatement(
                "DELETE FROM favorites WHERE group_id = ?",
                [TursoArg.Text(groupId)]));
        }
        else
        {
            statements.Add(new TursoStatement(
                "UPDATE favorites SET group_id = ?, updated_at = ? WHERE group_id = ?",
                [TursoArg.Text(FavoriteGroup.DefaultGroupId), TursoArg.Integer(nowUs), TursoArg.Text(groupId)]));
        }

        statements.Add(new TursoStatement(
            "DELETE FROM favorite_groups WHERE id = ? AND is_default = 0",
            [TursoArg.Text(groupId)]));

        await _client.ExecuteTransactionAsync(uri, token, statements, ct);
    }

    public async Task<PagedResult<FavoriteItem>> QueryFavoritesAsync(FavoriteQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var limit = Math.Clamp(query.Limit, 1, 500);
        var whereSql = new StringBuilder("WHERE 1 = 1");
        var filterArgs = new List<TursoArg>();

        if (!string.IsNullOrWhiteSpace(query.GroupId))
        {
            whereSql.Append(" AND group_id = ?");
            filterArgs.Add(TursoArg.Text(query.GroupId));
        }

        if (!string.IsNullOrWhiteSpace(query.DeviceId))
        {
            whereSql.Append(" AND device_id = ?");
            filterArgs.Add(TursoArg.Text(query.DeviceId));
        }

        if (!string.IsNullOrWhiteSpace(query.Browser))
        {
            whereSql.Append(" AND browser = ?");
            filterArgs.Add(TursoArg.Text(query.Browser));
        }

        if (query.VisitedFromUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at >= ?");
            filterArgs.Add(TursoArg.Integer(query.VisitedFromUtcUs.Value));
        }

        if (query.VisitedToUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at <= ?");
            filterArgs.Add(TursoArg.Integer(query.VisitedToUtcUs.Value));
        }

        if (query.FavoritedFromUtcUs.HasValue)
        {
            whereSql.Append(" AND favorited_at >= ?");
            filterArgs.Add(TursoArg.Integer(query.FavoritedFromUtcUs.Value));
        }

        if (query.FavoritedToUtcUs.HasValue)
        {
            whereSql.Append(" AND favorited_at <= ?");
            filterArgs.Add(TursoArg.Integer(query.FavoritedToUtcUs.Value));
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var pattern = $"%{QuerySanitizer.EscapeLikePattern(query.SearchText.Trim())}%";
            switch (query.SearchField)
            {
                case SearchFieldKind.Title:
                    whereSql.Append(" AND (custom_title LIKE ? ESCAPE '\\' OR original_title LIKE ? ESCAPE '\\')");
                    filterArgs.Add(TursoArg.Text(pattern));
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
                case SearchFieldKind.Url:
                    whereSql.Append(" AND url LIKE ? ESCAPE '\\'");
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
                case SearchFieldKind.Domain:
                    whereSql.Append(" AND domain LIKE ? ESCAPE '\\'");
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
                default:
                    whereSql.Append(" AND (custom_title LIKE ? ESCAPE '\\' OR original_title LIKE ? ESCAPE '\\' OR url LIKE ? ESCAPE '\\' OR domain LIKE ? ESCAPE '\\')");
                    filterArgs.Add(TursoArg.Text(pattern));
                    filterArgs.Add(TursoArg.Text(pattern));
                    filterArgs.Add(TursoArg.Text(pattern));
                    filterArgs.Add(TursoArg.Text(pattern));
                    break;
            }
        }

        var pageSql = new StringBuilder("""
            SELECT id, visit_id, group_id, custom_title, original_title, url, domain,
                   browser, profile_id, device_id, visited_at, favorited_at, updated_at
            FROM favorites
            """);
        pageSql.Append(' ').Append(whereSql);
        var pageArgs = new List<TursoArg>(filterArgs);

        if (query.Cursor is not null)
        {
            pageSql.Append(" AND (favorited_at < ? OR (favorited_at = ? AND id < ?))");
            pageArgs.Add(TursoArg.Integer(query.Cursor.VisitedAtUtcUs));
            pageArgs.Add(TursoArg.Integer(query.Cursor.VisitedAtUtcUs));
            pageArgs.Add(TursoArg.Text(query.Cursor.Id));
        }

        pageSql.Append(" ORDER BY favorited_at DESC, id DESC LIMIT ?");
        pageArgs.Add(TursoArg.Integer(limit + 1));

        var statements = new List<TursoStatement> { new(pageSql.ToString(), pageArgs) };
        if (query.Cursor is null)
        {
            statements.Add(new TursoStatement($"SELECT COUNT(*) FROM favorites {whereSql}", filterArgs));
        }

        var results = await _client.ExecutePipelineAsync(uri, token, statements, ct);
        var rows = results.FirstOrDefault()?.Rows ?? [];
        var hasMore = rows.Count > limit;
        var pageRows = hasMore ? rows.Take(limit).ToList() : rows;
        var items = pageRows.Select(MapFavorite).ToList();

        long? totalCount = null;
        if (query.Cursor is null &&
            results.Count > 1 &&
            results[1].Rows.Count > 0 &&
            long.TryParse(results[1].Rows[0][0], out var parsed))
        {
            totalCount = parsed;
        }

        HistoryCursor? nextCursor = hasMore && items.Count > 0
            ? new HistoryCursor(items[^1].FavoritedAtUtcUs, items[^1].Id)
            : null;

        return new PagedResult<FavoriteItem>(items, nextCursor, hasMore, totalCount);
    }

    public async Task<FavoriteItem> UpsertFavoriteAsync(FavoriteItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        var groupId = string.IsNullOrWhiteSpace(item.GroupId) ? FavoriteGroup.DefaultGroupId : item.GroupId;
        var customTitle = string.IsNullOrWhiteSpace(item.CustomTitle) ? item.Url : item.CustomTitle.Trim();
        var updated = item with { GroupId = groupId, CustomTitle = customTitle };

        await _client.ExecuteTransactionAsync(
            uri,
            token,
            [
                new TursoStatement(
                    """
                    INSERT INTO favorites (
                        id, visit_id, group_id, custom_title, original_title, url, domain,
                        browser, profile_id, device_id, visited_at, favorited_at, updated_at
                    ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                    ON CONFLICT(id) DO UPDATE SET
                        group_id = excluded.group_id,
                        custom_title = excluded.custom_title,
                        updated_at = excluded.updated_at
                    """,
                    [
                        TursoArg.Text(updated.Id),
                        TursoArg.Text(updated.VisitId),
                        TursoArg.Text(updated.GroupId),
                        TursoArg.Text(updated.CustomTitle),
                        TursoArg.Text(updated.OriginalTitle),
                        TursoArg.Text(updated.Url),
                        TursoArg.Text(updated.Domain),
                        TursoArg.Text(updated.Browser),
                        TursoArg.Text(updated.ProfileId),
                        TursoArg.Text(updated.DeviceId),
                        TursoArg.Integer(updated.VisitedAtUtcUs),
                        TursoArg.Integer(updated.FavoritedAtUtcUs),
                        TursoArg.Integer(updated.UpdatedAtUtcUs)
                    ])
            ],
            ct);

        return updated;
    }

    public async Task DeleteFavoriteAsync(string favoriteId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(favoriteId);
        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);

        await _client.ExecuteTransactionAsync(
            uri,
            token,
            [new TursoStatement("DELETE FROM favorites WHERE id = ?", [TursoArg.Text(favoriteId)])],
            ct);
    }

    public async Task<IReadOnlyDictionary<string, FavoriteItem>> GetByVisitIdsAsync(
        IReadOnlyList<string> visitIds,
        CancellationToken ct = default)
    {
        if (visitIds is null || visitIds.Count == 0)
            return new Dictionary<string, FavoriteItem>();

        var (uri, token) = await _connectionProvider.GetConnectionAsync(ct);
        var distinct = visitIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
            return new Dictionary<string, FavoriteItem>();

        var placeholders = string.Join(",", Enumerable.Repeat("?", distinct.Count));
        var args = distinct.Select(TursoArg.Text).ToList();

        var results = await _client.ExecutePipelineAsync(
            uri,
            token,
            [
                new TursoStatement(
                    $"""
                    SELECT id, visit_id, group_id, custom_title, original_title, url, domain,
                           browser, profile_id, device_id, visited_at, favorited_at, updated_at
                    FROM favorites
                    WHERE visit_id IN ({placeholders})
                    """,
                    args)
            ],
            ct);

        var dict = new Dictionary<string, FavoriteItem>(StringComparer.Ordinal);
        foreach (var row in results.FirstOrDefault()?.Rows ?? [])
        {
            var fav = MapFavorite(row);
            if (!string.IsNullOrWhiteSpace(fav.VisitId))
                dict[fav.VisitId] = fav;
        }
        return dict;
    }

    private static FavoriteGroup MapGroup(IReadOnlyList<string?> row)
        => new(
            Id: row[0] ?? FavoriteGroup.DefaultGroupId,
            Name: row[1] ?? FavoriteGroup.DefaultGroupName,
            IsDefault: ParseLong(row[2]) != 0,
            CreatedAtUtcUs: ParseLong(row[3]),
            UpdatedAtUtcUs: ParseLong(row[4]),
            RecordCount: row.Count > 5 ? ParseLong(row[5]) : 0);

    private static FavoriteItem MapFavorite(IReadOnlyList<string?> row)
        => new(
            Id: row[0] ?? string.Empty,
            VisitId: row[1],
            GroupId: row[2] ?? FavoriteGroup.DefaultGroupId,
            CustomTitle: row[3] ?? string.Empty,
            OriginalTitle: row[4],
            Url: row[5] ?? string.Empty,
            Domain: row[6],
            Browser: row[7] ?? string.Empty,
            ProfileId: row[8] ?? string.Empty,
            DeviceId: row[9] ?? string.Empty,
            VisitedAtUtcUs: ParseLong(row[10]),
            FavoritedAtUtcUs: ParseLong(row[11]),
            UpdatedAtUtcUs: ParseLong(row[12]));

    private static long ParseLong(string? value)
        => long.TryParse(value, out var n) ? n : 0;
}
