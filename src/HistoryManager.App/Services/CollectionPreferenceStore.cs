using System.Text.Json;

namespace HistoryManager.App.Services;

/// <summary>Stores the collection switch separately from concurrently updated connection settings.</summary>
public sealed class CollectionPreferenceStore
{
    private readonly string _path;
    public CollectionPreferenceStore(string? path = null) => _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HistoryManager", "collection-preference.json");

    private sealed record Preference(bool Enabled);

    public async Task<bool> ReadEnabledAsync(CancellationToken ct = default)
    {
        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, true);
            var preference = await JsonSerializer.DeserializeAsync<Preference>(stream, cancellationToken: ct).ConfigureAwait(false);
            return preference?.Enabled ?? throw new InvalidDataException("Invalid collection preference.");
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    public async Task WriteEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await JsonSerializer.SerializeAsync(stream, new Preference(enabled), cancellationToken: ct).ConfigureAwait(false);
            File.Move(temp, _path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
