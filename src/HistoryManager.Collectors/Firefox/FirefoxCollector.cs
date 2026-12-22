using System.Globalization;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace HistoryManager.Collectors.Firefox;

/// <summary>
/// Discovers Firefox profiles by parsing profiles.ini on macOS and Windows.
/// </summary>
public sealed class FirefoxBrowserDiscovery : IBrowserDiscovery
{
    private readonly string? _firefoxRootOverride;

    public FirefoxBrowserDiscovery(string? firefoxRootOverride = null)
    {
        _firefoxRootOverride = firefoxRootOverride;
    }

    public static string? GetDefaultFirefoxRoot()
    {
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Application Support", "Firefox");
        }

        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "Mozilla", "Firefox");
        }

        return null;
    }

    public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default)
    {
        var root = _firefoxRootOverride ?? GetDefaultFirefoxRoot();
        var results = new List<BrowserProfileInfo>();

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);

        var profilesIni = Path.Combine(root, "profiles.ini");
        if (!File.Exists(profilesIni))
            return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);

        string[] lines;
        try
        {
            lines = File.ReadAllLines(profilesIni);
        }
        catch
        {
            return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);
        }

        string? currentName = null;
        string? currentPath = null;
        var isRelative = true;
        var inProfileSection = false;

        void FlushProfile()
        {
            if (!inProfileSection || string.IsNullOrWhiteSpace(currentPath))
                return;

            var normalizedRel = currentPath.Replace('/', Path.DirectorySeparatorChar);
            var fullDir = isRelative ? Path.Combine(root, normalizedRel) : normalizedRel;
            var placesPath = Path.Combine(fullDir, "places.sqlite");
            if (File.Exists(placesPath))
            {
                var profileId = Path.GetFileName(fullDir);
                var displayName = string.IsNullOrWhiteSpace(currentName) ? profileId : currentName;
                results.Add(new BrowserProfileInfo(
                    Browser: "firefox",
                    ProfileId: profileId,
                    DisplayName: displayName,
                    HistoryFilePath: placesPath,
                    IsAccessible: true));
            }
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                FlushProfile();
                inProfileSection = line.StartsWith("[Profile", StringComparison.OrdinalIgnoreCase);
                currentName = null;
                currentPath = null;
                isRelative = true;
                continue;
            }

            if (!inProfileSection) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (key.Equals("Name", StringComparison.OrdinalIgnoreCase)) currentName = val;
            else if (key.Equals("Path", StringComparison.OrdinalIgnoreCase)) currentPath = val;
            else if (key.Equals("IsRelative", StringComparison.OrdinalIgnoreCase)) isRelative = val != "0";
        }

        FlushProfile();
        return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);
    }
}

/// <summary>
/// Read-only Firefox places.sqlite collector.
/// Note: Firefox moz_historyvisits does not always distinguish synced vs local visits reliably;
/// source_type is recorded conservatively when sync metadata is absent.
/// </summary>
public sealed class FirefoxHistoryCollector : IHistoryCollector, IHistoryCollectionEstimator
{
    private readonly ILogger<FirefoxHistoryCollector> _logger;

    public string BrowserName => "firefox";

    public Task<long> CountRemainingAsync(BrowserProfileInfo profile, long afterVisitId, CancellationToken ct = default) =>
        SnapshotHelper.CountRemainingAsync(profile.HistoryFilePath, "SELECT COUNT(*) FROM moz_historyvisits v INNER JOIN moz_places p ON v.place_id = p.id WHERE v.id > $afterId", afterVisitId, _logger, ct);

    public FirefoxHistoryCollector(ILogger<FirefoxHistoryCollector> logger)
    {
        _logger = logger;
    }

    public async Task<CollectionBatchResult> CollectIncrementalAsync(
        string deviceId,
        BrowserProfileInfo profile,
        string databaseGeneration,
        long afterVisitId,
        int batchLimit,
        CancellationToken ct = default, CollectorAnchor? previousAnchor = null)
    {
        if (batchLimit <= 0) batchLimit = 200;
        return await SnapshotHelper.ReadAsync<CollectionBatchResult>(profile.HistoryFilePath, _logger, ct, async conn =>
        {
            var visitsCols = await SnapshotHelper.GetTableColumnsAsync(conn, "moz_historyvisits", ct);
            var placesCols = await SnapshotHelper.GetTableColumnsAsync(conn, "moz_places", ct);

            if (!visitsCols.Contains("id") || !visitsCols.Contains("place_id") || !visitsCols.Contains("visit_date") ||
                !placesCols.Contains("id") || !placesCols.Contains("url"))
            {
                return new CollectionBatchResult([], 0, 0, afterVisitId, null, false,
                    $"Firefox places.sqlite schema is missing required columns in {profile.ProfileId}.");
            }

            var selectTitle = placesCols.Contains("title") ? "p.title" : "NULL AS title";
            var created = HistoryCheckpoint.CreationTime(profile.HistoryFilePath);
            var reset = await HistoryCheckpoint.Firefox.IsResetAsync(conn, previousAnchor?.Id ?? afterVisitId, previousAnchor, created, ct);
            var generation = reset ? Guid.NewGuid().ToString("D") : databaseGeneration;
            var cursor = reset ? 0L : afterVisitId;

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT v.id, v.visit_date, p.url, {selectTitle}
                FROM moz_historyvisits v
                INNER JOIN moz_places p ON v.place_id = p.id
                WHERE v.id > $afterId
                ORDER BY v.id ASC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$afterId", cursor);
            cmd.Parameters.AddWithValue("$limit", batchLimit);

            var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);
            var visits = new List<Visit>();
            var maxId = cursor;
            string? lastTime = null, lastUrl = null;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var visitId = reader.GetInt64(0);
                var rawVisitDate = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
                var url = reader.IsDBNull(2) ? null : reader.GetString(2);
                var title = reader.IsDBNull(3) ? null : reader.GetString(3);

                var rawStr = rawVisitDate.ToString(CultureInfo.InvariantCulture);
                if (visitId > maxId)
                {
                    maxId = visitId;
                    lastTime = rawStr;
                    lastUrl = url;
                }

                var id = VisitIdGenerator.Generate(deviceId, "firefox", profile.ProfileId, generation, visitId);
                visits.Add(new Visit(
                    Id: id,
                    DeviceId: deviceId,
                    Browser: "firefox",
                    ProfileId: profile.ProfileId,
                    DatabaseGeneration: generation,
                    VisitId: visitId,
                    RawVisitTime: rawStr,
                    VisitedAtUtcUs: TimestampConverter.FromFirefoxMicroseconds(rawVisitDate),
                    Url: url,
                    Title: BrowserTitle.Clean(title),
                    Domain: QuerySanitizer.ExtractDomain(url),
                    DurationUs: null,
                    SourceType: VisitSourceType.Local,
                    CreatedAtUtcUs: nowUtcUs,
                    DeletedAtUtcUs: null));
            }

            var anchor = lastTime is null ? null : HistoryCheckpoint.Create(maxId, lastTime, lastUrl, created);
            return new CollectionBatchResult(visits, 0, 0, maxId, anchor, true, ResetGeneration: reset ? generation : null);
        });
    }
}
