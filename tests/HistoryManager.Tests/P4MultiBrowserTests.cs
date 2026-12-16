using HistoryManager.Collectors.Firefox;
using HistoryManager.Collectors.Safari;
using HistoryManager.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HistoryManager.Tests;

public sealed class P4MultiBrowserTests
{
    [Fact]
    public async Task FirefoxDiscoveryAndCollector_ParsesProfilesIniAndCollectsVisits()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hm_ff_root_{Guid.NewGuid():N}");
        try
        {
            var profDir = Path.Combine(root, "Profiles", "abc.default-release");
            Directory.CreateDirectory(profDir);
            var placesPath = Path.Combine(profDir, "places.sqlite");

            await File.WriteAllTextAsync(Path.Combine(root, "profiles.ini"), """
                [Profile0]
                Name=default-release
                IsRelative=1
                Path=Profiles/abc.default-release
                """);

            await using (var conn = new SqliteConnection($"Data Source={placesPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE moz_places (id INTEGER PRIMARY KEY, url TEXT NOT NULL, title TEXT);
                    CREATE TABLE moz_historyvisits (id INTEGER PRIMARY KEY, place_id INTEGER NOT NULL, visit_date INTEGER NOT NULL);
                    INSERT INTO moz_places (id, url, title) VALUES (1, 'https://mozilla.org', 'Mozilla');
                    INSERT INTO moz_historyvisits (id, place_id, visit_date) VALUES (10, 1, 1735689600000000);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var discovery = new FirefoxBrowserDiscovery(root);
            var profiles = await discovery.DiscoverProfilesAsync();
            Assert.Single(profiles);
            Assert.Equal("firefox", profiles[0].Browser);
            Assert.Equal("default-release", profiles[0].DisplayName);

            var collector = new FirefoxHistoryCollector(NullLogger<FirefoxHistoryCollector>.Instance);
            Assert.Equal(1, await collector.CountRemainingAsync(profiles[0], 0));
            Assert.Equal(0, await collector.CountRemainingAsync(profiles[0], 10));
            var batch = await collector.CollectIncrementalAsync("dev-1", profiles[0], "gen-1", 0, 100);
            var next = await collector.CollectIncrementalAsync("dev-1", profiles[0], "gen-1",
                batch.ScannedMaxVisitId, 100, previousAnchor: batch.LatestAnchor);
            Assert.Null(next.ResetGeneration);
            Assert.Empty(next.LocalVisits);
            var reused = await collector.CollectIncrementalAsync("dev-1", profiles[0], "gen-1",
                batch.ScannedMaxVisitId, 100, previousAnchor: batch.LatestAnchor! with { Fingerprint = new string('0', 64) });
            Assert.NotNull(reused.ResetGeneration);
            Assert.Equal(reused.ResetGeneration, Assert.Single(reused.LocalVisits).DatabaseGeneration);

            Assert.True(batch.SchemaCompatible);
            Assert.Single(batch.LocalVisits);
            Assert.Equal(10, batch.ScannedMaxVisitId);
            Assert.Equal("https://mozilla.org", batch.LocalVisits[0].Url);
            Assert.Equal(1_735_689_600_000_000L, batch.LocalVisits[0].VisitedAtUtcUs);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SafariCollector_ConvertsCoreDataTimeAndSkipsSyncedOrigin()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hm_safari_{Guid.NewGuid():N}.db");
        try
        {
            await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE history_items (id INTEGER PRIMARY KEY, url TEXT NOT NULL);
                    CREATE TABLE history_visits (id INTEGER PRIMARY KEY, history_item INTEGER NOT NULL, visit_time REAL NOT NULL, title TEXT, origin INTEGER);
                    INSERT INTO history_items (id, url) VALUES (1, 'https://apple.com'), (2, 'https://icloud-synced.example');
                    INSERT INTO history_visits (id, history_item, visit_time, title, origin) VALUES
                        (1, 1, 757382400.0, 'Apple', 0),
                        (2, 2, 757382460.0, 'Synced', 1);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var profile = new BrowserProfileInfo("safari", "Default", "Safari", dbPath, true);
            var collector = new SafariHistoryCollector(NullLogger<SafariHistoryCollector>.Instance);
            Assert.Equal(2, await collector.CountRemainingAsync(profile, 0));
            Assert.Equal(1, await collector.CountRemainingAsync(profile, 1));
            var batch = await collector.CollectIncrementalAsync("dev-1", profile, "gen-1", 0, 100);
            var next = await collector.CollectIncrementalAsync("dev-1", profile, "gen-1",
                batch.ScannedMaxVisitId, 100, previousAnchor: batch.LatestAnchor);
            Assert.Null(next.ResetGeneration);
            Assert.Empty(next.LocalVisits);
            var reused = await collector.CollectIncrementalAsync("dev-1", profile, "gen-1",
                batch.ScannedMaxVisitId, 100, previousAnchor: batch.LatestAnchor! with { Fingerprint = new string('0', 64) });
            Assert.NotNull(reused.ResetGeneration);
            Assert.Equal(reused.ResetGeneration, Assert.Single(reused.LocalVisits).DatabaseGeneration);

            Assert.True(batch.SchemaCompatible);
            Assert.Equal(2, batch.ScannedMaxVisitId);
            Assert.Single(batch.LocalVisits);
            Assert.Equal(1, batch.SkippedNonLocalCount);
            Assert.Equal("https://apple.com", batch.LocalVisits[0].Url);
            Assert.Equal(1_735_689_600_000_000L, batch.LocalVisits[0].VisitedAtUtcUs);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
