using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HistoryManager.Core.Models;
using Microsoft.Data.Sqlite;

namespace HistoryManager.Collectors;

internal sealed record HistoryCheckpoint(string SelectVisit, bool FloatingTime = false)
{
    public static readonly HistoryCheckpoint Chromium = new(
        "SELECT v.id, v.visit_time, u.url FROM visits v LEFT JOIN urls u ON v.url = u.id");
    public static readonly HistoryCheckpoint Firefox = new(
        "SELECT v.id, v.visit_date, p.url FROM moz_historyvisits v LEFT JOIN moz_places p ON v.place_id = p.id");
    public static readonly HistoryCheckpoint Safari = new(
        "SELECT v.id, v.visit_time, i.url FROM history_visits v LEFT JOIN history_items i ON v.history_item = i.id", true);

    private static string Fingerprint(string time, string? url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(time + "\n" + url)));

    public static CollectorAnchor Create(long id, string time, string? url, long? created) =>
        new(id, time, Fingerprint(time, url), created);

    public static long? CreationTime(string path)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) return null;
        try { return File.GetCreationTimeUtc(path).Ticks; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public async Task<bool> IsResetAsync(SqliteConnection conn, long cursor, CollectorAnchor? anchor,
        long? created, CancellationToken ct)
    {
        if (cursor <= 0) return false;
        // Seek backwards on the primary key. A missing checkpoint row alone can mean pruning.
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectVisit + " WHERE v.id <= $cursor ORDER BY v.id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$cursor", cursor);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct))
        {
            await using var any = conn.CreateCommand();
            any.CommandText = SelectVisit + " LIMIT 1";
            return await any.ExecuteScalarAsync(ct) is null;
        }

        if (anchor is null || anchor.Id != cursor) return false;
        var time = FloatingTime
            ? (row.IsDBNull(1) ? 0d : row.GetDouble(1)).ToString("R", CultureInfo.InvariantCulture)
            : (row.IsDBNull(1) ? 0L : row.GetInt64(1)).ToString(CultureInfo.InvariantCulture);
        if (row.GetInt64(0) == cursor)
        {
            if (time != anchor.RawTime) return true;
            return anchor.Fingerprint is not null && !row.IsDBNull(2)
                && Fingerprint(time, row.GetString(2)) != anchor.Fingerprint;
        }

        // A lower ID with a newer timestamp indicates reuse. A replacement file is
        // supporting evidence only if the high-water mark also went backwards.
        if (decimal.TryParse(time, NumberStyles.Float, CultureInfo.InvariantCulture, out var current)
            && decimal.TryParse(anchor.RawTime, NumberStyles.Float, CultureInfo.InvariantCulture, out var previous)
            && current > previous) return true;
        if (created is null || anchor.FileCreatedTicks is null || created == anchor.FileCreatedTicks) return false;
        await using var newer = conn.CreateCommand();
        newer.CommandText = SelectVisit + " WHERE v.id > $cursor LIMIT 1";
        newer.Parameters.AddWithValue("$cursor", cursor);
        return await newer.ExecuteScalarAsync(ct) is null;
    }
}
