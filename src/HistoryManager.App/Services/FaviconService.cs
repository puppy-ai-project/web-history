using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.App.Services;

public interface IFaviconService
{
    Task<Bitmap?> GetFaviconAsync(string? domain, string? pageUrl = null, CancellationToken ct = default);
    (int FileCount, long TotalBytes) GetCacheStats();
    Task<int> ClearCacheAsync(CancellationToken ct = default);
}

/// <summary>
/// 极速离线优先的网站 Favicon 加载服务（四级降级策略，绝不请求任何网页 HTML）：
/// 1. 内存单飞去重 + 本地磁盘缓存（30 天 TTL）与失败负缓存（24 小时 TTL）。
/// 2. 本机浏览器本地 Favicons 数据库（Chrome/Edge/Brave/Firefox，零网络开销，支持按原 URL 离线精确匹配）。
/// 3. 站点静态 favicon.ico 逐级直连（https://{domain}/favicon.ico → 逐级子目录 /seg1/favicon.ico → ...，最多 3 级子目录）。
/// 4. 国内外公开 Favicon 聚合服务兜底（支持 SVG 光栅化，自动过滤默认地球占位图）。
/// </summary>
public sealed class FaviconService : IFaviconService
{
    private const int MaxIconBytes = 256 * 1024;
    private const int MaxDirectSubpathDepth = 3;
    private static readonly TimeSpan DiskCacheTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromHours(24);

    // 第三方聚合接口在找不到真实图标时仍可能返回 HTTP 200 的默认占位图指纹；
    // 命中这些指纹时视为当前源查询失败，继续降级到下一个来源。
    private static readonly HashSet<string> KnownPlaceholderSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        "fe8033d04a82150cb1d1f825ab353785344f1c0fa9871bd6fd73e231c68dea03", // api.xinac.net 默认黑地球
        "e5db88ea2322863ca17817b99d60006c625a31cff0dad49cf05d3c6d16a75c17", // DuckDuckGo 默认地球
        "59bfe9bc385ad69f50793ce4a53397316d7a875a7148a63c16df9b674c6cda64"  // Google s2 默认地球
    };

    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly IBrowserFaviconProvider? _localBrowserFavicons;
    private readonly SemaphoreSlim _networkThrottle = new(6, 6);
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public FaviconService(IBrowserFaviconProvider? localBrowserFavicons = null)
        : this(CreateDefaultHttpClient(), GetDefaultCacheDir(), localBrowserFavicons)
    {
    }

    public FaviconService(HttpClient httpClient, string cacheDir, IBrowserFaviconProvider? localBrowserFavicons = null)
    {
        _httpClient = httpClient;
        _cacheDir = cacheDir;
        _localBrowserFavicons = localBrowserFavicons;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(3)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 HistoryManager/1.0");
        return client;
    }

    private static string GetDefaultCacheDir()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "HistoryManager", "favicons");
    }

    public Task<Bitmap?> GetFaviconAsync(string? domain, string? pageUrl = null, CancellationToken ct = default)
    {
        var normalized = NormalizeDomain(domain);
        if (normalized is null)
            return Task.FromResult<Bitmap?>(null);

        // Single-flight deduplication: concurrent callers for the same domain share the exact same Task.
        return _cache.GetOrAdd(normalized, d => FetchOrLoadAsync(d, pageUrl));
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

    private async Task<Bitmap?> FetchOrLoadAsync(string domain, string? pageUrl)
    {
        var cachePath = GetCacheFilePath(domain);
        var missPath = GetMissMarkerPath(domain);

        // L1: 本地磁盘缓存 & 失败负缓存
        var fromDisk = TryLoadFromDisk(cachePath);
        if (fromDisk is not null)
            return fromDisk;

        if (IsNegativeCacheFresh(missPath))
            return null;

        // L2: 本机浏览器本地 Favicons 数据库（零网络开销，支持按原 URL 离线精确匹配）
        if (_localBrowserFavicons is not null)
        {
            try
            {
                var localBytes = await _localBrowserFavicons.TryGetFaviconBytesAsync(domain, pageUrl).ConfigureAwait(false);
                var localIcon = await DecodeAndCacheAsync(localBytes, mediaType: null, cachePath, missPath).ConfigureAwait(false);
                if (localIcon is not null)
                    return localIcon;
            }
            catch
            {
                // Non-fatal: continue to network fallback
            }
        }

        // L3 & L4: 网络获取（并发限流）
        await _networkThrottle.WaitAsync().ConfigureAwait(false);
        try
        {
            var recheck = TryLoadFromDisk(cachePath);
            if (recheck is not null)
                return recheck;

            // L3: 站点静态 favicon.ico 逐级直连（根路径 -> 各级子目录，绝不请求任何网页 HTML）
            foreach (var directUrl in BuildDirectFaviconUrls(domain, pageUrl))
            {
                var downloaded = await TryDownloadWithStatusAsync(directUrl).ConfigureAwait(false);
                if (!downloaded.HostReachable)
                    break;

                if (downloaded.Bytes is null)
                    continue;

                var icon = await DecodeAndCacheAsync(downloaded.Bytes, downloaded.MediaType, cachePath, missPath).ConfigureAwait(false);
                if (icon is not null)
                    return icon;
            }

            // L4: 国内外公开 Favicon 聚合服务兜底
            var fallbackUrls = new[]
            {
                $"https://api.xinac.net/icon/?url={Uri.EscapeDataString($"https://{domain}")}",
                $"https://toolb.cn/favicon/{Uri.EscapeDataString(domain)}",
                $"https://icons.duckduckgo.com/ip3/{Uri.EscapeDataString(domain)}.ico",
                $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(domain)}&sz=64"
            };

            foreach (var url in fallbackUrls)
            {
                var downloaded = await TryDownloadWithStatusAsync(url).ConfigureAwait(false);
                if (downloaded.Bytes is null)
                    continue;

                var bitmap = await DecodeAndCacheAsync(downloaded.Bytes, downloaded.MediaType, cachePath, missPath).ConfigureAwait(false);
                if (bitmap is not null)
                    return bitmap;
            }

            TryWriteMissMarker(missPath);
            return null;
        }
        finally
        {
            _networkThrottle.Release();
        }
    }

    internal static IReadOnlyList<string> BuildDirectFaviconUrls(string domain, string? pageUrl)
    {
        var urls = new List<string> { $"https://{domain}/favicon.ico" };

        if (string.IsNullOrWhiteSpace(pageUrl) ||
            !Uri.TryCreate(pageUrl.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("https" or "http") ||
            !parsed.Host.Equals(domain, StringComparison.OrdinalIgnoreCase))
        {
            return urls;
        }

        var path = parsed.AbsolutePath;
        if (string.IsNullOrWhiteSpace(path) || path == "/")
            return urls;

        var rawSegments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
            return urls;

        var endsWithSlash = path.EndsWith('/');
        var dirCount = rawSegments.Length;
        // 若末尾不以 '/' 结尾且包含扩展名（如 index.html），忽略文件名段，仅保留目录段
        if (!endsWithSlash && rawSegments[^1].Contains('.'))
        {
            dirCount--;
        }

        var maxDepth = Math.Min(dirCount, MaxDirectSubpathDepth);
        var prefix = new StringBuilder();
        for (var i = 0; i < maxDepth; i++)
        {
            prefix.Append('/').Append(rawSegments[i]);
            urls.Add($"https://{domain}{prefix}/favicon.ico");
        }

        return urls;
    }

    private async Task<DownloadResult> TryDownloadWithStatusAsync(string url)
    {
        try
        {
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new DownloadResult(null, null, HostReachable: true);

            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrEmpty(mediaType) &&
                !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                return new DownloadResult(null, mediaType, HostReachable: true);
            }

            if (resp.Content.Headers.ContentLength > MaxIconBytes)
                return new DownloadResult(null, mediaType, HostReachable: true);

            var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return bytes.Length is >= 16 and <= MaxIconBytes
                ? new DownloadResult(bytes, mediaType, HostReachable: true)
                : new DownloadResult(null, mediaType, HostReachable: true);
        }
        catch
        {
            return new DownloadResult(null, null, HostReachable: false);
        }
    }

    private async Task<Bitmap?> DecodeAndCacheAsync(byte[]? bytes, string? mediaType, string cachePath, string missPath)
    {
        if (bytes is null || bytes.Length < 16)
            return null;

        if (IsKnownPlaceholder(bytes))
            return null;

        byte[] finalBytes = bytes;
        if (SimpleSvgRasterizer.LooksLikeSvg(mediaType, bytes))
        {
            var svgText = Encoding.UTF8.GetString(bytes);
            var pngBytes = await SimpleSvgRasterizer.TryRasterizeToPngAsync(svgText).ConfigureAwait(false);
            if (pngBytes is null || pngBytes.Length < 16)
                return null;
            finalBytes = pngBytes;
        }

        var bitmap = TryDecodeBitmap(finalBytes);
        if (bitmap is not null)
        {
            TryDeleteFile(missPath);
            TrySaveToDisk(cachePath, finalBytes);
        }
        return bitmap;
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
            if (IsKnownPlaceholder(bytes))
            {
                TryDeleteFile(path);
                return null;
            }
            return TryDecodeBitmap(bytes);
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsKnownPlaceholder(byte[] bytes)
    {
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        return KnownPlaceholderSha256.Contains(hash);
    }

    private static bool IsNegativeCacheFresh(string missPath)
    {
        try
        {
            if (!File.Exists(missPath))
                return false;

            var info = new FileInfo(missPath);
            return DateTime.UtcNow - info.LastWriteTimeUtc <= NegativeCacheTtl;
        }
        catch
        {
            return false;
        }
    }

    private void TryWriteMissMarker(string missPath)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            File.WriteAllText(missPath, string.Empty);
        }
        catch
        {
            // Best-effort negative cache
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* ignore */ }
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

            var files = Directory.GetFiles(_cacheDir, "*.ico");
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
                            if (f.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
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

    private string GetMissMarkerPath(string domain)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(domain))).ToLowerInvariant();
        return Path.Combine(_cacheDir, $"{hash}.miss");
    }

    private readonly record struct DownloadResult(byte[]? Bytes, string? MediaType, bool HostReachable);
}
