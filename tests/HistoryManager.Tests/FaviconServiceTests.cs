using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Avalonia.Headless.XUnit;
using HistoryManager.App.Services;
using HistoryManager.Collectors;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HistoryManager.Tests;

public sealed class FaviconServiceTests
{
    // 最小有效 1x1 PNG 字节
    private static readonly byte[] SamplePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [AvaloniaFact]
    public async Task LocalBrowserFaviconsHitWithoutNetworkAndAvoidFalseHostMatch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hm_fav_local_{Guid.NewGuid():N}");
        var profileDir = Path.Combine(tempDir, "Profile");
        var cacheDir = Path.Combine(tempDir, "Cache");
        var snapshotDir = Path.Combine(tempDir, "Snapshots");
        Directory.CreateDirectory(profileDir);

        try
        {
            var historyPath = Path.Combine(profileDir, "History");
            await File.WriteAllTextAsync(historyPath, string.Empty);

            var faviconsDb = Path.Combine(profileDir, "Favicons");
            using (var conn = new SqliteConnection($"Data Source={faviconsDb}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE icon_mapping (id INTEGER PRIMARY KEY, page_url TEXT NOT NULL, icon_id INTEGER NOT NULL);
                    CREATE TABLE favicon_bitmaps (id INTEGER PRIMARY KEY, icon_id INTEGER NOT NULL, image_data BLOB, width INTEGER, height INTEGER);
                    INSERT INTO icon_mapping (id, page_url, icon_id) VALUES
                        (1, 'https://console.cloud.tencent.com/cns/detail/withqq.com/records', 10),
                        (2, 'https://withqq.com/?a', 20);
                    INSERT INTO favicon_bitmaps (id, icon_id, image_data, width, height) VALUES
                        (1, 10, @wrongData, 64, 64),
                        (2, 20, @rightData, 32, 32);
                    """;
                cmd.Parameters.AddWithValue("@wrongData", new byte[32]); // 非法图片字节，若误匹配会解码失败
                cmd.Parameters.AddWithValue("@rightData", SamplePng);
                cmd.ExecuteNonQuery();
            }

            var networkCalls = 0;
            using var http = new HttpClient(new StubHttpHandler(_ =>
            {
                networkCalls++;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var discovery = new StaticDiscovery([new BrowserProfileInfo("chrome", "Default", "Default", historyPath, true)]);
            using var localProvider = new LocalBrowserFaviconProvider(discovery, snapshotDir);
            var service = new FaviconService(http, cacheDir, localProvider);

            var bitmap = await service.GetFaviconAsync("withqq.com");
            Assert.NotNull(bitmap);
            Assert.Equal(0, networkCalls);
            Assert.Equal(1, service.GetCacheStats().FileCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task FallbackSvgFaviconRasterizesAndCachesWithoutFetchingHtmlPage()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hm_fav_svg_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempDir, "Cache");

        try
        {
            const string withqqSvg =
                "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24'><rect width='24' height='24' rx='7' fill='#146cf5'/><g fill='none' stroke='white' stroke-width='1.8' stroke-linecap='round' stroke-linejoin='round'><path d='M5 4.5h10.5A3.5 3.5 0 0 1 19 8v11H8a3 3 0 0 1-3-3z'/><path d='M8 19a3 3 0 0 1 0-6h11M9 8h6M9 10.5h5'/></g></svg>";

            var requestedUrls = new List<string>();
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                requestedUrls.Add(url);
                if (url == "https://withqq.com/favicon.ico")
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (url.StartsWith("https://api.xinac.net/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(withqqSvg, Encoding.UTF8, "image/svg+xml")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var service = new FaviconService(http, cacheDir);
            var bitmap = await service.GetFaviconAsync("withqq.com", "https://withqq.com/?a");

            Assert.NotNull(bitmap);
            Assert.Contains("https://withqq.com/favicon.ico", requestedUrls);
            Assert.DoesNotContain("https://withqq.com/", requestedUrls);
            Assert.DoesNotContain(requestedUrls, u => u.Contains("?a", StringComparison.Ordinal));
            Assert.Equal(1, service.GetCacheStats().FileCount);

            var cachedFile = Assert.Single(Directory.GetFiles(cacheDir, "*.ico"));
            using var decodedPng = SkiaSharp.SKBitmap.Decode(cachedFile);
            Assert.NotNull(decodedPng);
            Assert.Equal(48, decodedPng!.Width);
            Assert.Equal(48, decodedPng.Height);

            // 新实例应直接命中磁盘 PNG 缓存，不再发网络请求
            requestedUrls.Clear();
            var service2 = new FaviconService(http, cacheDir);
            var cached = await service2.GetFaviconAsync("withqq.com");
            Assert.NotNull(cached);
            Assert.Empty(requestedUrls);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task UnreachableHostSkipsHtmlProbeAndWritesNegativeCache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hm_fav_miss_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempDir, "Cache");

        try
        {
            var requestedUrls = new List<string>();
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                requestedUrls.Add(url);
                if (url.StartsWith("https://dead-example.invalid/", StringComparison.Ordinal))
                    throw new HttpRequestException("Simulated timeout");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var service1 = new FaviconService(http, cacheDir);
            var first = await service1.GetFaviconAsync("dead-example.invalid");
            Assert.Null(first);
            Assert.Contains("https://dead-example.invalid/favicon.ico", requestedUrls);
            Assert.DoesNotContain("https://dead-example.invalid/", requestedUrls);

            // 新实例命中 24 小时负缓存，不再触发任何网络请求
            requestedUrls.Clear();
            var service2 = new FaviconService(http, cacheDir);
            var second = await service2.GetFaviconAsync("dead-example.invalid");
            Assert.Null(second);
            Assert.Empty(requestedUrls);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task EmptyDirectIconContinuesToNextFallbackSource()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hm_fav_empty_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempDir, "Cache");

        try
        {
            var requestedUrls = new List<string>();
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                requestedUrls.Add(url);
                if (url == "https://empty-ico.example.com/favicon.ico")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent([]) { Headers = { ContentType = new MediaTypeHeaderValue("image/x-icon") } }
                    };
                }
                if (url == "https://empty-ico.example.com/")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("<html><head><link rel=\"shortcut icon\" href=\"favicon.ico\"></head></html>", Encoding.UTF8, "text/html")
                    };
                }
                if (url.StartsWith("https://api.xinac.net/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (url.StartsWith("https://toolb.cn/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(SamplePng) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var service = new FaviconService(http, cacheDir);
            var bitmap = await service.GetFaviconAsync("empty-ico.example.com");

            Assert.NotNull(bitmap);
            Assert.Contains("https://empty-ico.example.com/favicon.ico", requestedUrls);
            Assert.Contains(requestedUrls, u => u.StartsWith("https://api.xinac.net/", StringComparison.Ordinal));
            Assert.Contains(requestedUrls, u => u.StartsWith("https://toolb.cn/", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task NetworkProbeNeverRequestsAnyHtmlPage()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hm_fav_subpath_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempDir, "Cache");

        try
        {
            var requestedUrls = new List<string>();
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                requestedUrls.Add(url);
                if (url == "https://subapp.example.com/favicon.ico")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent([]) { Headers = { ContentType = new MediaTypeHeaderValue("image/x-icon") } }
                    };
                }
                if (url.StartsWith("https://toolb.cn/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(SamplePng) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var service = new FaviconService(http, cacheDir);
            var bitmap = await service.GetFaviconAsync(
                "subapp.example.com",
                pageUrl: "https://subapp.example.com/portal/orders/cancel?token=secret#top");

            Assert.NotNull(bitmap);
            Assert.Contains("https://subapp.example.com/favicon.ico", requestedUrls);
            Assert.Contains("https://subapp.example.com/portal/favicon.ico", requestedUrls);
            Assert.Contains("https://subapp.example.com/portal/orders/favicon.ico", requestedUrls);
            Assert.DoesNotContain("https://subapp.example.com/", requestedUrls);
            Assert.DoesNotContain(requestedUrls, u => u.Contains("token=secret", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task DirectFaviconWalksSubpathDirectoriesBeforeFallingBack()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hm_fav_walk_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempDir, "Cache");

        try
        {
            var requestedUrls = new List<string>();
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                requestedUrls.Add(url);
                if (url == "https://scp-admin.example.com/favicon.ico")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent([]) { Headers = { ContentType = new MediaTypeHeaderValue("image/x-icon") } }
                    };
                }
                if (url == "https://scp-admin.example.com/ui-sd-pc/favicon.ico")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(SamplePng) { Headers = { ContentType = new MediaTypeHeaderValue("image/x-icon") } }
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var service = new FaviconService(http, cacheDir);
            var bitmap = await service.GetFaviconAsync(
                "scp-admin.example.com",
                pageUrl: "https://scp-admin.example.com/ui-sd-pc/#/business/order/detail");

            Assert.NotNull(bitmap);
            Assert.Equal(
                [
                    "https://scp-admin.example.com/favicon.ico",
                    "https://scp-admin.example.com/ui-sd-pc/favicon.ico"
                ],
                requestedUrls);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { /* ignore */ }
    }

    private sealed class StaticDiscovery(IReadOnlyList<BrowserProfileInfo> profiles) : IBrowserDiscovery
    {
        public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default) =>
            Task.FromResult(profiles);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
