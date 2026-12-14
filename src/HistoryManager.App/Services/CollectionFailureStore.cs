using System.Text.Json;

namespace HistoryManager.App.Services;

/// <summary>Non-sensitive last failure, shared between the agent and the UI.</summary>
public sealed class CollectionFailureStore
{
    private readonly string _path;
    public CollectionFailureStore(string? path = null) => _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HistoryManager", "collection-failure.json");
    public sealed record Failure(string Message, DateTimeOffset Time, string? Category = null);

    public async Task<Failure?> ReadAsync(CancellationToken ct = default)
    {
        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, true);
            return await JsonSerializer.DeserializeAsync<Failure>(stream, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    public async Task WriteAsync(string message, CancellationToken ct = default, string? category = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await JsonSerializer.SerializeAsync(stream, new Failure(message, DateTimeOffset.Now, category), cancellationToken: ct).ConfigureAwait(false);
            File.Move(temp, _path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Clear() { if (File.Exists(_path)) File.Delete(_path); }
}
