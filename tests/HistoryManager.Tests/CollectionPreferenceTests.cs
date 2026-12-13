using HistoryManager.App.Services;
using Xunit;

namespace HistoryManager.Tests;

public class CollectionPreferenceTests
{
    [Fact]
    public async Task PreferenceSurvivesNewInstanceAndCanBeChanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "preference.json");
            var first = new CollectionPreferenceStore(path);
            Assert.True(await first.ReadEnabledAsync());
            await first.WriteEnabledAsync(false);
            var restarted = new CollectionPreferenceStore(path);
            Assert.False(await restarted.ReadEnabledAsync());
            await restarted.WriteEnabledAsync(true);
            Assert.True(await first.ReadEnabledAsync());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LastFailurePersistsUntilCleared()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "failure.json");
            var store = new CollectionFailureStore(path);
            await store.WriteAsync("first");
            await store.WriteAsync("last");
            Assert.Equal("last", (await new CollectionFailureStore(path).ReadAsync())?.Message);
            store.Clear();
            Assert.Null(await store.ReadAsync());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
