using System.Diagnostics;
using HistoryManager.App.Services;
using Xunit;

namespace HistoryManager.Tests;

public class DebugAgentProcessTests
{
    [Fact]
    public void ProductionAgentPreventsDebugAgentFromStarting()
    {
        var spawned = false;
        using var agent = new DebugAgentProcess(_ => { spawned = true; return null; }, () => true);
        Assert.False(agent.Start());
        Assert.False(spawned);
    }

    [Fact]
    public void DisposingDebugAgentStopsItsOwnedChild()
    {
        if (OperatingSystem.IsWindows()) return;
        var child = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
        var pid = child.Id;
        try
        {
            using (var agent = new DebugAgentProcess(_ => child, () => false, () => { }, shutdownTimeoutMs: 50))
                Assert.True(agent.Start());
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        }
        finally
        {
            try { using var p = Process.GetProcessById(pid); p.Kill(); } catch (ArgumentException) { }
        }
    }
}
