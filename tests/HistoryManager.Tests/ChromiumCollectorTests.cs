using HistoryManager.Collectors.Chromium;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HistoryManager.Tests;

public sealed class ChromiumCollectorTests
{
    [Fact]
    public async Task CollectIncremental_ReadsWalAndFiltersSyncedAndUnknownSources()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hm_test_chrome_{Guid.NewGuid():N}.sqlite");
        try
        {
            await CreateChromiumFixtureAsync(dbPath);

            var collector = new ChromiumHistoryCollector("chrome", NullLogger<ChromiumHistoryCollector>.Instance);
            var profile = new BrowserProfileInfo("chrome", "profile-1", "Default", dbPath, true);
            Assert.Equal(3, await collector.CountRemainingAsync(profile, 0));
            Assert.Equal(1, await collector.CountRemainingAsync(profile, 2));

            var result = await collector.CollectIncrementalAsync("dev-1", profile, "gen-1", afterVisitId: 0, batchLimit: 100);

            Assert.True(result.SchemaCompatible);
            Assert.Equal(3, result.ScannedMaxVisitId);
            Assert.Equal(2, result.LocalVisits.Count);
            Assert.Equal(1, result.SkippedNonLocalCount);
            Assert.Equal(0, result.SkippedUnknownSourceCount);

            var local = result.LocalVisits[0];
            Assert.Equal(1, local.VisitId);
            Assert.Equal("https://example.com/local", local.Url);
            Assert.Equal("example.com", local.Domain);
            Assert.Equal(VisitSourceType.Local, local.SourceType);
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task CollectIncremental_MissingRequiredColumns_ReturnsSchemaIncompatible()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hm_test_badschema_{Guid.NewGuid():N}.sqlite");
        try
        {
            await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE visits (id INTEGER PRIMARY KEY); CREATE TABLE urls (id INTEGER PRIMARY KEY);";
                await cmd.ExecuteNonQueryAsync();
            }

            var collector = new ChromiumHistoryCollector("chrome", NullLogger<ChromiumHistoryCollector>.Instance);
            var profile = new BrowserProfileInfo("chrome", "profile-1", "Default", dbPath, true);

            var result = await collector.CollectIncrementalAsync("dev-1", profile, "gen-1", afterVisitId: 0, batchLimit: 100);

            Assert.False(result.SchemaCompatible);
            Assert.Empty(result.LocalVisits);
        }
        finally
        {
            TryDelete(dbPath);
        }
    }

    private static async Task CreateChromiumFixtureAsync(string dbPath)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE urls (id INTEGER PRIMARY KEY, url TEXT NOT NULL, title TEXT);
            CREATE TABLE visits (
                id INTEGER PRIMARY KEY,
                url INTEGER NOT NULL,
                visit_time INTEGER NOT NULL,
                visit_duration INTEGER,
                originator_cache_guid TEXT
            );
            CREATE TABLE visit_source (id INTEGER PRIMARY KEY, source INTEGER NOT NULL);

            INSERT INTO urls (id, url, title) VALUES
                (10, 'https://example.com/local', 'Local Page'),
                (11, 'https://example.com/synced', 'Synced Page'),
                (12, 'https://example.com/unknown', 'Unknown Page');

            INSERT INTO visits (id, url, visit_time, visit_duration, originator_cache_guid) VALUES
                (1, 10, 13380163200000000, 5000000, ''),
                (2, 11, 13380163260000000, 1000000, 'remote-device-guid'),
                (3, 12, 13380163320000000, 2000000, '');

            INSERT INTO visit_source (id, source) VALUES
                (1, 1),
                (2, 0);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private static void TryDelete(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}
