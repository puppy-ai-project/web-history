using System.Diagnostics;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.Platform;

public sealed class DefaultWindowPlatform : IWindowPlatform
{
    public PlatformKind Platform { get; }
    public bool WindowControlsOnLeft { get; }
    public bool SupportsFullDiskAccessGuide => Platform == PlatformKind.MacOS;

    public DefaultWindowPlatform()
        : this(OperatingSystem.IsMacOS() ? PlatformKind.MacOS : PlatformKind.Windows)
    {
    }

    public DefaultWindowPlatform(PlatformKind platform)
    {
        Platform = platform;
        WindowControlsOnLeft = platform == PlatformKind.MacOS;
    }

    public void OpenFullDiskAccessSettings()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        try
        {
            var psi = new ProcessStartInfo("/usr/bin/open")
            {
                UseShellExecute = false
            };
            psi.ArgumentList.Add("x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles");
            Process.Start(psi);
        }
        catch
        {
            // Ignore if system settings cannot be launched.
        }
    }
}

public sealed class DefaultExternalLauncher : IExternalLauncher
{
    public bool IsAllowedUrl(string url) => QuerySanitizer.IsSafeHttpUrl(url);

    public Task<bool> OpenUrlAsync(string url, CancellationToken ct = default)
    {
        if (!IsAllowedUrl(url))
            return Task.FromResult(false);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            };
            Process.Start(psi);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}
