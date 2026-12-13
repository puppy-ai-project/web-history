using Avalonia;
using HistoryManager.App.Services;

namespace HistoryManager.App;

public static class Program
{
    internal static SingleInstanceService? SingleInstance { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        var startInBackground = args.Any(a =>
            string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));

        var singleInstance = new SingleInstanceService();
        if (singleInstance.TrySignalExistingInstance(showWindow: !startInBackground))
        {
            singleInstance.Dispose();
            return;
        }

        SingleInstance = singleInstance;
        singleInstance.StartListening();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            singleInstance.Dispose();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
