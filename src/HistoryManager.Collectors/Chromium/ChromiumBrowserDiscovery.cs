using System.Text.Json.Nodes;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;

namespace HistoryManager.Collectors.Chromium;

/// <summary>
/// Discovers Chrome and Edge profiles on macOS and Windows using Path APIs.
/// Reads 'Local State' metadata when available to resolve friendly profile names.
/// </summary>
public sealed class ChromiumBrowserDiscovery : IBrowserDiscovery
{
    private readonly IReadOnlyList<(string Browser, string UserDataDir)> _roots;

    public ChromiumBrowserDiscovery()
        : this(GetDefaultRoots())
    {
    }

    public ChromiumBrowserDiscovery(IReadOnlyList<(string Browser, string UserDataDir)> roots)
    {
        _roots = roots;
    }

    public static IReadOnlyList<(string Browser, string UserDataDir)> GetDefaultRoots()
    {
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var appSupport = Path.Combine(home, "Library", "Application Support");
            return
            [
                ("chrome", Path.Combine(appSupport, "Google", "Chrome")),
                ("edge", Path.Combine(appSupport, "Microsoft Edge")),
                ("brave", Path.Combine(appSupport, "BraveSoftware", "Brave-Browser"))
            ];
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return
            [
                ("chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data")),
                ("edge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data")),
                ("brave", Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"))
            ];
        }

        return [];
    }

    public Task<IReadOnlyList<BrowserProfileInfo>> DiscoverProfilesAsync(CancellationToken ct = default)
    {
        var results = new List<BrowserProfileInfo>();

        foreach (var (browser, userDataDir) in _roots)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(userDataDir))
                continue;

            var displayNames = ReadLocalStateProfileNames(Path.Combine(userDataDir, "Local State"));

            var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var d in Directory.EnumerateDirectories(userDataDir))
                {
                    candidateDirs.Add(d);
                }
            }
            catch (UnauthorizedAccessException)
            {
                results.Add(new BrowserProfileInfo(browser, "__inaccessible__", browser,
                    userDataDir, false, "无权限读取浏览器配置目录"));
                continue;
            }
            catch (IOException)
            {
                // Fallback to probing well-known profile folder names directly
                candidateDirs.Add(Path.Combine(userDataDir, "Default"));
                for (var i = 1; i <= 10; i++)
                {
                    candidateDirs.Add(Path.Combine(userDataDir, $"Profile {i}"));
                }
            }

            foreach (var dir in candidateDirs)
            {
                ct.ThrowIfCancellationRequested();
                var historyPath = Path.Combine(dir, "History");
                if (!File.Exists(historyPath))
                    continue;

                var dirName = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(dirName))
                    continue;

                var displayName = displayNames.TryGetValue(dirName, out var friendly) && !string.IsNullOrWhiteSpace(friendly)
                    ? friendly
                    : dirName;

                var (accessible, reason) = CheckReadable(historyPath);
                results.Add(new BrowserProfileInfo(
                    Browser: browser,
                    ProfileId: dirName,
                    DisplayName: displayName,
                    HistoryFilePath: historyPath,
                    IsAccessible: accessible,
                    InaccessibleReason: reason));
            }
        }

        return Task.FromResult<IReadOnlyList<BrowserProfileInfo>>(results);
    }

    private static Dictionary<string, string> ReadLocalStateProfileNames(string localStatePath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(localStatePath))
            return map;

        try
        {
            var json = File.ReadAllText(localStatePath);
            var root = JsonNode.Parse(json) as JsonObject;
            if (root?["profile"]?["info_cache"] is not JsonObject infoCache)
                return map;

            foreach (var kvp in infoCache)
            {
                var name = kvp.Value?["name"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    map[kvp.Key] = name;
                }
            }
        }
        catch
        {
            // Local State is optional metadata; fall back to folder name.
        }

        return map;
    }

    private static (bool Accessible, string? Reason) CheckReadable(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return (true, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "无读取权限");
        }
        catch (IOException)
        {
            // Browser is running and holds a file lock; this is NOT a macOS permission error.
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
