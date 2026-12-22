using HistoryManager.Collectors.Chromium;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HistoryManager.Tests;

public sealed class ChromiumCollectorTests
{
    [Theory]
    [InlineData("DELETE FROM visits WHERE id=3", false, 3)]
    [InlineData("DELETE FROM visits", true, 0)]
    [InlineData("DELETE FROM visits; INSERT INTO visits VALUES(1,10,13380163330000000,0,'')", true, 1)]
    [InlineData("UPDATE visits SET visit_time=visit_time+1 WHERE id=3", true, 3)]
    [InlineData("UPDATE urls SET url='https://changed.example' WHERE id=12; INSERT INTO visits VALUES(4,10,13380163330000000,0,'')", true, 4)]
    [InlineData("UPDATE urls SET title='changed'; INSERT INTO visits VALUES(4,10,13380163330000000,0,'')", false, 4)]
    public async Task DetectsReusedIdsWithoutResettingOnPruning(string sql, bool reset, long expectedId)
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm_reset_{Guid.NewGuid():N}.sqlite");
        try
        {
            await CreateChromiumFixtureAsync(path);
            var profile = new BrowserProfileInfo("chrome", "p", "test", path, true);
            var collector = new ChromiumHistoryCollector("chrome", NullLogger<ChromiumHistoryCollector>.Instance);
            var first = await collector.CollectIncrementalAsync("d", profile, "g", 0, 200);
            Assert.Equal(64, first.LatestAnchor!.Fingerprint!.Length);
            await using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            await writer.OpenAsync();
            await using var cmd = writer.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
            var next = await collector.CollectIncrementalAsync("d", profile, "g", 3, 200, previousAnchor: first.LatestAnchor);
            Assert.Equal(reset, next.ResetGeneration != null);
            Assert.Equal(expectedId, next.ScannedMaxVisitId);
            if (reset && expectedId > 0)
            {
                Assert.Equal(expectedId == 1 ? 1 : expectedId - 1, next.LocalVisits.Count);
                Assert.All(next.LocalVisits, visit => Assert.Equal(next.ResetGeneration, visit.DatabaseGeneration));
                Assert.NotEqual(first.LocalVisits[0].Id, next.LocalVisits[0].Id);
            }
            else if (expectedId > 3)
            {
                var added = Assert.Single(next.LocalVisits);
                Assert.Equal(4, added.VisitId);
                Assert.Equal("g", added.DatabaseGeneration);
            }
            else Assert.Empty(next.LocalVisits);
        }
        finally
        {
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [Fact]
    public async Task IncrementalReadSeesNewWalCommitButNotUncommittedRows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm_wal_{Guid.NewGuid():N}.sqlite");
        try
        {
            await CreateChromiumFixtureAsync(path);
            await using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            await writer.OpenAsync();
            var profile = new BrowserProfileInfo("chrome", "p", "test", path, true);
            var collector = new ChromiumHistoryCollector("chrome", NullLogger<ChromiumHistoryCollector>.Instance);
            await using var cmd = writer.CreateCommand();
            cmd.CommandText = """
                PRAGMA wal_autocheckpoint=0;
                BEGIN IMMEDIATE;
                INSERT INTO visits VALUES (4, 10, 13380163330000000, 0, '');
                INSERT INTO visit_source VALUES (4, 1);
                """;
            await cmd.ExecuteNonQueryAsync();
            Assert.Equal(0, await collector.CountRemainingAsync(profile, 3));
            var before = await collector.CollectIncrementalAsync("d", profile, "g", 3, 200);
            Assert.Empty(before.LocalVisits);
            Assert.Equal(3, before.ScannedMaxVisitId);

            cmd.CommandText = "COMMIT";
            await cmd.ExecuteNonQueryAsync();
            Assert.True(new FileInfo(path + "-wal").Length > 0);
            Assert.Equal(1, await collector.CountRemainingAsync(profile, 3));
            var after = await collector.CollectIncrementalAsync("d", profile, "g", 3, 200);
            Assert.Equal(4, Assert.Single(after.LocalVisits).VisitId);
            var next = await collector.CollectIncrementalAsync("d", profile, "g", after.ScannedMaxVisitId, 200);
            Assert.Empty(next.LocalVisits);
        }
        finally
        {
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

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
            Assert.Equal("Local Page", local.Title);
            var legacy = local with { Title = "\u200B\u2063旧标题\uFEFF" };
            Assert.Equal("旧标题", new HistoryManager.App.ViewModels.VisitItemViewModel(legacy, "test").Title);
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

    internal static async Task CreateChromiumFixtureAsync(string dbPath)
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
                (10, 'https://example.com/local', char(8203,8291) || 'Local Page' || char(65279)),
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
