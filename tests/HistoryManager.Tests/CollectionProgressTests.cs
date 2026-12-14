using HistoryManager.App.Services;
using HistoryManager.Infrastructure.Sync;
using Xunit;

namespace HistoryManager.Tests;

public class CollectionProgressTests
{
    [Fact]
    public void FailedScanPreservesLastSuccessfulTimeAcrossRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm-progress-{Guid.NewGuid():N}.json");
        try
        {
            var store = new CollectionProgressStore(path);
            store.Update(new("chrome", "Default", false, 0, true, true));
            var success = Assert.Single(store.Read()).LastSuccess;
            Assert.NotNull(success);
            store.Update(new("chrome", "Default", false, 0, false, false));
            store.Interrupt("chrome", "Default");
            Assert.Equal(success, Assert.Single(new CollectionProgressStore(path).Read()).LastSuccess);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void DisplayedProgressIncludesFullSyncOnly()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm-progress-{Guid.NewGuid():N}.json");
        try
        {
            var store = new CollectionProgressStore(path);
            store.Update(new("chrome", "Default", true, 2, false, false));
            store.Update(new("safari", "Default", false, 3, false, false));
            Assert.Equal(2, store.Read().Count);
            Assert.Equal("chrome", Assert.Single(store.ReadFullSync()).Browser);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void InitialSyncProgressSurvivesBatchesAndRetryWithoutDoubleCounting()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm-progress-{Guid.NewGuid():N}.json");
        try
        {
            var store = new CollectionProgressStore(path);
            store.Update(new("chrome", "Default", true, 0, false, false));
            store.Update(new("chrome", "Default", true, 200, false, false, Scanned: 250, Total: 1000));
            store.Update(new("chrome", "Default", true, 200, true, false, Scanned: 250, Total: 1000));
            Assert.Equal("waiting", Assert.Single(store.Read()).State);
            Assert.Equal(250, Assert.Single(store.Read()).Scanned);
            Assert.Equal(1000, Assert.Single(store.Read()).Total);
            store = new CollectionProgressStore(path);
            store.Update(new("chrome", "Default", false, 0, false, false));
            store.Update(new("chrome", "Default", false, 40, false, false, Scanned: 50, Total: 750));
            store.Interrupt("chrome", "Default");
            Assert.Equal(240, Assert.Single(store.Read()).Uploaded);
            Assert.Equal(300, Assert.Single(store.Read()).Scanned);
            Assert.Equal(1000, Assert.Single(store.Read()).Total);
            Assert.Equal("interrupted", Assert.Single(store.Read()).State);
            store.Update(new("chrome", "Default", false, 0, false, false));
            store.Update(new("chrome", "Default", false, 10, true, true));
            var completed = Assert.Single(store.Read());
            Assert.Equal(250, completed.Uploaded);
            Assert.Equal("completed", completed.State);
            store.Update(new("chrome", "Default", false, 12, true, true));
            Assert.Equal(12, Assert.Single(store.Read()).Uploaded);
            Assert.False(Assert.Single(store.Read()).IsInitial);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void ExistingProfileReportsIncrementalSync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hm-progress-{Guid.NewGuid():N}.json");
        try
        {
            var store = new CollectionProgressStore(path);
            store.Update(new("safari", "Default", false, 3, true, true));
            var entry = Assert.Single(store.Read());
            Assert.False(entry.IsInitial);
            Assert.Equal(3, entry.Uploaded);
            Assert.Equal("completed", entry.State);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
