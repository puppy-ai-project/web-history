using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.Platform;

/// <summary>
/// Cross-platform Launch-at-Login &amp; Background Activity manager:
/// - macOS (.app bundle, macOS 13+): native SMAppService.mainAppService (appears in System Settings → Login Items &amp; Background App Activity)
///   with fallback to ~/Library/LaunchAgents/com.withqq.web-history.plist in dev mode.
/// - Windows: HKCU\Software\Microsoft\Windows\CurrentVersion\Run\HistoryManager (appears in Task Manager → Startup Apps &amp; Settings → Apps → Startup).
/// </summary>
public sealed class OsStartupService : IStartupService
{
    public const string MacAgentLabel = "com.withqq.web-history";
    public const string WindowsRunValueName = "HistoryManager";

    private readonly string? _macPlistPathOverride;

    public OsStartupService(string? macPlistPathOverride = null)
    {
        _macPlistPathOverride = macPlistPathOverride;
    }

    public Task<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (string.IsNullOrWhiteSpace(_macPlistPathOverride) && IsRunningInMacAppBundle())
            {
                if (MacSmAppService.TryGetStatus(out var status))
                {
                    // SMAppServiceStatusEnabled == 1
                    if (status == 1) return Task.FromResult(true);
                }
            }

            return Task.FromResult(File.Exists(GetMacPlistPath()));
        }

        if (OperatingSystem.IsWindows())
        {
            return IsWindowsRunEntryPresentAsync(ct);
        }

        return Task.FromResult(false);
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        if (OperatingSystem.IsMacOS())
        {
            // Prefer Apple's native SMAppService.mainApp when running as a packaged .app bundle
            if (string.IsNullOrWhiteSpace(_macPlistPathOverride) && IsRunningInMacAppBundle())
            {
                if (MacSmAppService.TrySetEnabled(enabled))
                {
                    // Remove legacy LaunchAgent plist to avoid duplicate entries in Login Items
                    var legacyPlist = GetMacPlistPath();
                    if (File.Exists(legacyPlist))
                    {
                        try { File.Delete(legacyPlist); } catch { /* ignore */ }
                    }
                    return;
                }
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
        if (!enabled)
        {
            if (File.Exists(plistPath))
            {
                File.Delete(plistPath);
            }
            return;
        }

        var dir = Path.GetDirectoryName(plistPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var args = ResolveLaunchArguments();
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
                <string>{MacAgentLabel}</string>
                <key>ProgramArguments</key>
                <array>
            {argsXml}
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <false/>
                <key>ProcessType</key>
                <string>Interactive</string>
            </dict>
            </plist>
            """;

        await File.WriteAllTextAsync(plistPath, plistContent, ct).ConfigureAwait(false);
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
        return Path.Combine(home, "Library", "LaunchAgents", $"{MacAgentLabel}.plist");
    }

    private static IReadOnlyList<string> ResolveLaunchArguments()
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
                return [processPath, entryDll, "--background"];
            }
        }

        return [processPath, "--background"];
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
            var args = ResolveLaunchArguments();
            var command = args.Count >= 3
                ? $"\"{args[0]}\" \"{args[1]}\" {args[2]}"
                : $"\"{args[0]}\" --background";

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
    /// Objective-C runtime bridge to macOS 13+ ServiceManagement SMAppService.mainAppService.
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
        private static extern long objc_msgSend_Int64(IntPtr receiver, IntPtr selector);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool objc_msgSend_Error(IntPtr receiver, IntPtr selector, out IntPtr error);

        private static bool EnsureLoaded()
        {
            if (!OperatingSystem.IsMacOS()) return false;
            return NativeLibrary.TryLoad(ServiceManagementFramework, out _);
        }

        public static bool TryGetStatus(out long status)
        {
            status = 0;
            try
            {
                if (!EnsureLoaded()) return false;
                var cls = objc_getClass("SMAppService");
                if (cls == IntPtr.Zero) return false;
                var mainApp = objc_msgSend_IntPtr(cls, sel_registerName("mainAppService"));
                if (mainApp == IntPtr.Zero) return false;
                status = objc_msgSend_Int64(mainApp, sel_registerName("status"));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TrySetEnabled(bool enabled)
        {
            try
            {
                if (!EnsureLoaded()) return false;
                var cls = objc_getClass("SMAppService");
                if (cls == IntPtr.Zero) return false;
                var mainApp = objc_msgSend_IntPtr(cls, sel_registerName("mainAppService"));
                if (mainApp == IntPtr.Zero) return false;

                var status = objc_msgSend_Int64(mainApp, sel_registerName("status"));
                if (enabled)
                {
                    if (status == 1) return true; // already enabled
                    var ok = objc_msgSend_Error(mainApp, sel_registerName("registerAndReturnError:"), out _);
                    if (!ok) return false;
                    var after = objc_msgSend_Int64(mainApp, sel_registerName("status"));
                    // 1 = enabled, 2 = requiresApproval (still registered in Login Items!)
                    return after is 1 or 2;
                }
                else
                {
                    if (status == 0) return true; // already notRegistered
                    return objc_msgSend_Error(mainApp, sel_registerName("unregisterAndReturnError:"), out _);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
