using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HistoryManager.App.Services;

public enum AppUpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    NoRelease,
    Available,
    Downloading,
    Downloaded,
    Installing,
    Failed
}

public sealed record UpdateProgressSnapshot(
    long BytesReceived,
    long TotalBytes,
    double BytesPerSecond)
{
    public double? Fraction => TotalBytes > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes, 0.0, 1.0)
        : null;
}

public sealed record UpdateStateSnapshot(
    AppUpdateStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    Uri? DownloadUrl = null,
    Uri? ReleasePageUrl = null,
    string? AssetFileName = null,
    UpdateProgressSnapshot? Progress = null,
    string? DownloadedFilePath = null,
    string? ErrorMessage = null);

public interface IAppUpdateService
{
    string CurrentVersion { get; }
    string RepositorySlug { get; }
    UpdateStateSnapshot CurrentState { get; }
    event Action<UpdateStateSnapshot>? StateChanged;

    Task CheckForUpdatesAsync(CancellationToken ct = default);
    Task CheckForUpdatesBackgroundAsync(CancellationToken ct = default);
    void StartPeriodicChecks(TimeSpan? interval = null);
    Task StartDownloadAsync(CancellationToken ct = default);
    Task InstallAndRestartAsync(Action requestApplicationExit, CancellationToken ct = default);
    void CancelDownload();
    void RevealDownloadedFile();
}

/// <summary>
/// GitHub Releases update checker & streaming downloader inspired by nova-launch's AppUpdateManager.
/// </summary>
public sealed partial class AppUpdateService : IAppUpdateService
{
    public const string DefaultRepositorySlug = "puppy-ai-project/web-history";
    public const string DefaultCurrentVersion = "0.2.26";

    private readonly HttpClient _httpClient;
    private readonly string _updatesDir;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _periodicCts;

    public string CurrentVersion { get; }
    public string RepositorySlug { get; }
    public UpdateStateSnapshot CurrentState { get; private set; }
    public event Action<UpdateStateSnapshot>? StateChanged;

    public AppUpdateService()
        : this(CreateHttpClient(), DefaultRepositorySlug, ResolveAppVersion(), GetDefaultUpdatesDirectory())
    {
    }

    private static string ResolveAppVersion()
    {
        var attr = typeof(AppUpdateService).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(attr))
        {
            var plus = attr.IndexOf('+');
            var clean = (plus >= 0 ? attr[..plus] : attr).TrimStart('v', 'V');
            if (VersionPattern().IsMatch(clean))
                return clean;
        }

        return DefaultCurrentVersion;
    }

    public AppUpdateService(HttpClient httpClient, string repositorySlug, string currentVersion, string updatesDir)
    {
        _httpClient = httpClient;
        RepositorySlug = repositorySlug;
        CurrentVersion = currentVersion;
        _updatesDir = updatesDir;
        CurrentState = new UpdateStateSnapshot(AppUpdateStatus.Idle, CurrentVersion);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HistoryManager", DefaultCurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string GetDefaultUpdatesDirectory()
    {
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Caches", "HistoryManager", "Updates");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "HistoryManager", "Updates");
    }

    private void SetState(UpdateStateSnapshot next)
    {
        CurrentState = next;
        StateChanged?.Invoke(next);
    }

    public void StartPeriodicChecks(TimeSpan? interval = null)
    {
        if (_periodicCts is not null) return;
        var period = interval ?? TimeSpan.FromMinutes(30);
        _periodicCts = new CancellationTokenSource();
        var token = _periodicCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // Small initial delay so startup Turso connection runs first
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                await CheckForUpdatesBackgroundAsync(token);

                using var timer = new PeriodicTimer(period);
                while (await timer.WaitForNextTickAsync(token))
                {
                    await CheckForUpdatesBackgroundAsync(token);
                }
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    public Task CheckForUpdatesAsync(CancellationToken ct = default)
        => CheckForUpdatesCoreAsync(silent: false, ct);

    public Task CheckForUpdatesBackgroundAsync(CancellationToken ct = default)
        => CheckForUpdatesCoreAsync(silent: true, ct);

    private async Task CheckForUpdatesCoreAsync(bool silent, CancellationToken ct)
    {
        if (CurrentState.Status is AppUpdateStatus.Checking or AppUpdateStatus.Downloading or AppUpdateStatus.Installing)
            return;

        // In background mode, don't clobber an already downloaded package
        if (silent && CurrentState.Status == AppUpdateStatus.Downloaded)
            return;

        if (!silent)
        {
            SetState(new UpdateStateSnapshot(AppUpdateStatus.Checking, CurrentVersion));
        }

        try
        {
            var endpoint = $"https://api.github.com/repos/{RepositorySlug}/releases/latest";
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(15));

            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (!silent)
                    SetState(new UpdateStateSnapshot(AppUpdateStatus.NoRelease, CurrentVersion));
                return;
            }

            if (!resp.IsSuccessStatusCode)
            {
                if (!silent)
                {
                    SetState(new UpdateStateSnapshot(
                        AppUpdateStatus.Failed,
                        CurrentVersion,
                        ErrorMessage: $"检查更新失败（HTTP {(int)resp.StatusCode}）。"));
                }
                return;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
            var release = await JsonSerializer.DeserializeAsync<GitHubReleaseDto>(stream, JsonOptions, reqCts.Token);
            if (release is null || string.IsNullOrWhiteSpace(release.TagName))
            {
                if (!silent)
                {
                    SetState(new UpdateStateSnapshot(
                        AppUpdateStatus.Failed,
                        CurrentVersion,
                        ErrorMessage: "无法解析 GitHub Release 响应。"));
                }
                return;
            }

            var latestVersion = release.TagName.TrimStart('v', 'V');
            if (!VersionPattern().IsMatch(latestVersion) ||
                !Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var htmlUri) ||
                htmlUri.Scheme != Uri.UriSchemeHttps)
            {
                if (!silent)
                {
                    SetState(new UpdateStateSnapshot(
                        AppUpdateStatus.Failed,
                        CurrentVersion,
                        ErrorMessage: "Release 版本号或链接格式无效。"));
                }
                return;
            }

            if (CompareVersions(latestVersion, CurrentVersion) <= 0)
            {
                if (!silent)
                {
                    SetState(new UpdateStateSnapshot(
                        AppUpdateStatus.UpToDate,
                        CurrentVersion,
                        LatestVersion: latestVersion,
                        ReleasePageUrl: htmlUri));
                }
                return;
            }

            var (downloadUrl, assetName) = SelectBestAsset(release, htmlUri);
            SetState(new UpdateStateSnapshot(
                AppUpdateStatus.Available,
                CurrentVersion,
                LatestVersion: latestVersion,
                DownloadUrl: downloadUrl,
                ReleasePageUrl: htmlUri,
                AssetFileName: assetName));
        }
        catch (OperationCanceledException)
        {
            if (!silent)
            {
                SetState(new UpdateStateSnapshot(
                    AppUpdateStatus.Failed,
                    CurrentVersion,
                    ErrorMessage: "检查更新超时，请稍后重试。"));
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                SetState(new UpdateStateSnapshot(
                    AppUpdateStatus.Failed,
                    CurrentVersion,
                    ErrorMessage: $"检查更新失败：{ex.Message}"));
            }
        }
    }

    public async Task StartDownloadAsync(CancellationToken ct = default)
    {
        var state = CurrentState;
        if (state.DownloadUrl is null || string.IsNullOrWhiteSpace(state.LatestVersion))
            return;

        if (state.DownloadUrl.Scheme != Uri.UriSchemeHttps)
            return;

        // If no direct archive asset was found (only release HTML page), open in browser
        if (string.IsNullOrWhiteSpace(state.AssetFileName))
        {
            OpenUrl(state.DownloadUrl.AbsoluteUri);
            return;
        }

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var dlToken = _downloadCts.Token;

        var version = state.LatestVersion;
        var downloadUrl = state.DownloadUrl;
        var fileName = state.AssetFileName;
        var destPath = Path.Combine(_updatesDir, fileName);
        var partPath = destPath + ".part";

        SetState(state with
        {
            Status = AppUpdateStatus.Downloading,
            Progress = new UpdateProgressSnapshot(0, -1, 0),
            ErrorMessage = null
        });

        try
        {
            Directory.CreateDirectory(_updatesDir);
            if (File.Exists(partPath)) File.Delete(partPath);

            using var resp = await _httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, dlToken);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using var netStream = await resp.Content.ReadAsStreamAsync(dlToken);
            await using (var fileStream = File.Create(partPath))
            {
                var buffer = new byte[64 * 1024];
                long totalRead = 0;
                long lastSampleBytes = 0;
                double smoothedSpeed = 0;
                var sw = Stopwatch.StartNew();
                var lastSampleMs = 0L;

                int read;
                while ((read = await netStream.ReadAsync(buffer, dlToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), dlToken);
                    totalRead += read;

                    var elapsedMs = sw.ElapsedMilliseconds - lastSampleMs;
                    if (elapsedMs >= 200 || (totalBytes > 0 && totalRead >= totalBytes))
                    {
                        if (elapsedMs > 10)
                        {
                            var instant = (totalRead - lastSampleBytes) / (elapsedMs / 1000.0);
                            smoothedSpeed = smoothedSpeed > 0
                                ? smoothedSpeed * 0.55 + instant * 0.45
                                : instant;
                        }
                        lastSampleMs = sw.ElapsedMilliseconds;
                        lastSampleBytes = totalRead;

                        SetState(CurrentState with
                        {
                            Status = AppUpdateStatus.Downloading,
                            Progress = new UpdateProgressSnapshot(totalRead, totalBytes, smoothedSpeed)
                        });
                    }
                }
            }

            File.Move(partPath, destPath, overwrite: true);
            SetState(new UpdateStateSnapshot(
                AppUpdateStatus.Downloaded,
                CurrentVersion,
                LatestVersion: version,
                DownloadUrl: downloadUrl,
                ReleasePageUrl: state.ReleasePageUrl,
                AssetFileName: fileName,
                DownloadedFilePath: destPath));
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            SetState(new UpdateStateSnapshot(
                AppUpdateStatus.Available,
                CurrentVersion,
                LatestVersion: version,
                DownloadUrl: downloadUrl,
                ReleasePageUrl: state.ReleasePageUrl,
                AssetFileName: fileName));
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            SetState(new UpdateStateSnapshot(
                AppUpdateStatus.Failed,
                CurrentVersion,
                LatestVersion: version,
                DownloadUrl: downloadUrl,
                ReleasePageUrl: state.ReleasePageUrl,
                AssetFileName: fileName,
                ErrorMessage: $"下载失败：{ex.Message}"));
        }
    }

    public void CancelDownload()
    {
        _downloadCts?.Cancel();
    }

    public void RevealDownloadedFile()
    {
        var path = CurrentState.DownloadedFilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", $"-R \"{path}\"") { UseShellExecute = false });
            }
            else if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
            }
        }
        catch { }
    }

    public async Task InstallAndRestartAsync(Action requestApplicationExit, CancellationToken ct = default)
    {
        var state = CurrentState;
        var archivePath = state.DownloadedFilePath;
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            SetState(state with
            {
                Status = AppUpdateStatus.Failed,
                ErrorMessage = "未找到已下载的安装包文件。"
            });
            return;
        }

        SetState(state with
        {
            Status = AppUpdateStatus.Installing,
            ErrorMessage = null
        });

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var stageDir = Path.Combine(_updatesDir, $"stage-{Guid.NewGuid():N}");
                var extractedApp = await Task.Run(() => ExtractMacAppBundle(archivePath, stageDir), ct);
                var currentAppBundle = FindRunningMacAppBundle();

                if (currentAppBundle is null)
                {
                    // Running via `dotnet HistoryManager.App.dll` in dev mode (not inside a .app bundle)
                    SetState(state with
                    {
                        Status = AppUpdateStatus.Downloaded,
                        DownloadedFilePath = extractedApp,
                        ErrorMessage = "已解压新版 .app（当前为开发模式运行，打包为 .app 后点击「重启安装」将自动替换并重启）。"
                    });
                    return;
                }

                LaunchMacReplaceAndRelaunch(extractedApp, currentAppBundle, stageDir, Environment.ProcessId);
                requestApplicationExit();
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                if (archivePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    archivePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                {
                    Process.Start(new ProcessStartInfo(archivePath) { UseShellExecute = true });
                    requestApplicationExit();
                    return;
                }

                var stageDir = Path.Combine(_updatesDir, $"stage-{Guid.NewGuid():N}");
                await Task.Run(() => System.IO.Compression.ZipFile.ExtractToDirectory(archivePath, stageDir, overwriteFiles: true), ct);
                var targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    SetState(state with
                    {
                        Status = AppUpdateStatus.Downloaded,
                        DownloadedFilePath = stageDir,
                        ErrorMessage = "已解压新版（当前为开发模式运行，发布打包后点击「重启安装」将自动替换并重启）。"
                    });
                    return;
                }

                LaunchWindowsReplaceAndRelaunch(stageDir, targetDir, exePath, Environment.ProcessId);
                requestApplicationExit();
                return;
            }

            SetState(state with
            {
                Status = AppUpdateStatus.Failed,
                ErrorMessage = "当前平台暂不支持自动重启安装。"
            });
        }
        catch (Exception ex)
        {
            SetState(state with
            {
                Status = AppUpdateStatus.Failed,
                ErrorMessage = $"安装失败：{ex.Message}"
            });
        }
    }

    private static string ExtractMacAppBundle(string zipPath, string stageDir)
    {
        Directory.CreateDirectory(stageDir);
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "/usr/bin/ditto",
            ArgumentList = { "-xk", zipPath, stageDir },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("无法启动 /usr/bin/ditto 解压安装包。");

        proc.WaitForExit(60_000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"解压安装包失败（退出码 {proc.ExitCode}）。");

        return FindMacAppBundleInDirectory(stageDir)
            ?? throw new InvalidOperationException("压缩包内未找到有效的 .app 应用程序。");
    }

    private static string? FindMacAppBundleInDirectory(string dir)
    {
        foreach (var entry in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(entry);
            if (name == "__MACOSX") continue;
            if (IsValidMacAppBundle(entry)) return entry;
        }

        foreach (var entry in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(entry);
            if (name == "__MACOSX") continue;
            foreach (var nested in Directory.EnumerateDirectories(entry))
            {
                if (IsValidMacAppBundle(nested)) return nested;
            }
        }

        return null;
    }

    private static bool IsValidMacAppBundle(string path)
        => path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
           File.Exists(Path.Combine(path, "Contents", "Info.plist"));

    private static string? FindRunningMacAppBundle()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? outer = null;
        while (dir is not null)
        {
            if (IsValidMacAppBundle(dir.FullName))
                outer = dir.FullName;
            dir = dir.Parent;
        }
        return outer;
    }

    private static void LaunchMacReplaceAndRelaunch(string extractedApp, string targetApp, string cleanupDir, int currentPid)
    {
        const string script = """
            PID="$1"
            NEW_APP="$2"
            TARGET_APP="$3"
            CLEANUP_DIR="$4"
            i=0
            while kill -0 "$PID" 2>/dev/null && [ "$i" -lt 100 ]; do
                sleep 0.1
                i=$((i + 1))
            done
            if kill -0 "$PID" 2>/dev/null; then exit 1; fi

            # Stage on the destination volume while the current collector is still running.
            WORK=$(mktemp -d "${TARGET_APP}.update.XXXXXXXX") || exit 1
            NEXT="$WORK/HistoryManager.app"
            BACKUP="$WORK/previous"
            HELPER="Contents/Helpers/HistoryManager.app"
            AGENT="$HELPER/Contents/MacOS/HistoryManager.Agent"
            start_agent() {
                /usr/bin/open -n -g -j "$TARGET_APP/$HELPER" --args --sync-agent --wait-for-owner
            }
            discard_stage() {
                rm -rf "$WORK"
                /usr/bin/open -n "$TARGET_APP"
                exit 1
            }
            [ -d "$TARGET_APP" ] || discard_stage
            /usr/bin/ditto "$NEW_APP" "$NEXT" || discard_stage
            xattr -dr com.apple.quarantine "$NEXT" 2>/dev/null || true
            /usr/bin/codesign --verify --deep --strict "$NEXT" || discard_stage
            [ -x "$NEXT/$AGENT" ] || discard_stage
            "$NEXT/$AGENT" --stop-agent || { start_agent; discard_stage; }
            mv "$TARGET_APP" "$BACKUP" || { start_agent; discard_stage; }
            if mv "$NEXT" "$TARGET_APP"; then
                if start_agent && "$TARGET_APP/$AGENT" --wait-for-agent; then
                    rm -rf "$WORK" "$CLEANUP_DIR"
                    /usr/bin/open -n "$TARGET_APP"
                    exit $?
                fi
                # Never restore files underneath a live owner. Keep the backup if
                # shutdown cannot be confirmed and let the UI reconcile the agent.
                "$TARGET_APP/$AGENT" --stop-agent || { /usr/bin/open -n "$TARGET_APP"; exit 1; }
                mv "$TARGET_APP" "$NEXT" || { start_agent; exit 1; }
            fi
            mv "$BACKUP" "$TARGET_APP" || exit 1
            start_agent
            discard_stage
            """;

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("hm-updater");
        psi.ArgumentList.Add(currentPid.ToString());
        psi.ArgumentList.Add(extractedApp);
        psi.ArgumentList.Add(targetApp);
        psi.ArgumentList.Add(cleanupDir);
        Process.Start(psi);
    }

    private static void LaunchWindowsReplaceAndRelaunch(string stageDir, string targetDir, string exePath, int currentPid)
    {
        var cmd = $"/c \"ping 127.0.0.1 -n 2 > nul & xcopy /E /I /Y \"{stageDir}\\*\" \"{targetDir}\\\" > nul & start \"\" \"{exePath}\" & rmdir /S /Q \"{stageDir}\"\"";
        Process.Start(new ProcessStartInfo("cmd.exe", cmd)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static (Uri Url, string? AssetName) SelectBestAsset(GitHubReleaseDto release, Uri fallbackHtmlUrl)
    {
        var assets = (release.Assets ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) &&
                        Uri.TryCreate(a.BrowserDownloadUrl, UriKind.Absolute, out var u) &&
                        u.Scheme == Uri.UriSchemeHttps)
            .ToList();

        if (assets.Count == 0)
            return (fallbackHtmlUrl, null);

        string[] preferredTokens = OperatingSystem.IsMacOS()
            ? (RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ["mac-arm64", "osx-arm64", "arm64"]
                : ["mac-x64", "osx-x64", "x64"])
            : ["win-x64", "windows", "x64"];

        var archives = assets.Where(a =>
            a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            a.Name!.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase) ||
            a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            a.Name!.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (var token in preferredTokens)
        {
            var match = archives.FirstOrDefault(a => a.Name!.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return (new Uri(match.BrowserDownloadUrl!), match.Name);
        }

        if (archives.Count > 0)
            return (new Uri(archives[0].BrowserDownloadUrl!), archives[0].Name);

        return (fallbackHtmlUrl, null);
    }

    public static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.').Select(s => int.TryParse(s, out var n) ? n : 0).ToArray();
        var pb = b.Split('.').Select(s => int.TryParse(s, out var n) ? n : 0).ToArray();
        var len = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < len; i++)
        {
            var va = i < pa.Length ? pa[i] : 0;
            var vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    public static string FormatBytes(long bytes)
    {
        var clamped = Math.Max(0, bytes);
        var mb = clamped / 1_048_576.0;
        if (mb >= 1024.0) return $"{mb / 1024.0:F2} GB";
        if (mb >= 1.0) return $"{mb:F1} MB";
        if (clamped >= 1024) return $"{clamped / 1024.0:F0} KB";
        return $"{clamped} B";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        var clamped = Math.Max(0, bytesPerSecond);
        var mb = clamped / 1_048_576.0;
        if (mb >= 1.0) return $"{mb:F1} MB/s";
        if (clamped >= 1024) return $"{clamped / 1024.0:F0} KB/s";
        if (clamped > 0) return $"{clamped:F0} B/s";
        return "计算中…";
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", url) { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)*$")]
    private static partial Regex VersionPattern();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubAssetDto>? Assets { get; set; }
    }

    private sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }
    }
}
