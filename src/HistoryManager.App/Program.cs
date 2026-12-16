using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using HistoryManager.App.Services;

namespace HistoryManager.App;

public static partial class Program
{
    internal static SingleInstanceService? SingleInstance { get; private set; }
#if DEBUG
    internal static DebugAgentProcess? DebugAgent { get; private set; }
    internal static string? DebugAgentError { get; private set; }
#endif

    [DllImport("libSystem.dylib", EntryPoint = "_exit")]
    private static extern void PosixExit(int status);

    internal static void ExitMacProcessCleanly(int status = 0)
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                Console.Out.Flush();
                Console.Error.Flush();
            }
            catch
            {
                // Best-effort flush
            }

            PosixExit(status);
        }
    }

    internal static bool TryStartReplacement()
    {
        try
        {
            if (Environment.ProcessPath is not { } executable) return false;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--restart-after");
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var replacement = Process.Start(start);
            return replacement is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // Wait before single-instance detection and before launching the debug agent.
        if (args is ["--restart-after", var parent] && int.TryParse(parent, out var pid) && pid > 0)
        {
            try
            {
                using var previous = Process.GetProcessById(pid);
                if (!previous.WaitForExit(30000)) return 1;
            }
            catch (ArgumentException) { /* Already exited. */ }
            args = [];
        }
#if DEBUG
        // Debug UI and agent never register or control the installed production service.
        Environment.SetEnvironmentVariable("HM_AGENT_SCOPE", "debug");
        Environment.SetEnvironmentVariable("HM_IPC_PIPE", "HistoryManager_Debug_UI_" + Environment.UserName);
#endif
        var singleInstance = new SingleInstanceService();
        if (singleInstance.TrySignalExistingInstance(showWindow: true))
        {
            singleInstance.Dispose();
            return 0;
        }

        SingleInstance = singleInstance;
        singleInstance.StartListening();
#if DEBUG
        try
        {
            DebugAgent = new DebugAgentProcess();
            if (!DebugAgent.Start()) DebugAgentError = "生产版后台正在运行，调试后台未启动。";
        }
        catch (Exception) { DebugAgentError = "调试后台启动失败。"; }
#endif
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
#if DEBUG
            DebugAgent?.Dispose();
#endif
            singleInstance.Dispose();
        }

        if (OperatingSystem.IsMacOS())
        {
            ExitMacProcessCleanly(0);
        }

        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
