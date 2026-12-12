using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;

namespace HistoryManager.App.Services;

public interface IFaviconService
{
    Task<Bitmap?> GetFaviconAsync(string? domain, CancellationToken ct = default);
    (int FileCount, long TotalBytes) GetCacheStats();
    Task<int> ClearCacheAsync(CancellationToken ct = default);
}

/// <summary>
/// Asynchronous website favicon loader with:
/// - Single-flight per-domain deduplication (same domain is never fetched twice concurrently or repeatedly).
/// - In-memory shared Bitmap cache (all rows for the same domain share one Bitmap instance).
/// - Persistent local disk cache under AppData/HistoryManager/favicons.
/// - Concurrency throttling (max 6 concurrent network fetches) and 4-second timeout.
/// </summary>
public sealed class FaviconService : IFaviconService
{
    private const int MaxIconBytes = 256 * 1024;
    private static readonly TimeSpan DiskCacheTtl = TimeSpan.FromDays(30);

    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly SemaphoreSlim _networkThrottle = new(6, 6);
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public FaviconService()
        : this(CreateDefaultHttpClient(), GetDefaultCacheDir())
    {
    }

    public FaviconService(HttpClient httpClient, string cacheDir)
    {
        _httpClient = httpClient;
        _cacheDir = cacheDir;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HistoryManager/1.0");
        return client;
    }

    private static string GetDefaultCacheDir()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "HistoryManager", "favicons");
    }

    public Task<Bitmap?> GetFaviconAsync(string? domain, CancellationToken ct = default)
    {
        var normalized = NormalizeDomain(domain);
        if (normalized is null)
            return Task.FromResult<Bitmap?>(null);

        // Single-flight deduplication: concurrent callers for the same domain share the exact same Task.
        return _cache.GetOrAdd(normalized, d => FetchOrLoadAsync(d));
    }

    private static string? NormalizeDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return null;

        var d = domain.Trim().ToLowerInvariant();
        if (d is "localhost" || d.EndsWith(".local", StringComparison.Ordinal) || !d.Contains('.'))
            return null;
        if (IPAddress.TryParse(d, out _))
            return null;
        if (Uri.CheckHostName(d) != UriHostNameType.Dns)
            return null;

        return d;
    }

    private async Task<Bitmap?> FetchOrLoadAsync(string domain)
    {
        var cachePath = GetCacheFilePath(domain);

        // 1. Try local disk cache first
        var fromDisk = TryLoadFromDisk(cachePath);
        if (fromDisk is not null)
            return fromDisk;

        // 2. Network fetch (throttled)
        await _networkThrottle.WaitAsync().ConfigureAwait(false);
        try
        {
            // Re-check disk in case another process/path wrote it
            var recheck = TryLoadFromDisk(cachePath);
            if (recheck is not null)
                return recheck;

            var candidateUrls = new[]
            {
                $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(domain)}&sz=64",
                $"https://{domain}/favicon.ico"
            };

            foreach (var url in candidateUrls)
            {
                var bytes = await TryDownloadBytesAsync(url).ConfigureAwait(false);
                if (bytes is null || bytes.Length < 16)
                    continue;

                var bitmap = TryDecodeBitmap(bytes);
                if (bitmap is not null)
                {
                    TrySaveToDisk(cachePath, bytes);
                    return bitmap;
                }
            }

            return null;
        }
        finally
        {
            _networkThrottle.Release();
        }
    }

    private async Task<byte[]?> TryDownloadBytesAsync(string url)
    {
        try
        {
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrEmpty(mediaType) &&
                !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (resp.Content.Headers.ContentLength > MaxIconBytes)
                return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return bytes.Length <= MaxIconBytes ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? TryDecodeBitmap(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? TryLoadFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var info = new FileInfo(path);
            if (info.Length < 16 || info.Length > MaxIconBytes || DateTime.UtcNow - info.LastWriteTimeUtc > DiskCacheTtl)
                return null;

            var bytes = File.ReadAllBytes(path);
            return TryDecodeBitmap(bytes);
        }
        catch
        {
            return null;
        }
    }

    private void TrySaveToDisk(string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Non-fatal: disk cache is best-effort
        }
    }

    public (int FileCount, long TotalBytes) GetCacheStats()
    {
        try
        {
            if (!Directory.Exists(_cacheDir))
                return (0, 0);

            var files = Directory.GetFiles(_cacheDir);
            long total = 0;
            foreach (var f in files)
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
            return (files.Length, total);
        }
        catch
        {
            return (0, 0);
        }
    }

    public Task<int> ClearCacheAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            _cache.Clear();
            var removed = 0;
            try
            {
                if (Directory.Exists(_cacheDir))
                {
                    foreach (var f in Directory.GetFiles(_cacheDir))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            File.Delete(f);
                            removed++;
                        }
                        catch { }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
            return removed;
        }, ct);
    }

    private string GetCacheFilePath(string domain)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(domain))).ToLowerInvariant();
        return Path.Combine(_cacheDir, $"{hash}.ico");
    }
}
