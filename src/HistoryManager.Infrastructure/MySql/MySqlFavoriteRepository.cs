using System.Text;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using MySqlConnector;

namespace HistoryManager.Infrastructure.MySql;

public sealed class MySqlFavoriteRepository : IFavoriteRepository
{
    private readonly IMySqlConnectionProvider _connectionProvider;

    public MySqlFavoriteRepository(IMySqlConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider;
    }

    public async Task<IReadOnlyList<FavoriteGroup>> ListGroupsAsync(CancellationToken ct = default)
    {
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            """
            SELECT g.id, g.name, g.is_default, g.created_at, g.updated_at, COUNT(f.id) AS cnt
            FROM favorite_groups g
            LEFT JOIN favorites f ON f.group_id = g.id
            GROUP BY g.id, g.name, g.is_default, g.created_at, g.updated_at
            ORDER BY g.is_default DESC, g.created_at ASC, g.name ASC
            """,
            conn);

        var list = new List<FavoriteGroup>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new FavoriteGroup(
                Id: reader.GetString(0),
                Name: reader.GetString(1),
                IsDefault: reader.GetInt32(2) != 0,
                CreatedAtUtcUs: reader.GetInt64(3),
                UpdatedAtUtcUs: reader.GetInt64(4),
                RecordCount: reader.GetInt64(5)));
        }
        return list;
    }

    public async Task<FavoriteGroup> CreateGroupAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("分组名称不能为空。", nameof(name));

        var trimmed = name.Trim();
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
        var id = Guid.NewGuid().ToString("D");

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            "INSERT INTO favorite_groups (id, name, is_default, created_at, updated_at) VALUES (@id, @name, 0, @now, @now)",
            conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@name", trimmed);
        cmd.Parameters.AddWithValue("@now", nowUs);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return new FavoriteGroup(id, trimmed, IsDefault: false, nowUs, nowUs, RecordCount: 0);
    }

    public async Task RenameGroupAsync(string groupId, string newName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        if (string.Equals(groupId, FavoriteGroup.DefaultGroupId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("默认分组不能重命名。");
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("分组名称不能为空。", nameof(newName));

        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            "UPDATE favorite_groups SET name = @name, updated_at = @now WHERE id = @id AND is_default = 0",
            conn);
        cmd.Parameters.AddWithValue("@name", newName.Trim());
        cmd.Parameters.AddWithValue("@now", nowUs);
        cmd.Parameters.AddWithValue("@id", groupId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteGroupAsync(string groupId, bool deleteFavorites, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        if (string.Equals(groupId, FavoriteGroup.DefaultGroupId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("默认分组不能删除。");

        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        var nowUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (deleteFavorites)
        {
            await using var delFavCmd = new MySqlCommand("DELETE FROM favorites WHERE group_id = @gid", conn, tx);
            delFavCmd.Parameters.AddWithValue("@gid", groupId);
            await delFavCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await using var moveCmd = new MySqlCommand(
                "UPDATE favorites SET group_id = @defaultGid, updated_at = @now WHERE group_id = @gid",
                conn, tx);
            moveCmd.Parameters.AddWithValue("@defaultGid", FavoriteGroup.DefaultGroupId);
            moveCmd.Parameters.AddWithValue("@now", nowUs);
            moveCmd.Parameters.AddWithValue("@gid", groupId);
            await moveCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var delGroupCmd = new MySqlCommand(
            "DELETE FROM favorite_groups WHERE id = @gid AND is_default = 0", conn, tx))
        {
            delGroupCmd.Parameters.AddWithValue("@gid", groupId);
            await delGroupCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<PagedResult<FavoriteItem>> QueryFavoritesAsync(FavoriteQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        var limit = Math.Clamp(query.Limit, 1, 500);
        var whereSql = new StringBuilder("WHERE 1 = 1");
        var filterParams = new List<(string Name, object Value)>();

        if (!string.IsNullOrWhiteSpace(query.GroupId))
        {
            whereSql.Append(" AND group_id = @groupId");
            filterParams.Add(("@groupId", query.GroupId));
        }
        if (!string.IsNullOrWhiteSpace(query.DeviceId))
        {
            whereSql.Append(" AND device_id = @deviceId");
            filterParams.Add(("@deviceId", query.DeviceId));
        }
        if (!string.IsNullOrWhiteSpace(query.Browser))
        {
            whereSql.Append(" AND browser = @browser");
            filterParams.Add(("@browser", query.Browser));
        }
        if (query.VisitedFromUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at >= @vFrom");
            filterParams.Add(("@vFrom", query.VisitedFromUtcUs.Value));
        }
        if (query.VisitedToUtcUs.HasValue)
        {
            whereSql.Append(" AND visited_at <= @vTo");
            filterParams.Add(("@vTo", query.VisitedToUtcUs.Value));
        }
        if (query.FavoritedFromUtcUs.HasValue)
        {
            whereSql.Append(" AND favorited_at >= @fFrom");
            filterParams.Add(("@fFrom", query.FavoritedFromUtcUs.Value));
        }
        if (query.FavoritedToUtcUs.HasValue)
        {
            whereSql.Append(" AND favorited_at <= @fTo");
            filterParams.Add(("@fTo", query.FavoritedToUtcUs.Value));
        }
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var pattern = $"%{MySqlHistoryRepository.EscapeLike(query.SearchText.Trim())}%";
            filterParams.Add(("@pattern", pattern));
            switch (query.SearchField)
            {
                case SearchFieldKind.Title:
                    whereSql.Append(" AND (custom_title LIKE @pattern ESCAPE '!' OR original_title LIKE @pattern ESCAPE '!')");
                    break;
                case SearchFieldKind.Url:
                    whereSql.Append(" AND url LIKE @pattern ESCAPE '!'");
                    break;
                case SearchFieldKind.Domain:
                    whereSql.Append(" AND domain LIKE @pattern ESCAPE '!'");
                    break;
                default:
                    whereSql.Append(" AND (custom_title LIKE @pattern ESCAPE '!' OR original_title LIKE @pattern ESCAPE '!' OR url LIKE @pattern ESCAPE '!' OR domain LIKE @pattern ESCAPE '!')");
                    break;
            }
        }

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        var pageSql = new StringBuilder("""
            SELECT id, visit_id, group_id, custom_title, original_title, url, domain,
                   browser, profile_id, device_id, visited_at, favorited_at, updated_at
            FROM favorites
            """);
        pageSql.Append(' ').Append(whereSql);
        if (query.Cursor is not null)
        {
            pageSql.Append(" AND (favorited_at < @cursorTime OR (favorited_at = @cursorTime AND id < @cursorId))");
        }
        pageSql.Append(" ORDER BY favorited_at DESC, id DESC LIMIT @limitPlusOne");

        var rows = new List<FavoriteItem>();
        await using (var cmd = new MySqlCommand(pageSql.ToString(), conn))
        {
            foreach (var (name, value) in filterParams)
                cmd.Parameters.AddWithValue(name, value);
            if (query.Cursor is not null)
            {
                cmd.Parameters.AddWithValue("@cursorTime", query.Cursor.VisitedAtUtcUs);
                cmd.Parameters.AddWithValue("@cursorId", query.Cursor.Id);
            }
            cmd.Parameters.AddWithValue("@limitPlusOne", limit + 1);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(MapFavorite(reader));
            }
        }

        var hasMore = rows.Count > limit;
        var items = hasMore ? rows.Take(limit).ToList() : rows;

        long? totalCount = null;
        if (query.Cursor is null)
        {
            await using var countCmd = new MySqlCommand($"SELECT COUNT(*) FROM favorites {whereSql}", conn);
            foreach (var (name, value) in filterParams)
                countCmd.Parameters.AddWithValue(name, value);
            var scalar = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (scalar is not null && scalar != DBNull.Value)
                totalCount = Convert.ToInt64(scalar);
        }

        HistoryCursor? nextCursor = hasMore && items.Count > 0
            ? new HistoryCursor(items[^1].FavoritedAtUtcUs, items[^1].Id)
            : null;

        return new PagedResult<FavoriteItem>(items, nextCursor, hasMore, totalCount);
    }

    public async Task<FavoriteItem> UpsertFavoriteAsync(FavoriteItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        var groupId = string.IsNullOrWhiteSpace(item.GroupId) ? FavoriteGroup.DefaultGroupId : item.GroupId;
        var customTitle = string.IsNullOrWhiteSpace(item.CustomTitle) ? item.Url : item.CustomTitle.Trim();
        var updated = item with { GroupId = groupId, CustomTitle = customTitle };

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand(
            """
            INSERT INTO favorites (
                id, visit_id, group_id, custom_title, original_title, url, domain,
                browser, profile_id, device_id, visited_at, favorited_at, updated_at
            ) VALUES (
                @id, @visitId, @groupId, @customTitle, @originalTitle, @url, @domain,
                @browser, @profileId, @deviceId, @visitedAt, @favoritedAt, @updatedAt
            )
            ON DUPLICATE KEY UPDATE
                group_id = VALUES(group_id),
                custom_title = VALUES(custom_title),
                updated_at = VALUES(updated_at)
            """,
            conn);
        cmd.Parameters.AddWithValue("@id", updated.Id);
        cmd.Parameters.AddWithValue("@visitId", (object?)updated.VisitId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@groupId", updated.GroupId);
        cmd.Parameters.AddWithValue("@customTitle", updated.CustomTitle);
        cmd.Parameters.AddWithValue("@originalTitle", (object?)updated.OriginalTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@url", updated.Url);
        cmd.Parameters.AddWithValue("@domain", (object?)updated.Domain ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@browser", updated.Browser);
        cmd.Parameters.AddWithValue("@profileId", updated.ProfileId);
        cmd.Parameters.AddWithValue("@deviceId", updated.DeviceId);
        cmd.Parameters.AddWithValue("@visitedAt", updated.VisitedAtUtcUs);
        cmd.Parameters.AddWithValue("@favoritedAt", updated.FavoritedAtUtcUs);
        cmd.Parameters.AddWithValue("@updatedAt", updated.UpdatedAtUtcUs);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return updated;
    }

    public async Task DeleteFavoriteAsync(string favoriteId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(favoriteId);
        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);

        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand("DELETE FROM favorites WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("@id", favoriteId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, FavoriteItem>> GetByVisitIdsAsync(
        IReadOnlyList<string> visitIds,
        CancellationToken ct = default)
    {
        var dict = new Dictionary<string, FavoriteItem>(StringComparer.Ordinal);
        if (visitIds is null || visitIds.Count == 0)
            return dict;

        var distinct = visitIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
            return dict;

        var cs = await _connectionProvider.GetConnectionStringAsync(ct).ConfigureAwait(false);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        var paramNames = new List<string>(distinct.Count);
        await using var cmd = new MySqlCommand { Connection = conn };
        for (var i = 0; i < distinct.Count; i++)
        {
            var p = $"@vid{i}";
            paramNames.Add(p);
            cmd.Parameters.AddWithValue(p, distinct[i]);
        }
        cmd.CommandText = $"""
            SELECT id, visit_id, group_id, custom_title, original_title, url, domain,
                   browser, profile_id, device_id, visited_at, favorited_at, updated_at
            FROM favorites
            WHERE visit_id IN ({string.Join(",", paramNames)})
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var fav = MapFavorite(reader);
            if (!string.IsNullOrWhiteSpace(fav.VisitId))
                dict[fav.VisitId] = fav;
        }
        return dict;
    }

    private static FavoriteItem MapFavorite(MySqlDataReader reader) =>
        new(
            Id: reader.GetString(0),
            VisitId: reader.IsDBNull(1) ? null : reader.GetString(1),
            GroupId: reader.GetString(2),
            CustomTitle: reader.GetString(3),
            OriginalTitle: reader.IsDBNull(4) ? null : reader.GetString(4),
            Url: reader.GetString(5),
            Domain: reader.IsDBNull(6) ? null : reader.GetString(6),
            Browser: reader.GetString(7),
            ProfileId: reader.GetString(8),
            DeviceId: reader.GetString(9),
            VisitedAtUtcUs: reader.GetInt64(10),
            FavoritedAtUtcUs: reader.GetInt64(11),
            UpdatedAtUtcUs: reader.GetInt64(12));
}
