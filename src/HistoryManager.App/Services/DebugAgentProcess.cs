using System.Diagnostics;
using System.Reflection;

namespace HistoryManager.App.Services;

/// <summary>Owns a debug-only child; it is never installed as a login item.</summary>
public sealed class DebugAgentProcess : IDisposable
{
    private Process? _process;
    private readonly Func<ProcessStartInfo, Process?> _start;
    private readonly Func<bool> _productionRunning;
    private readonly Action _stop;
    private readonly int _shutdownTimeoutMs;

    public DebugAgentProcess(Func<ProcessStartInfo, Process?>? start = null, Func<bool>? productionRunning = null,
        Action? stop = null, int shutdownTimeoutMs = 3000)
    {
        _start = start ?? Process.Start;
        _productionRunning = productionRunning ?? (() => HeadlessSyncAgentHost.TrySendCommandTo(HeadlessSyncAgentHost.BuildProductionAgentPipeName(), "PING"));
        _stop = stop ?? (() => HeadlessSyncAgentHost.TryStopRunningAgent());
        _shutdownTimeoutMs = shutdownTimeoutMs;
    }

    public bool Start()
    {
        if (_process is { HasExited: false }) return true;
        if (_productionRunning()) return false;
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定调试程序路径。");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("无法确定调试程序程序集。"));
        info.ArgumentList.Add("--sync-agent");
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _process = _start(info) ?? throw new InvalidOperationException("无法启动调试后台进程。");
        return true;
    }

    public void Dispose()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                _stop();
                if (!process.WaitForExit(_shutdownTimeoutMs))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                }
            }
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }
}
