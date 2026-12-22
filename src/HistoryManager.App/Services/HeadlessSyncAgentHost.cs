using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HistoryManager.Collectors;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Rules;
using HistoryManager.Infrastructure.MySql;
using HistoryManager.Infrastructure.Queue;
using HistoryManager.Infrastructure.Settings;
using HistoryManager.Infrastructure.Storage;
using HistoryManager.Infrastructure.Sync;
using HistoryManager.Infrastructure.Turso;
using HistoryManager.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HistoryManager.App.Services;

/// <summary>
/// Headless background collection host, launched by the independent agent executable.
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

    public static async Task<bool> SendControlAsync(AgentCommand command, CancellationToken ct = default) =>
        await RequestAsync(JsonSerializer.Serialize(command), ct).ConfigureAwait(false) == "OK";

    public static async Task<BrowserCollectionStatus[]?> ReadProfilesAsync(CancellationToken ct = default)
    {
        var response = await RequestAsync("PROFILES", ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(response)) return null;
        try { return JsonSerializer.Deserialize<BrowserCollectionStatus[]>(response); }
        catch (JsonException) { return null; }
    }

    private static async Task<string?> RequestAsync(string message, CancellationToken ct)
    {
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromMilliseconds(500));
        using var ioTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ioTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await using var client = new NamedPipeClientStream(".", BuildAgentPipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
            await using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(message.AsMemory(), ioTimeout.Token).ConfigureAwait(false);
            return await reader.ReadLineAsync(ioTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (IOException) { return null; }
        catch (TimeoutException) { return null; }
    }

    // Probe the owner before taking the mutex. Network connectivity is independent
    // of process readiness and must not cause a package rollback.
    private static async Task<bool> WaitForMatchingOwnerAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!deadline.IsCancellationRequested)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                using var client = new NamedPipeClientStream(".", BuildAgentPipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(attempt.Token);
                await client.WriteAsync("VERSION\n"u8.ToArray(), attempt.Token);
                using var reader = new StreamReader(client, Encoding.UTF8);
                if (await reader.ReadLineAsync(attempt.Token) == CollectorBuildVersion.Current) return true;
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            if (!deadline.IsCancellationRequested) await Task.Delay(250);
        }
        return false;
    }

    public static int Run(string[] args)
    {
        if (Array.IndexOf(args, "--wait-for-agent") >= 0)
            return WaitForMatchingOwnerAsync().GetAwaiter().GetResult() ? 0 : 1;
        var stopOnly = Array.IndexOf(args, "--stop-agent") >= 0;
        var readyIndex = Array.IndexOf(args, "--handoff-ready");
        var handoff = readyIndex >= 0 && readyIndex + 1 < args.Length;
        var waitForOwner = handoff || Array.IndexOf(args, "--wait-for-owner") >= 0;

        // Create the mutex handle before acknowledging readiness to the old owner.
        using var mutex = new Mutex(false, BuildProductionAgentPipeName() + "_owner");
        if (handoff)
        {
            try { File.WriteAllText(args[readyIndex + 1], "ready"); }
            catch { return 1; }
        }
        // Hold the named mutex on this thread for the lifetime of the agent.
        bool acquired;
        try
        {
            if (stopOnly)
            {
                // The owner may still be initializing or serving another pipe request.
                var deadline = Environment.TickCount64 + 60_000;
                while (!(acquired = mutex.WaitOne(0)) && Environment.TickCount64 < deadline)
                {
                    TryStopRunningAgent();
                    acquired = mutex.WaitOne(500);
                    if (acquired) break;
                }
            }
            else acquired = mutex.WaitOne(waitForOwner ? TimeSpan.FromSeconds(60) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) return stopOnly || waitForOwner ? 1 : 0;
        if (stopOnly) return IsAgentRunning() ? 1 : 0;
        if (IsAgentRunning()) return 0;
        if (BuildAgentPipeName() != BuildProductionAgentPipeName() &&
            TrySendCommandTo(BuildProductionAgentPipeName(), "PING")) return 0;

        using var cts = new CancellationTokenSource();
        var supervised = OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("HM_SUPERVISED") == "1";
        using var termination = supervised ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
        {
            signal.Cancel = true;
            cts.Cancel();
        }) : null;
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

#if !DEBUG
        // Packaged supervisors own replacement detection. Legacy standalone agents
        // retain the original watcher but must not race a supervised handoff.
        if (OperatingSystem.IsMacOS() && parentIndex < 0 && !supervised)
            _ = WatchInstalledAgentAsync(cts, logger);
#endif

        // Listen on named pipe for STOP / PING commands
        var pipeName = BuildAgentPipeName();
        var collector = provider.GetRequiredService<IBackgroundCollectionService>();
        var preferences = provider.GetRequiredService<CollectionPreferenceStore>();
        var progressStore = provider.GetRequiredService<CollectionProgressStore>();
        collector.IsPaused = true; // Do not collect before loading the persisted preference.
        using var preferenceGate = new SemaphoreSlim(1, 1);
        var storageSwitchState = new StorageSwitchState();
        var storageReloadSignal = System.Threading.Channels.Channel.CreateBounded<bool>(
            new System.Threading.Channels.BoundedChannelOptions(1) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite });
        _ = Task.Run(() => ListenForControlCommandsAsync(pipeName, collector, preferences, progressStore, preferenceGate, storageSwitchState, storageReloadSignal, cts), cts.Token);

        // 收到退出信号后，若优雅停机（AppKit 主循环或采集器释放）超过 5 秒仍未结束，强制退出以释放单实例互斥锁，防止僵尸进程阻塞升级与重启
        using var shutdownWatchdog = cts.Token.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Environment.Exit(0);
            });
        });

        var useMacAppKitHost = OperatingSystem.IsMacOS() &&
                               Environment.ProcessPath is { Length: > 0 } procPath &&
                               procPath.Contains(".app/Contents/", StringComparison.Ordinal);

        if (useMacAppKitHost)
        {
            var exitCode = 0;
            var loopTask = Task.Run(async () =>
            {
                try
                {
                    await RunLoopAsync(provider, logger, preferenceGate, storageSwitchState, storageReloadSignal, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Headless sync agent terminated unexpectedly.");
                    exitCode = 1;
                }
                finally
                {
                    MacBackgroundAppHost.Stop();
                }
            });

            using var stopReg = cts.Token.Register(MacBackgroundAppHost.Stop);
            if (!cts.IsCancellationRequested)
            {
                MacBackgroundAppHost.Run(cts.Token);
            }
            try
            {
                loopTask.Wait(TimeSpan.FromSeconds(4));
            }
            catch (AggregateException)
            {
                // Best-effort wait during shutdown
            }
            return exitCode;
        }

        try
        {
            RunLoopAsync(provider, logger, preferenceGate, storageSwitchState, storageReloadSignal, cts.Token).GetAwaiter().GetResult();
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

    private static class MacBackgroundAppHost
    {
        private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
        private const string AppKitLib = "/System/Library/Frameworks/AppKit.framework/AppKit";

        private static IntPtr _nsApp;

        [StructLayout(LayoutKind.Sequential)]
        private struct NSPoint
        {
            public double X;
            public double Y;
        }

        [DllImport(ObjCLib)]
        private static extern IntPtr objc_getClass(string name);

        [DllImport(ObjCLib)]
        private static extern IntPtr sel_registerName(string name);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void(IntPtr receiver, IntPtr selector);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void_IntPtr_Bool(IntPtr receiver, IntPtr selector, IntPtr arg1, [MarshalAs(UnmanagedType.I1)] bool arg2);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool objc_msgSend_Bool_Int64(IntPtr receiver, IntPtr selector, long arg1);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_CreateOtherEvent(
            IntPtr receiver,
            IntPtr selector,
            nuint type,
            NSPoint location,
            nuint modifierFlags,
            double timestamp,
            nint windowNumber,
            IntPtr context,
            short subtype,
            nint data1,
            nint data2);

        public static void Run(CancellationToken ct = default)
        {
            try
            {
                if (ct.IsCancellationRequested) return;
                if (!NativeLibrary.TryLoad(AppKitLib, out _)) return;
                var nsAppCls = objc_getClass("NSApplication");
                if (nsAppCls == IntPtr.Zero) return;
                var app = objc_msgSend_IntPtr(nsAppCls, sel_registerName("sharedApplication"));
                if (app == IntPtr.Zero) return;
                _nsApp = app;
                if (ct.IsCancellationRequested) return;
                // NSApplicationActivationPolicyAccessory (1): background helper, no Dock icon.
                objc_msgSend_Bool_Int64(app, sel_registerName("setActivationPolicy:"), 1);
                if (ct.IsCancellationRequested) return;
                objc_msgSend_Void(app, sel_registerName("run"));
            }
            catch
            {
                // Fall back cleanly if AppKit cannot initialize
            }
        }

        public static void Stop()
        {
            var app = _nsApp;
            if (app == IntPtr.Zero) return;
            try
            {
                objc_msgSend_Void_IntPtr(app, sel_registerName("stop:"), IntPtr.Zero);
                var evCls = objc_getClass("NSEvent");
                if (evCls != IntPtr.Zero)
                {
                    // NSEventTypeApplicationDefined = 15; wakes [NSApp run] immediately so stop: takes effect.
                    var ev = objc_msgSend_CreateOtherEvent(
                        evCls,
                        sel_registerName("otherEventWithType:location:modifierFlags:timestamp:windowNumber:context:subtype:data1:data2:"),
                        15,
                        default,
                        0,
                        0,
                        0,
                        IntPtr.Zero,
                        0,
                        0,
                        0);
                    if (ev != IntPtr.Zero)
                    {
                        objc_msgSend_Void_IntPtr_Bool(app, sel_registerName("postEvent:atStart:"), ev, true);
                    }
                }
            }
            catch
            {
                // Best-effort shutdown
            }
        }
    }

    private static async Task WatchInstalledAgentAsync(CancellationTokenSource cts, ILogger logger)
    {
        var assemblyPath = typeof(HeadlessSyncAgentHost).Assembly.Location;
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !executable.Contains(".app/Contents/Helpers/", StringComparison.Ordinal)) return;
        var helper = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..", ".."));
        byte[] original;
        try { original = SHA256.HashData(await File.ReadAllBytesAsync(assemblyPath, cts.Token)); }
        catch (Exception ex) { logger.LogWarning(ex, "Unable to monitor installed agent."); return; }
        while (!cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                var current = SHA256.HashData(await File.ReadAllBytesAsync(assemblyPath, cts.Token));
                if (original.AsSpan().SequenceEqual(current)) continue;
                // A Finder replacement can briefly leave a partially copied bundle. Wait
                // until the executable and managed code have stopped changing.
                await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
                var stable = SHA256.HashData(await File.ReadAllBytesAsync(assemblyPath, cts.Token));
                if (!current.AsSpan().SequenceEqual(stable) || !File.Exists(executable)) continue;
                var marker = Path.Combine(Path.GetTempPath(), $"historymanager-handoff-{Guid.NewGuid():N}");
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                    foreach (var arg in new[] { "-n", "-g", "-j", helper, "--args", "--sync-agent", "--handoff-ready", marker }) psi.ArgumentList.Add(arg);
                    using var launcher = System.Diagnostics.Process.Start(psi);
                    if (launcher is null) continue;
                    await launcher.WaitForExitAsync(cts.Token);
                    if (launcher.ExitCode != 0) continue;
                    for (var i = 0; i < 100 && !File.Exists(marker); i++) await Task.Delay(100, cts.Token);
                    if (!File.Exists(marker)) continue;
                    cts.Cancel();
                    return;
                }
                finally { try { File.Delete(marker); } catch { } }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Agent update handoff failed; will retry."); }
        }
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

    private static async Task<bool> IsStorageConfiguredAsync(
        ConnectionSettings settings,
        ICredentialStore credentialStore,
        CancellationToken ct)
    {
        var providerId = StorageTargetKey.NormalizeProviderId(settings.CloudProviderId);
        if (providerId == StorageTargetKey.MySqlProviderId)
        {
            return !string.IsNullOrWhiteSpace(settings.MysqlHost)
                && !string.IsNullOrWhiteSpace(settings.MysqlDatabase)
                && !string.IsNullOrWhiteSpace(settings.MysqlUsername);
        }

        var token = await credentialStore.GetSecretAsync(SavedTursoConnectionProvider.TursoTokenSecretKey, ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(settings.TursoUrl) && !string.IsNullOrWhiteSpace(token);
    }

    private sealed class StorageSwitchState
    {
        private long _holdUntilTick;
        public bool IsHolding => Environment.TickCount64 < Volatile.Read(ref _holdUntilTick);
        public void BeginHold(TimeSpan duration) => Volatile.Write(ref _holdUntilTick, Environment.TickCount64 + (long)duration.TotalMilliseconds);
        public void ReleaseHold() => Volatile.Write(ref _holdUntilTick, 0);
    }

    private static async Task RunLoopAsync(
        ServiceProvider provider,
        ILogger logger,
        SemaphoreSlim preferenceGate,
        StorageSwitchState storageSwitchState,
        System.Threading.Channels.Channel<bool> storageReloadSignal,
        CancellationToken ct)
    {
        var settingsStore = provider.GetRequiredService<IConnectionSettingsStore>();
        var credentialStore = provider.GetRequiredService<ICredentialStore>();
        var historyRepo = provider.GetRequiredService<IHistoryRepository>();
        var identityService = provider.GetRequiredService<IInstallationIdentityService>();
        var backgroundCollector = provider.GetRequiredService<IBackgroundCollectionService>();

        var preferences = provider.GetRequiredService<CollectionPreferenceStore>();
        var failures = provider.GetRequiredService<CollectionFailureStore>();
        var progress = provider.GetRequiredService<CollectionProgressStore>();
        var started = false;
        string? activeTargetKey = null;
        while (!ct.IsCancellationRequested)
        {
            while (storageReloadSignal.Reader.TryRead(out _)) { }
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

            try
            {
                if (storageSwitchState.IsHolding)
                {
                    if (started)
                    {
                        try
        {
            await backgroundCollector.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Background collector did not stop within 3s; proceeding with agent shutdown.");
        }
                        started = false;
                        activeTargetKey = null;
                    }
                }
                else
                {
                    var settings = await settingsStore.LoadAsync(ct).ConfigureAwait(false);
                    var currentTargetKey = StorageTargetKey.Compute(settings);
                    var isConfigured = await IsStorageConfiguredAsync(settings, credentialStore, ct).ConfigureAwait(false);

                    // 数据源已切换或配置清空时，立刻停止对旧数据源的后台采集并重新初始化新数据源
                    if (started && (!isConfigured || !string.Equals(activeTargetKey, currentTargetKey, StringComparison.Ordinal)))
                    {
                        logger.LogInformation("Storage target changed ({Old} -> {New}); restarting collector for new target.", activeTargetKey, currentTargetKey);
                        try
        {
            await backgroundCollector.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Background collector did not stop within 3s; proceeding with agent shutdown.");
        }
                        started = false;
                        activeTargetKey = null;
                        try { failures.Clear(); } catch { /* ignore */ }
                        try { progress.Clear(); } catch { /* ignore */ }
                    }

                    if (!started)
                    {
                        if (isConfigured && !string.IsNullOrEmpty(currentTargetKey))
                        {
                            await HistorySchemaStartup.InitializeAsync(historyRepo, currentTargetKey, ct).ConfigureAwait(false);
                            var (_, deviceName) = await identityService.GetOrCreateLocalIdentityAsync(ct: ct).ConfigureAwait(false);
                            await identityService.RegisterCurrentDeviceAsync(deviceName, ct).ConfigureAwait(false);

                            activeTargetKey = currentTargetKey;
                            backgroundCollector.Start(TimeSpan.FromSeconds(3));
                            started = true;
                            logger.LogInformation("Headless sync agent started and syncing in background ({Target}).", currentTargetKey);
                        }
                        else
                        {
                            await failures.WriteAsync("未配置云端存储或无法读取授权信息，请在应用中检查存储设置。", ct).ConfigureAwait(false);
                        }
                    }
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

            try
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                delayCts.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    await storageReloadSignal.Reader.WaitToReadAsync(delayCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Normal 3s poll interval elapsed
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        try
        {
            await backgroundCollector.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Background collector did not stop within 3s; proceeding with agent shutdown.");
        }
    }

    private static async Task ListenForControlCommandsAsync(
        string pipeName,
        IBackgroundCollectionService collector,
        CollectionPreferenceStore preferences,
        CollectionProgressStore progressStore,
        SemaphoreSlim preferenceGate,
        StorageSwitchState storageSwitchState,
        System.Threading.Channels.Channel<bool> storageReloadSignal,
        CancellationTokenSource cts)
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
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                // A disconnected or stalled client must not monopolize the only listener.
                using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
                request.CancelAfter(TimeSpan.FromSeconds(5));
                string? line;
                try { line = await reader.ReadLineAsync(request.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
                if (string.Equals(line?.Trim(), "STOP", StringComparison.OrdinalIgnoreCase))
                {
                    cts.Cancel();
                    break;
                }
                if (line == "PROFILES")
                {
                    var payload = JsonSerializer.Serialize(collector.IsPaused ? null : collector.ProfileSnapshot);
                    await server.WriteAsync(Encoding.UTF8.GetBytes(payload + "\n"), request.Token);
                    continue;
                }
                if (line == "VERSION")
                {
                    await using var versionWriter = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
                    await versionWriter.WriteLineAsync(CollectorBuildVersion.Current);
                    continue;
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
                    case "prepare-switch":
                        // 在前台改写 settings.json 切换数据源之前，先同步停稳旧采集任务并清空旧进度，彻底杜绝串库写入
                        storageSwitchState.BeginHold(TimeSpan.FromSeconds(30));
                        await collector.StopAsync().ConfigureAwait(false);
                        try { progressStore.Clear(); } catch { /* ignore */ }
                        break;
                    case "reload-storage":
                        storageSwitchState.ReleaseHold();
                        try { progressStore.Clear(); } catch { /* ignore */ }
                        storageReloadSignal.Writer.TryWrite(true);
                        break;
                    case "scan" when !collector.IsPaused && !string.IsNullOrWhiteSpace(command.Browser) && !string.IsNullOrWhiteSpace(command.ProfileId):
                        collector.RequestScan(command.Browser, command.ProfileId, command.FullRescan); break;
                    default: accepted = false; break;
                }
                await using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(accepted ? "OK" : "ERROR");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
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
        services.AddSingleton<IMySqlConnectionProvider, SavedMySqlConnectionProvider>();
        services.AddSingleton<TursoDeviceRepository>();
        services.AddSingleton<MySqlDeviceRepository>();
        services.AddSingleton<IDeviceRepository, RoutingDeviceRepository>();
        services.AddSingleton<TursoHistoryRepository>();
        services.AddSingleton<MySqlHistoryRepository>();
        services.AddSingleton<IHistoryRepository, RoutingHistoryRepository>();
        services.AddSingleton<IInstallationIdentityService, InstallationIdentityService>();
        services.AddSingleton<IBrowserDiscovery, MultiBrowserDiscovery>();
        services.AddSingleton<IPendingQueue, EncryptedSqlitePendingQueue>();
        services.AddSingleton<IHistorySyncOrchestrator, HistorySyncOrchestrator>();
        services.AddSingleton<CollectionPreferenceStore>();
        services.AddSingleton<CollectionFailureStore>();
        services.AddSingleton<CollectionProgressStore>();
        services.AddSingleton<IBackgroundCollectionService, BackgroundCollectionService>();
    }
}
