using Xunit;

using HistoryManager.Platform;

namespace HistoryManager.Tests;

public class MacStartupServiceTests
{
    [Fact]
    public async Task ExistingPlistWithoutLoadedServiceIsBootstrapped()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "agent.plist");
            var loaded = false;
            var bootstrapCount = 0;
            Task<int> Launchctl(IReadOnlyList<string> args, CancellationToken _)
            {
                if (args[0] == "print") return Task.FromResult(loaded ? 0 : 1);
                if (args[0] == "bootstrap") { loaded = true; bootstrapCount++; }
                if (args[0] == "bootout") loaded = false;
                return Task.FromResult(0);
            }
            var service = new OsStartupService(path, Launchctl);
            await service.SetEnabledAsync(true);
            loaded = false;
            Assert.False(await service.IsEnabledAsync());
            await service.SetEnabledAsync(true);
            Assert.True(await service.IsEnabledAsync());
            Assert.Equal(2, bootstrapCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task BootstrapFailureIsReported()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var service = new OsStartupService(Path.Combine(dir, "agent.plist"), (_, _) => Task.FromResult(1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetEnabledAsync(true));
            Assert.False(await service.IsEnabledAsync());
        }
        finally { Directory.Delete(dir, true); }
    }
}
