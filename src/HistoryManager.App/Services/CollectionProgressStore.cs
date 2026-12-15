using System.Text.Json;
using HistoryManager.Infrastructure.Sync;

namespace HistoryManager.App.Services;

/// <summary>Non-sensitive progress shared by the collector and the window.</summary>
public sealed class CollectionProgressStore
{
    private readonly string _path;
    private readonly Dictionary<string, int> _runCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _runScanned = new(StringComparer.OrdinalIgnoreCase);
    public CollectionProgressStore(string? path = null)
    {
        var scope = Environment.GetEnvironmentVariable("HM_AGENT_SCOPE");
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HistoryManager",
            string.IsNullOrEmpty(scope) ? "collection-progress.json" : $"collection-progress-{scope}.json");
    }

    public sealed record Entry(string Browser, string ProfileId, int Uploaded, string State, DateTimeOffset UpdatedAt, bool IsInitial = true, long Scanned = 0, long? Total = null, DateTimeOffset? LastSuccess = null);
    private static string Key(string browser, string profileId) => browser + "\n" + profileId;

    public IReadOnlyList<Entry> Read()
    {
        try { return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_path)) ?? []; }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    public IReadOnlyList<Entry> ReadFullSync() => Read().Where(entry => entry.IsInitial).ToList();

    public void Update(ProfileSyncProgress progress)
    {
        var entries = Read().ToList();
        var key = Key(progress.Browser, progress.ProfileId);
        var previous = entries.Find(x => Key(x.Browser, x.ProfileId).Equals(key, StringComparison.OrdinalIgnoreCase));
        var lastSuccess = previous?.LastSuccess ?? (previous?.State == "completed" ? previous.UpdatedAt : (DateTimeOffset?)null);
        if (previous?.State == "completed") previous = null;
        var isInitial = progress.IsInitial || (previous?.IsInitial == true && previous.State != "completed");
        if (!_runCounts.TryGetValue(key, out var lastCount)) lastCount = 0;
        var uploaded = (previous?.Uploaded ?? 0) + Math.Max(0, progress.Uploaded - lastCount);
        _runScanned.TryGetValue(key, out var lastScanned);
        var scanned = (previous?.Scanned ?? 0) + Math.Max(0, progress.Scanned - lastScanned);
        var total = progress.Total.HasValue ? scanned + Math.Max(0, progress.Total.Value - progress.Scanned) : previous?.Total;
        _runCounts[key] = progress.Uploaded;
        _runScanned[key] = progress.Scanned;
        var state = progress.Warning is not null ? "interrupted" : progress.Finished ? (progress.ReachedTip ? "completed" : "waiting") : "syncing";
        entries.RemoveAll(x => Key(x.Browser, x.ProfileId).Equals(key, StringComparison.OrdinalIgnoreCase));
        var now = DateTimeOffset.UtcNow;
        entries.Add(new(progress.Browser, progress.ProfileId, uploaded, state, now, isInitial, scanned, total,
            state == "completed" ? now : lastSuccess));
        if (progress.Finished) { _runCounts.Remove(key); _runScanned.Remove(key); }
        Write(entries);
    }

    public void Interrupt(string browser, string profileId)
    {
        var entries = Read().ToList();
        var index = entries.FindIndex(x => x.Browser.Equals(browser, StringComparison.OrdinalIgnoreCase) && x.ProfileId.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || entries[index].State == "completed") return;
        entries[index] = entries[index] with { State = "interrupted", UpdatedAt = DateTimeOffset.UtcNow };
        _runCounts.Remove(Key(browser, profileId));
        _runScanned.Remove(Key(browser, profileId));
        Write(entries);
    }

    public void Clear()
    {
        _runCounts.Clear();
        _runScanned.Clear();
        try { if (File.Exists(_path)) File.Delete(_path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Write(List<Entry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(entries)); File.Move(temp, _path, overwrite: true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
