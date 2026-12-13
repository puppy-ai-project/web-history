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

    [STAThread]
    public static int Main(string[] args)
    {
        // Independent headless background sync daemon mode (no GUI / no Dock icon)
        if (args.Any(a => string.Equals(a, "--sync-agent", StringComparison.OrdinalIgnoreCase)))
        {
            return HeadlessSyncAgentHost.Run(args);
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
