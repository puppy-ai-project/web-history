using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HistoryManager.Collectors;
using HistoryManager.Core.Interfaces;
using HistoryManager.Infrastructure.Queue;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Sync;
using HistoryManager.Infrastructure.Turso;
using HistoryManager.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HistoryManager.App.Services;

/// <summary>
/// Independent headless background sync daemon launched via <c>HistoryManager.App --sync-agent</c>.
/// Runs with zero GUI / Dock / Taskbar presence on both macOS (managed by SMAppService LaunchAgent)
/// and Windows (managed by HKCU Run + detached launch).
/// </summary>
public static class HeadlessSyncAgentHost
{
    public static string BuildAgentPipeName()
    {
        var productionName = BuildProductionAgentPipeName();
        var scope = Environment.GetEnvironmentVariable("HM_AGENT_SCOPE");
        return string.IsNullOrEmpty(scope) ? productionName : productionName + "_" + scope;
    }

    public static string BuildProductionAgentPipeName()
    {
        var user = Environment.UserName ?? "default";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"com.withqq.web-history.agent:{user}")))[..12];
        return $"HistoryManager_Agent_{hash}";
    }

    public static bool IsAgentRunning()
    {
        return TrySendCommand("PING");
    }

    public static bool TryStopRunningAgent()
    {
        return TrySendCommand("STOP");
    }

    public static bool TrySendCommand(string command) => TrySendCommandTo(BuildAgentPipeName(), command);

    public static bool TrySendCommandTo(string pipeName, string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(250);
            var payload = Encoding.UTF8.GetBytes(command + "\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public sealed record AgentCommand(string Action, string? Browser = null, string? ProfileId = null, bool FullRescan = false);

    public static async Task<bool> SendControlAsync(AgentCommand command, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await using var client = new NamedPipeClientStream(".", BuildAgentPipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
            await using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(command).AsMemory(), timeout.Token).ConfigureAwait(false);
            return await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) == "OK";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (IOException) { return false; }
        catch (TimeoutException) { return false; }
    }

    public static int Run(string[] args)
    {
        // Hold the named mutex on this thread for the lifetime of the agent.
        using var mutex = new Mutex(false, BuildProductionAgentPipeName() + "_owner");
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired || IsAgentRunning()) return 0;
        if (BuildAgentPipeName() != BuildProductionAgentPipeName() &&
            TrySendCommandTo(BuildProductionAgentPipeName(), "PING")) return 0;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { cts.Cancel(); } catch { /* ignore */ }
        };

        var parentIndex = Array.IndexOf(args, "--parent-pid");
        if (parentIndex >= 0 && parentIndex + 1 < args.Length && int.TryParse(args[parentIndex + 1], out var parentPid))
            _ = WatchParentAsync(parentPid, cts);

        var services = new ServiceCollection();
        ConfigureHeadlessServices(services);
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("SyncAgent");

        // Listen on named pipe for STOP / PING commands
        var pipeName = BuildAgentPipeName();
        var collector = provider.GetRequiredService<IBackgroundCollectionService>();
        var preferences = provider.GetRequiredService<CollectionPreferenceStore>();
        collector.IsPaused = true; // Do not collect before loading the persisted preference.
        using var preferenceGate = new SemaphoreSlim(1, 1);
        _ = Task.Run(() => ListenForControlCommandsAsync(pipeName, collector, preferences, preferenceGate, cts), cts.Token);

        try
        {
            RunLoopAsync(provider, logger, preferenceGate, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Headless sync agent terminated unexpectedly.");
            return 1;
        }

        return 0;
    }

    private static async Task WatchParentAsync(int parentPid, CancellationTokenSource cts)
    {
        try
        {
            using var parent = System.Diagnostics.Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            cts.Cancel();
        }
        catch (ArgumentException) { cts.Cancel(); }
        catch (OperationCanceledException) { }
    }

    private static async Task RunLoopAsync(ServiceProvider provider, ILogger logger, SemaphoreSlim preferenceGate, CancellationToken ct)
    {
        var settingsStore = provider.GetRequiredService<IConnectionSettingsStore>();
        var credentialStore = provider.GetRequiredService<ICredentialStore>();
        var historyRepo = provider.GetRequiredService<IHistoryRepository>();
        var identityService = provider.GetRequiredService<IInstallationIdentityService>();
        var backgroundCollector = provider.GetRequiredService<IBackgroundCollectionService>();

        var preferences = provider.GetRequiredService<CollectionPreferenceStore>();
        var failures = provider.GetRequiredService<CollectionFailureStore>();
        var started = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await preferenceGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var enabled = await preferences.ReadEnabledAsync(ct).ConfigureAwait(false);
                    if (backgroundCollector.IsPaused == enabled) backgroundCollector.IsPaused = !enabled;
                }
                finally { preferenceGate.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                backgroundCollector.IsPaused = true;
                logger.LogWarning("Collection preference unavailable ({ErrorType}); collection paused.", ex.GetType().Name);
            }
            if (!started)
            {
                try
                {
                    var settings = await settingsStore.LoadAsync(ct).ConfigureAwait(false);
                    var token = await credentialStore.GetSecretAsync(SavedTursoConnectionProvider.TursoTokenSecretKey, ct).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(settings.TursoUrl) && !string.IsNullOrWhiteSpace(token))
                    {
                        await historyRepo.InitializeSchemaAsync(ct).ConfigureAwait(false);
                        var (_, deviceName) = await identityService.GetOrCreateLocalIdentityAsync(ct: ct).ConfigureAwait(false);
                        await identityService.RegisterCurrentDeviceAsync(deviceName, ct).ConfigureAwait(false);

                        backgroundCollector.Start(TimeSpan.FromSeconds(3));
                        started = true;
                        logger.LogInformation("Headless sync agent started and syncing in background.");
                    }
                    else
                    {
                        await failures.WriteAsync("未配置云端地址或无法读取授权信息，请在应用中检查连接设置。", ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Headless sync agent connection failed ({ErrorType}); retrying in 3s.", ex.GetType().Name);
                    try { await failures.WriteAsync(BackgroundCollectionService.DescribeFailure(ex), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception statusEx) { logger.LogWarning("Could not persist collection failure ({ErrorType}).", statusEx.GetType().Name); }
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await backgroundCollector.StopAsync().ConfigureAwait(false);
    }

    private static async Task ListenForControlCommandsAsync(string pipeName, IBackgroundCollectionService collector, CollectionPreferenceStore preferences, SemaphoreSlim preferenceGate, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.Equals(line?.Trim(), "STOP", StringComparison.OrdinalIgnoreCase))
                {
                    cts.Cancel();
                    break;
                }
                if (line is null || line == "PING") continue;
                AgentCommand? command;
                try { command = JsonSerializer.Deserialize<AgentCommand>(line); }
                catch (JsonException) { continue; }
                var accepted = true;
                switch (command?.Action)
                {
                    case "reload-preferences":
                        await preferenceGate.WaitAsync(ct).ConfigureAwait(false);
                        try { collector.IsPaused = !await preferences.ReadEnabledAsync(ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { collector.IsPaused = true; accepted = false; }
                        finally { preferenceGate.Release(); }
                        break;
                    case "scan" when !collector.IsPaused && !string.IsNullOrWhiteSpace(command.Browser) && !string.IsNullOrWhiteSpace(command.ProfileId):
                        collector.RequestScan(command.Browser, command.ProfileId, command.FullRescan); break;
                    default: accepted = false; break;
                }
                await using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(accepted ? "OK" : "ERROR");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(250, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private static void ConfigureHeadlessServices(IServiceCollection services)
    {
        services.AddLogging(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Warning);
        });

        services.AddHttpClient<ITursoPipelineClient, TursoPipelineClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false
        });

        services.AddSingleton<IWindowPlatform, DefaultWindowPlatform>();
        services.AddSingleton<IConnectionSettingsStore, JsonConnectionSettingsStore>();
        services.AddSingleton<ICredentialStore, OsCredentialStore>();
        services.AddSingleton<ITursoConnectionProvider, SavedTursoConnectionProvider>();
        services.AddSingleton<IDeviceRepository, TursoDeviceRepository>();
        services.AddSingleton<IHistoryRepository, TursoHistoryRepository>();
        services.AddSingleton<IInstallationIdentityService, InstallationIdentityService>();
        services.AddSingleton<IBrowserDiscovery, MultiBrowserDiscovery>();
        services.AddSingleton<IPendingQueue, EncryptedSqlitePendingQueue>();
        services.AddSingleton<IHistorySyncOrchestrator, HistorySyncOrchestrator>();
        services.AddSingleton<CollectionPreferenceStore>();
        services.AddSingleton<CollectionFailureStore>();
        services.AddSingleton<IBackgroundCollectionService, BackgroundCollectionService>();
    }
}
