using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AeroFuelWpf.Models;

namespace AeroFuelWpf.IpcClient;

public sealed class PipeIpcClient : IAsyncDisposable
{
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCancellation;
    public event Action<DetectDataModel>? OnRealTimeDataReceived;
    public bool IsConnected => _pipe?.IsConnected == true;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        _pipe = new NamedPipeClientStream(".", "AeroFuelPipe", PipeDirection.InOut, PipeOptions.Asynchronous);
        await _pipe.ConnectAsync(cancellationToken);
        _readCancellation = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoopAsync(_readCancellation.Token));
    }

    public async Task SendCommandAsync(int msgType, object payload, CancellationToken cancellationToken = default)
    {
        if (_pipe is null || !IsConnected) throw new InvalidOperationException("IPC pipe is not connected.");
        // Wire framing is newline-delimited JSON; payload is represented as a JSON value.
        var line = JsonSerializer.Serialize(new { msgType, payload }) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        await _pipe.WriteAsync(bytes, cancellationToken);
        await _pipe.FlushAsync(cancellationToken);
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        if (_pipe is null) return;
        using var reader = new StreamReader(_pipe, Encoding.UTF8, leaveOpen: true);
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.GetProperty("msgType").GetInt32() != 101) continue;
                var payload = root.GetProperty("payload").GetRawText();
                var data = JsonSerializer.Deserialize<DetectDataModel>(payload,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (data is not null) OnRealTimeDataReceived?.Invoke(data);
            }
            catch (JsonException) { /* Ignore malformed frames; add structured logging in production. */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _readCancellation?.Cancel();
        _pipe?.Dispose();
        _readCancellation?.Dispose();
        await Task.CompletedTask;
    }
}
