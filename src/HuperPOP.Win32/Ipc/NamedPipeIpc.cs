using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace HuperPOP.Win32.Ipc;

public sealed record IpcResponse(bool Ok, string Message, JsonElement? Data = null);

/// <summary>
/// Named Pipe JSON server and client powering `HuperPOP.exe ctl ...` commands and E2E automation.
/// </summary>
public sealed class NamedPipeIpcServer : IDisposable
{
    private readonly string _pipeName;
    private readonly Func<string, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenLoop;

    public NamedPipeIpcServer(string pipeName, Func<string, Task<string>> handler)
    {
        _pipeName = pipeName;
        _handler = handler;
    }

    public void Start()
    {
        if (_listenLoop is not null)
        {
            return;
        }
        _listenLoop = Task.Run(ListenLoopAsync);
    }

    private async Task ListenLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(_cts.Token);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                string? line = await reader.ReadLineAsync(_cts.Token);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    string response = await _handler(line.Trim());
                    await writer.WriteLineAsync(response);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(50, _cts.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

public static class NamedPipeIpcClient
{
    public static async Task<string> SendCommandAsync(
        string pipeName,
        string command,
        int timeoutMs = 4000,
        CancellationToken cancellationToken = default)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeoutMs, cancellationToken);

        await using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);

        await writer.WriteLineAsync(command.AsMemory(), cancellationToken);
        string? resp = await reader.ReadLineAsync(cancellationToken);
        return resp ?? """{"ok":false,"message":"Empty response"}""";
    }
}
