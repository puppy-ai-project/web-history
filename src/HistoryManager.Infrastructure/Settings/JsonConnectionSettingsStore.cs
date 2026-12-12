using System.Text.Json;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.Infrastructure.Settings;

/// <summary>
/// Persists non-secret connection settings (Turso URL, installation UUID, device name)
/// to a local JSON file. Secrets (Auth Token, encryption keys) are NEVER stored here.
/// </summary>
public sealed class JsonConnectionSettingsStore : IConnectionSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public JsonConnectionSettingsStore()
        : this(GetDefaultSettingsPath())
    {
    }

    public JsonConnectionSettingsStore(string filePath)
    {
        _filePath = filePath;
    }

    public static string GetDefaultSettingsPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "HistoryManager", "settings.json");
    }

    public async Task<ConnectionSettings> LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
                return new ConnectionSettings(null);

            try
            {
                await using var stream = File.OpenRead(_filePath);
                var settings = await JsonSerializer.DeserializeAsync<ConnectionSettings>(stream, JsonOptions, ct).ConfigureAwait(false);
                return settings ?? new ConnectionSettings(null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return new ConnectionSettings(null);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(ConnectionSettings settings, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = _filePath + ".tmp";
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, ct).ConfigureAwait(false);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            _ioLock.Release();
        }
    }
}
