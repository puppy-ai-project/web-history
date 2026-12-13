using System.Reflection;

namespace HistoryManager.Infrastructure.Sync;

public static class CollectorBuildVersion
{
    public static string Current { get; } = Build();

    private static string Build()
    {
        var version = typeof(CollectorBuildVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+', 2)[0];
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException("Collector build version is unavailable.");
#if DEBUG
        return $"dev-v{version}";
#else
        return $"prod-v{version}";
#endif
    }
}
