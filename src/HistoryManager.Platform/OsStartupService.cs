using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.Platform;

/// <summary>
/// Cross-platform Background Sync Agent &amp; Launch-at-Login manager:
/// - macOS (.app bundle, macOS 13+): native SMAppService.agentServiceWithPlistName("com.withqq.web-history.agent.plist")
///   which runs <c>HistoryManager.App --sync-agent</c> as an independent launchd background agent
///   (appears under System Settings → General → Login Items → Background App Activity as "Running in background").
/// - Windows: HKCU\Software\Microsoft\Windows\CurrentVersion\Run\HistoryManager launching <c>"HistoryManager.App.exe" --sync-agent</c>,
///   plus immediate detached background launch / graceful Named Pipe STOP.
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
            if (string.IsNullOrWhiteSpace(_macPlistPathOverride) && IsRunningInMacAppBundle())
            {
                // Unregister any legacy SMAppService entries so login doesn't pop open the UI
                // or conflict with the ~/Library/LaunchAgents agent (SMAppService rejects ad-hoc signed apps).
                MacSmAppService.TryUnregisterMainApp();
                MacSmAppService.TrySetAgentEnabled(MacAgentPlistName, enabled: false);
            }

            await SetMacLaunchAgentPlistAsync(enabled, ct).ConfigureAwait(false);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            await SetWindowsRunEntryAsync(enabled, ct).ConfigureAwait(false);
            if (enabled)
            {
                EnsureWindowsSyncAgentRunning();
            }
            else
            {
                TryStopSyncAgentPipe();
            }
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
            if (isRealMacEnvironment)
            {
                if (await _launchctl(["print", $"gui/{GetMacUid()}/{MacAgentLabel}"], ct).ConfigureAwait(false) == 0 &&
                    await _launchctl(["bootout", $"gui/{GetMacUid()}/{MacAgentLabel}"], ct).ConfigureAwait(false) != 0)
                    throw new InvalidOperationException("无法卸载 macOS 后台启动服务。");
            }
            TryDeleteFile(plistPath);
            if (isRealMacEnvironment)
            {
                TryStopSyncAgentPipe();
            }
            return;
        }

        var dir = Path.GetDirectoryName(plistPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var args = ResolveSyncAgentArguments();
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
                <true/>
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
            if (changed && loaded)
            {
                if (await _launchctl(["bootout", label], ct).ConfigureAwait(false) != 0)
                    throw new InvalidOperationException("无法重新加载 macOS 后台启动服务。");
                loaded = false;
            }
            if (!loaded && await _launchctl(["bootstrap", $"gui/{uid}", plistPath], ct).ConfigureAwait(false) != 0)
                throw new InvalidOperationException("无法启动 macOS 后台服务，请检查登录项权限和系统设置。");
            if (await _launchctl(["print", label], ct).ConfigureAwait(false) != 0)
                throw new InvalidOperationException("macOS 后台服务未能加载，请检查登录项权限和系统设置。");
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
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            return [AppContext.BaseDirectory];

        var fileName = Path.GetFileName(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrWhiteSpace(entryDll) && File.Exists(entryDll))
            {
                return [processPath, entryDll, "--sync-agent"];
            }
        }

        return [processPath, "--sync-agent"];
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

    private static void EnsureWindowsSyncAgentRunning()
    {
        if (!OperatingSystem.IsWindows() || IsSyncAgentRunning())
            return;

        try
        {
            var args = ResolveSyncAgentArguments();
            if (args.Count < 2) return;

            var psi = new ProcessStartInfo(args[0])
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            for (var i = 1; i < args.Count; i++)
            {
                psi.ArgumentList.Add(args[i]);
            }
            Process.Start(psi);
        }
        catch
        {
            // Non-fatal
        }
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

        using var proc = Process.Start(psi);
        if (proc is not null)
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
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
