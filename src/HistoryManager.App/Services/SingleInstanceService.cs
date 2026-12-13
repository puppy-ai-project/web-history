using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace HistoryManager.App.Services;

/// <summary>
/// Cross-platform (macOS + Windows) single-instance coordinator using named pipes.
/// When the app is running silently in the background (no tray icon), launching the app again
/// signals the existing instance to bring its main window to the foreground and exits immediately.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private readonly string _pipeName;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;

    public event Action? ShowRequested;

    public SingleInstanceService(string? pipeNameOverride = null)
    {
        _pipeName = pipeNameOverride
            ?? Environment.GetEnvironmentVariable("HM_IPC_PIPE")
            ?? BuildDefaultPipeName();
    }

    private static string BuildDefaultPipeName()
    {
        var user = Environment.UserName ?? "default";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"com.withqq.web-history:{user}")))[..12];
        return $"HistoryManager_IPC_{hash}";
    }

    /// <summary>
    /// Attempts to notify an already-running instance.
    /// Returns true if another instance is already running and was signaled (caller should exit).
    /// </summary>
    public bool TrySignalExistingInstance(bool showWindow)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(250);
            var payload = Encoding.UTF8.GetBytes(showWindow ? "SHOW\n" : "PING\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Starts listening for activation requests from subsequent launches.
    /// </summary>
    public void StartListening()
    {
        if (_cts is not null)
            return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _listenTask = Task.Run(() => ListenLoopAsync(ct), ct);
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.Equals(line?.Trim(), "SHOW", StringComparison.OrdinalIgnoreCase))
                {
                    ShowRequested?.Invoke();
                }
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

    public void Dispose()
    {
        if (_cts is null) return;
        _cts.Cancel();
        _cts.Dispose();
        _cts = null;
    }
}
