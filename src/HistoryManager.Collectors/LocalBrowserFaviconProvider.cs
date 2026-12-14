using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using Microsoft.Data.Sqlite;

namespace HistoryManager.Collectors;

/// <summary>
/// 离线优先读取本机浏览器已缓存的 Favicon SQLite 数据库（Chromium Favicons / Firefox favicons.sqlite）。
/// 通过只读临时快照避免与正在运行的浏览器争抢文件锁。
/// </summary>
public sealed class LocalBrowserFaviconProvider : IBrowserFaviconProvider, IDisposable
{
    private const int MaxIconBytes = 256 * 1024;
    private static readonly TimeSpan SnapshotRefreshInterval = TimeSpan.FromMinutes(10);

    private readonly IBrowserDiscovery _discovery;
    private readonly string _snapshotRoot;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly List<SnapshotEntry> _snapshots = [];
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private bool _disposed;

    public LocalBrowserFaviconProvider(IBrowserDiscovery discovery, string? snapshotRoot = null)
    {
        _discovery = discovery;
        _snapshotRoot = snapshotRoot ?? Path.Combine(Path.GetTempPath(), $"hm_favicon_snapshots_{Environment.ProcessId}");
    }

    public async Task<byte[]?> TryGetFaviconBytesAsync(string domain, string? pageUrl = null, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(domain))
            return null;

        var normalized = domain.Trim().ToLowerInvariant();
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return null;

            if (DateTime.UtcNow - _lastRefreshUtc > SnapshotRefreshInterval)
            {
                await RefreshSnapshotsLockedAsync(ct).ConfigureAwait(false);
            }

            foreach (var snapshot in _snapshots)
            {
                ct.ThrowIfCancellationRequested();
                var bytes = QuerySnapshot(snapshot, normalized, pageUrl);
                if (bytes is { Length: >= 16 and <= MaxIconBytes })
                {
                    return bytes;
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task RefreshSnapshotsLockedAsync(CancellationToken ct)
    {
        _lastRefreshUtc = DateTime.UtcNow;
        ClearSnapshotsLocked();

        IReadOnlyList<BrowserProfileInfo> profiles;
        try
        {
            profiles = await _discovery.DiscoverProfilesAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        Directory.CreateDirectory(_snapshotRoot);
        var index = 0;

        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!profile.IsAccessible || string.IsNullOrWhiteSpace(profile.HistoryFilePath))
                continue;

            var profileDir = Path.GetDirectoryName(profile.HistoryFilePath);
            if (string.IsNullOrWhiteSpace(profileDir))
                continue;

            var isFirefox = profile.Browser.Equals("firefox", StringComparison.OrdinalIgnoreCase);
            var isChromium = profile.Browser.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                             profile.Browser.Equals("edge", StringComparison.OrdinalIgnoreCase) ||
                             profile.Browser.Equals("brave", StringComparison.OrdinalIgnoreCase);

            if (!isFirefox && !isChromium)
                continue;

            var sourceDb = Path.Combine(profileDir, isFirefox ? "favicons.sqlite" : "Favicons");
            if (!File.Exists(sourceDb))
                continue;

            var snapshotPath = Path.Combine(_snapshotRoot, $"fav_{index++}_{Guid.NewGuid():N}.db");
            try
            {
                CopySqliteWithWal(sourceDb, snapshotPath);
                _snapshots.Add(new SnapshotEntry(snapshotPath, isFirefox));
            }
            catch
            {
                TryDeleteSnapshotFiles(snapshotPath);
            }
        }
    }

    private static void CopySqliteWithWal(string sourcePath, string destinationPath)
    {
        using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.CopyTo(dst);
        }

        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = sourcePath + suffix;
            if (!File.Exists(sidecar)) continue;
            try
            {
                using var src = new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = new FileStream(destinationPath + suffix, FileMode.Create, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
            }
            catch
            {
                // Sidecar files are optional when journal mode is DELETE.
            }
        }
    }

    private static byte[]? QuerySnapshot(SnapshotEntry snapshot, string domain, string? pageUrl)
    {
        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = snapshot.Path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };

            using var conn = new SqliteConnection(csb.ToString());
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = snapshot.IsFirefox
                ? """
                  SELECT i.data
                  FROM moz_pages_w_icons p
                  JOIN moz_icons_to_pages m ON m.page_id = p.id
                  JOIN moz_icons i ON i.id = m.icon_id
                  WHERE (
                      (@exactPageUrl <> '' AND p.page_url = @exactPageUrl)
                      OR p.page_url LIKE @httpsPrefix
                      OR p.page_url LIKE @httpPrefix
                      OR p.page_url = @httpsExact
                      OR p.page_url = @httpExact
                      OR p.page_url LIKE @wwwHttpsPrefix
                      OR p.page_url LIKE @wwwHttpPrefix
                  )
                    AND i.data IS NOT NULL
                    AND length(i.data) >= 16
                    AND length(i.data) <= @maxBytes
                  ORDER BY CASE WHEN @exactPageUrl <> '' AND p.page_url = @exactPageUrl THEN 0 ELSE 1 END,
                           i.width DESC
                  LIMIT 1
                  """
                : """
                  SELECT fb.image_data
                  FROM icon_mapping im
                  JOIN favicon_bitmaps fb ON fb.icon_id = im.icon_id
                  WHERE (
                      (@exactPageUrl <> '' AND im.page_url = @exactPageUrl)
                      OR im.page_url LIKE @httpsPrefix
                      OR im.page_url LIKE @httpPrefix
                      OR im.page_url = @httpsExact
                      OR im.page_url = @httpExact
                      OR im.page_url LIKE @wwwHttpsPrefix
                      OR im.page_url LIKE @wwwHttpPrefix
                  )
                    AND fb.image_data IS NOT NULL
                    AND length(fb.image_data) >= 16
                    AND length(fb.image_data) <= @maxBytes
                  ORDER BY CASE WHEN @exactPageUrl <> '' AND im.page_url = @exactPageUrl THEN 0 ELSE 1 END,
                           fb.width DESC, fb.height DESC
                  LIMIT 1
                  """;

            var wwwDomain = domain.StartsWith("www.", StringComparison.Ordinal) ? domain : $"www.{domain}";
            cmd.Parameters.AddWithValue("@exactPageUrl", string.IsNullOrWhiteSpace(pageUrl) ? string.Empty : pageUrl.Trim());
            cmd.Parameters.AddWithValue("@httpsPrefix", $"https://{domain}/%");
            cmd.Parameters.AddWithValue("@httpPrefix", $"http://{domain}/%");
            cmd.Parameters.AddWithValue("@httpsExact", $"https://{domain}");
            cmd.Parameters.AddWithValue("@httpExact", $"http://{domain}");
            cmd.Parameters.AddWithValue("@wwwHttpsPrefix", $"https://{wwwDomain}/%");
            cmd.Parameters.AddWithValue("@wwwHttpPrefix", $"http://{wwwDomain}/%");
            cmd.Parameters.AddWithValue("@maxBytes", MaxIconBytes);

            var result = cmd.ExecuteScalar();
            return result as byte[];
        }
        catch
        {
            return null;
        }
    }

    private void ClearSnapshotsLocked()
    {
        foreach (var s in _snapshots)
        {
            TryDeleteSnapshotFiles(s.Path);
        }
        _snapshots.Clear();
    }

    private static void TryDeleteSnapshotFiles(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                var file = path + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
            catch { /* best-effort */ }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lock.Wait();
        try
        {
            ClearSnapshotsLocked();
            try
            {
                if (Directory.Exists(_snapshotRoot))
                    Directory.Delete(_snapshotRoot, recursive: true);
            }
            catch { /* best-effort */ }
        }
        finally
        {
            _lock.Release();
            _lock.Dispose();
        }
    }

    private sealed record SnapshotEntry(string Path, bool IsFirefox);
}
