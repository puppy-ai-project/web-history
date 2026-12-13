using System.Diagnostics;
using System.Reflection;
using System.Security;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.Platform;

/// <summary>
/// Cross-platform Launch-at-Login manager:
/// - macOS: ~/Library/LaunchAgents/com.withqq.web-history.plist
/// - Windows: HKCU\Software\Microsoft\Windows\CurrentVersion\Run\HistoryManager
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
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            await SetWindowsRunEntryAsync(enabled, ct).ConfigureAwait(false);
        }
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
}
