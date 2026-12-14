using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.Platform;

/// <summary>
/// Manages login registration independently from ensuring the background agent is running.
/// macOS uses a per-user LaunchAgent; Windows uses a per-user Run entry.
/// </summary>
public sealed class OsStartupService : IStartupService
{
    public const string MacAgentLabel = "com.withqq.web-history.agent";
    public const string MacAgentPlistName = "com.withqq.web-history.agent.plist";
    public const string LegacyMacLabel = "com.withqq.web-history";
    public const string WindowsRunValueName = "HistoryManager";

    private readonly string? _macPlistPathOverride;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<int>> _launchctl;

    public OsStartupService(string? macPlistPathOverride = null, Func<IReadOnlyList<string>, CancellationToken, Task<int>>? launchctl = null)
    {
        _macPlistPathOverride = macPlistPathOverride;
        _launchctl = launchctl ?? RunLaunchctlAsync;
    }

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (IsRunningInMacAppBundle() && string.IsNullOrWhiteSpace(_macPlistPathOverride) && FindOuterMacBundle() is { } outer)
                return await RunMacEntryAsync(outer, "status", ct).ConfigureAwait(false) == 0;
            return File.Exists(GetMacPlistPath()) &&
                await _launchctl(["print", $"gui/{GetMacUid()}/{MacAgentLabel}"], ct).ConfigureAwait(false) == 0;
        }

        if (OperatingSystem.IsWindows())
        {
            return await IsWindowsRunEntryPresentAsync(ct).ConfigureAwait(false);
        }

        return false;
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (IsRunningInMacAppBundle() && string.IsNullOrWhiteSpace(_macPlistPathOverride) && FindOuterMacBundle() is null && !File.Exists(GetMacPlistPath()))
            {
                ct.ThrowIfCancellationRequested();
                if (!MacSmAppService.TryGetAgentStatus(MacAgentPlistName, out var status))
                    throw new InvalidOperationException("无法读取 macOS 开机启动状态。");
                // Do not replace a registration the user disabled in System Settings.
                if (enabled && status == 2) return;
                if (status != 0 && !MacSmAppService.TrySetAgentEnabled(MacAgentPlistName, false))
                    throw new InvalidOperationException("无法移除旧的 macOS 开机启动注册。");
            }
            if (IsRunningInMacAppBundle() && string.IsNullOrWhiteSpace(_macPlistPathOverride) && FindOuterMacBundle() is { } outer)
            {
                if (await RunMacEntryAsync(outer, enabled ? "enable" : "disable", ct).ConfigureAwait(false) != 0)
                    throw new InvalidOperationException("无法更新 macOS 登录项，请检查系统登录项权限。");
                var oldPlist = GetMacPlistPath();
                if (File.Exists(oldPlist))
                {
                    await _launchctl(["bootout", $"gui/{GetMacUid()}", oldPlist], ct).ConfigureAwait(false);
                    File.Delete(oldPlist);
                }
                return;
            }
            await SetMacLaunchAgentPlistAsync(enabled, ct).ConfigureAwait(false);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            await SetWindowsRunEntryAsync(enabled, ct).ConfigureAwait(false);
        }
    }

    private async Task SetMacLaunchAgentPlistAsync(bool enabled, CancellationToken ct)
    {
        var plistPath = GetMacPlistPath();
        var isRealMacEnvironment = string.IsNullOrWhiteSpace(_macPlistPathOverride);
        if (isRealMacEnvironment)
        {
            TryDeleteFile(GetLegacyMacPlistPath());
        }

        if (!enabled)
        {
            // This job owns only the short-lived launcher, never the collector.
            if (isRealMacEnvironment && File.Exists(plistPath))
                await _launchctl(["bootout", $"gui/{GetMacUid()}", plistPath], ct).ConfigureAwait(false);
            if (File.Exists(plistPath)) File.Delete(plistPath);
            return;
        }

        var dir = Path.GetDirectoryName(plistPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var isBundledMacApp = isRealMacEnvironment && IsRunningInMacAppBundle();
        IReadOnlyList<string> args = isBundledMacApp
            ? ["/usr/bin/open", "-g", "-j", Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Helpers", "HistoryManager.app")), "--args", "--sync-agent"]
            : ResolveSyncAgentArguments();
        var argsXml = string.Join(
            "\n",
            args.Select(a => $"        <string>{SecurityElement.Escape(a)}</string>"));

        var plistContent = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>{MacAgentLabel}</string>
                <key>AssociatedBundleIdentifiers</key>
                <string>{LegacyMacLabel}</string>
                <key>ProgramArguments</key>
                <array>
            {argsXml}
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <{(isBundledMacApp ? "false" : "true")}/>
                <key>ProcessType</key>
                <string>Background</string>
            </dict>
            </plist>
            """;

        var existing = File.Exists(plistPath)
            ? await File.ReadAllTextAsync(plistPath, ct).ConfigureAwait(false)
            : null;
        var changed = !string.Equals(existing, plistContent, StringComparison.Ordinal);

        if (changed)
        {
            await File.WriteAllTextAsync(plistPath, plistContent, ct).ConfigureAwait(false);
        }

        if (isRealMacEnvironment || _launchctl != RunLaunchctlAsync)
        {
            var uid = GetMacUid();
            var label = $"gui/{uid}/{MacAgentLabel}";
            var loaded = await _launchctl(["print", label], ct).ConfigureAwait(false) == 0;
            if (isBundledMacApp && changed && loaded)
            {
                if (await _launchctl(["bootout", $"gui/{uid}", plistPath], ct).ConfigureAwait(false) != 0)
                    throw new InvalidOperationException("无法刷新 macOS 开机启动项。");
                loaded = false;
            }
            // An existing detached agent continues to serve this session. The
            // registered plist is loaded on the next login; never stop it here.
            if (!loaded && (isBundledMacApp || !isRealMacEnvironment || !IsSyncAgentRunning()) &&
                await _launchctl(["bootstrap", $"gui/{uid}", plistPath], ct).ConfigureAwait(false) != 0)
                throw new InvalidOperationException("无法注册 macOS 后台启动服务。");
        }
    }

    [DllImport("libSystem.dylib", EntryPoint = "getuid")]
    private static extern uint MacGetUid();

    private static uint GetMacUid()
    {
        try
        {
            return MacGetUid();
        }
        catch
        {
            return 501;
        }
    }

    private static async Task<int> RunLaunchctlAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("/bin/launchctl")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 launchctl。");
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        return proc.ExitCode;
    }

    private static bool IsRunningInMacAppBundle()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            return false;

        return processPath.Contains(".app/Contents/MacOS/", StringComparison.Ordinal);
    }

    private static string? FindOuterMacBundle()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (dir.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(dir.FullName, "Contents", "MacOS", "HistoryManager.Entry")))
                return dir.FullName;
        return null;
    }

    private static async Task<int> RunMacEntryAsync(string bundle, string action, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Path.Combine(bundle, "Contents", "MacOS", "HistoryManager.Entry"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        psi.ArgumentList.Add("--login-item-" + action);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动登录项管理程序。");
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        await error.ConfigureAwait(false);
        return process.ExitCode;
    }

    private string GetMacPlistPath()
    {
        if (!string.IsNullOrWhiteSpace(_macPlistPathOverride))
            return _macPlistPathOverride;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "LaunchAgents", MacAgentPlistName);
    }

    private static string GetLegacyMacPlistPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "LaunchAgents", $"{LegacyMacLabel}.plist");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* ignore */ }
    }

    private static IReadOnlyList<string> ResolveSyncAgentArguments()
    {
        if (OperatingSystem.IsMacOS() && IsRunningInMacAppBundle())
        {
            var outer = FindOuterMacBundle();
            var helper = outer is null
                ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Helpers", "HistoryManager.app", "Contents", "MacOS", "HistoryManager.Agent"))
                : Path.Combine(outer, "Contents", "Helpers", "HistoryManager.app", "Contents", "MacOS", "HistoryManager.Agent");
            return [helper, "--sync-agent"];
        }
        var localAgent = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "HistoryManager.Agent.exe" : "HistoryManager.Agent");
        return [localAgent, "--sync-agent"];
    }

    private static string BuildAgentPipeName()
    {
        var user = Environment.UserName ?? "default";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{MacAgentLabel}:{user}")))[..12];
        return $"HistoryManager_Agent_{hash}";
    }

    private static bool IsSyncAgentRunning() => TrySendAgentPipeCommand("PING");

    private static void TryStopSyncAgentPipe() => TrySendAgentPipeCommand("STOP");

    private static bool TrySendAgentPipeCommand(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", BuildAgentPipeName(), PipeDirection.Out);
            client.Connect(200);
            var payload = Encoding.UTF8.GetBytes(command + "\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task EnsureAgentRunningAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) return;
        var replacingOwner = IsSyncAgentRunning();
        if (replacingOwner)
        {
            var actual = await ReadAgentVersionAsync(ct);
            var version = typeof(OsStartupService).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion.Split('+', 2)[0];
#if DEBUG
            var expected = "dev-v" + version;
#else
            var expected = "prod-v" + version;
#endif
            if (actual == expected) return;
            TryStopSyncAgentPipe();
            var stopDeadline = DateTimeOffset.UtcNow.AddSeconds(60);
            while (IsSyncAgentRunning() && DateTimeOffset.UtcNow < stopDeadline)
                await Task.Delay(200, ct);
            if (IsSyncAgentRunning()) throw new InvalidOperationException("旧版后台采集服务未能退出。");
        }
        var args = ResolveSyncAgentArguments();
        if (args.Count < 2) throw new InvalidOperationException("无法确定后台服务程序路径。");
        var useMacHelper = OperatingSystem.IsMacOS() && args[0].Contains(".app/Contents/Helpers/", StringComparison.Ordinal);
        var psi = new ProcessStartInfo(useMacHelper ? "/usr/bin/open" : args[0]) { UseShellExecute = false, CreateNoWindow = true };
        if (useMacHelper)
        {
            // LaunchServices may still see the retiring helper after its pipe closes.
            if (replacingOwner) psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("-g");
            psi.ArgumentList.Add("-j");
            psi.ArgumentList.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(args[0])!, "..", "..")));
            psi.ArgumentList.Add("--args");
        }
        for (var i = 1; i < args.Count; i++) psi.ArgumentList.Add(args[i]);
        psi.ArgumentList.Add("--wait-for-owner");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动后台采集服务。");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (IsSyncAgentRunning()) return;
            if (process.HasExited && (!useMacHelper || process.ExitCode != 0)) break;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        if (IsSyncAgentRunning()) return;
        throw new InvalidOperationException("后台采集服务未能启动，请检查连接和系统权限。");
    }

    private static async Task<string?> ReadAgentVersionAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var client = new NamedPipeClientStream(".", BuildAgentPipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeout.Token);
            await using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync("VERSION".AsMemory(), timeout.Token);
            return await reader.ReadLineAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (IOException) { return null; }
        catch (TimeoutException) { return null; }
    }

    private static async Task<bool> IsWindowsRunEntryPresentAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("reg.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("query");
            psi.ArgumentList.Add(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run");
            psi.ArgumentList.Add("/v");
            psi.ArgumentList.Add(WindowsRunValueName);

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task SetWindowsRunEntryAsync(bool enabled, CancellationToken ct)
    {
        if (!enabled && !await IsWindowsRunEntryPresentAsync(ct).ConfigureAwait(false)) return;
        var psi = new ProcessStartInfo("reg.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (enabled)
        {
            var args = ResolveSyncAgentArguments();
            var command = args.Count >= 3
                ? $"\"{args[0]}\" \"{args[1]}\" {args[2]}"
                : $"\"{args[0]}\" --sync-agent";

            psi.ArgumentList.Add("add");
            psi.ArgumentList.Add(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run");
            psi.ArgumentList.Add("/v");
            psi.ArgumentList.Add(WindowsRunValueName);
            psi.ArgumentList.Add("/t");
            psi.ArgumentList.Add("REG_SZ");
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add(command);
            psi.ArgumentList.Add("/f");
        }
        else
        {
            psi.ArgumentList.Add("delete");
            psi.ArgumentList.Add(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run");
            psi.ArgumentList.Add("/v");
            psi.ArgumentList.Add(WindowsRunValueName);
            psi.ArgumentList.Add("/f");
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Windows 注册表工具。");
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0) throw new InvalidOperationException("无法更新 Windows 开机启动项。");
    }

    /// <summary>
    /// Objective-C runtime bridge to macOS 13+ ServiceManagement SMAppService.agentServiceWithPlistName:.
    /// </summary>
    private static class MacSmAppService
    {
        private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
        private const string ServiceManagementFramework = "/System/Library/Frameworks/ServiceManagement.framework/ServiceManagement";

        [DllImport(ObjCLib)]
        private static extern IntPtr objc_getClass(string name);

        [DllImport(ObjCLib)]
        private static extern IntPtr sel_registerName(string name);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr_UTF8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg1);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern long objc_msgSend_Int64(IntPtr receiver, IntPtr selector);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool objc_msgSend_Error(IntPtr receiver, IntPtr selector, out IntPtr error);

        private static bool EnsureLoaded()
        {
            if (!OperatingSystem.IsMacOS()) return false;
            return NativeLibrary.TryLoad(ServiceManagementFramework, out _);
        }

        private static IntPtr CreateNsString(string value)
        {
            var nsStringClass = objc_getClass("NSString");
            if (nsStringClass == IntPtr.Zero) return IntPtr.Zero;
            return objc_msgSend_IntPtr_UTF8(nsStringClass, sel_registerName("stringWithUTF8String:"), value);
        }

        private static IntPtr GetAgentService(string plistName)
        {
            if (!EnsureLoaded()) return IntPtr.Zero;
            var cls = objc_getClass("SMAppService");
            if (cls == IntPtr.Zero) return IntPtr.Zero;
            var nsName = CreateNsString(plistName);
            if (nsName == IntPtr.Zero) return IntPtr.Zero;
            return objc_msgSend_IntPtr_IntPtr(cls, sel_registerName("agentServiceWithPlistName:"), nsName);
        }

        public static void TryUnregisterMainApp()
        {
            try
            {
                if (!EnsureLoaded()) return;
                var cls = objc_getClass("SMAppService");
                if (cls == IntPtr.Zero) return;
                var mainApp = objc_msgSend_IntPtr(cls, sel_registerName("mainAppService"));
                if (mainApp == IntPtr.Zero) return;
                var status = objc_msgSend_Int64(mainApp, sel_registerName("status"));
                if (status != 0)
                {
                    objc_msgSend_Error(mainApp, sel_registerName("unregisterAndReturnError:"), out _);
                }
            }
            catch { /* ignore */ }
        }

        public static bool TryGetAgentStatus(string plistName, out long status)
        {
            status = 0;
            try
            {
                var agent = GetAgentService(plistName);
                if (agent == IntPtr.Zero) return false;
                status = objc_msgSend_Int64(agent, sel_registerName("status"));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TrySetAgentEnabled(string plistName, bool enabled)
        {
            try
            {
                var agent = GetAgentService(plistName);
                if (agent == IntPtr.Zero) return false;

                var status = objc_msgSend_Int64(agent, sel_registerName("status"));
                if (enabled)
                {
                    if (status == 1) return true;
                    // Respect a system-level denial; do not re-register around it.
                    if (status == 2) return true;
                    var ok = objc_msgSend_Error(agent, sel_registerName("registerAndReturnError:"), out _);
                    if (!ok) return false;
                    var after = objc_msgSend_Int64(agent, sel_registerName("status"));
                    return after is 1 or 2;
                }
                else
                {
                    if (status == 0) return true;
                    return objc_msgSend_Error(agent, sel_registerName("unregisterAndReturnError:"), out _);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
