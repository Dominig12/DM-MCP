using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

internal sealed class LspSession : IDisposable
{
    private readonly Process process;
    private readonly Stream input;
    private readonly Stream output;
    private int id;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly Channel<JsonElement> responses = Channel.CreateBounded<JsonElement>(32);
    private readonly Task pump;
    public int Pid => process.Id;
    internal ProcessSample? Sample() => ProcessTelemetry.Sample(process);
    public bool IsAlive => !process.HasExited && !pump.IsCompleted;
    public LspSession(ProcessStartInfo start)
    {
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dm-langserver.");
        ProcessContainment.Assign(process);
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        pump = Pump();
    }
    private async Task Send(object message, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await writeGate.WaitAsync(token);
        try
        {
            await input.WriteAsync(header, token);
            await input.WriteAsync(body, token);
            await input.FlushAsync(token);
        }
        finally { writeGate.Release(); }
    }
    public Task Notify(string method, object parameters, CancellationToken token)
        => Send(new { jsonrpc = "2.0", method, @params = parameters }, token);
    public async Task<JsonElement> Request(string method, object parameters, CancellationToken token)
    {
        var requestId = ++id;
        await Send(new { jsonrpc = "2.0", id = requestId, method, @params = parameters }, token);
        while (true)
        {
            var message = await responses.Reader.ReadAsync(token);
            var messageId = message.GetProperty("id");
            if (messageId.ValueKind != JsonValueKind.Number || messageId.GetInt32() != requestId) continue;
            if (message.TryGetProperty("error", out var error)) throw new InvalidOperationException("LSP: " + error.GetRawText());
            return message.GetProperty("result").Clone();
        }
    }
    private async Task Pump()
    {
        var token = lifetime.Token;
        try
        {
            while (true)
            {
                var message = await Receive(token);
                if (!message.TryGetProperty("id", out var messageId)) continue;
                if (message.TryGetProperty("method", out _))
                {
                    await Send(new { jsonrpc = "2.0", id = messageId, error = new { code = -32601, message = "Client method not supported" } }, token);
                    continue;
                }
                await responses.Writer.WriteAsync(message, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { responses.Writer.TryComplete(); }
        catch (Exception ex) { responses.Writer.TryComplete(ex); }
    }
    private async Task<JsonElement> Receive(CancellationToken token)
    {
        var header = new List<byte>();
        var single = new byte[1];
        while (true)
        {
            await output.ReadExactlyAsync(single.AsMemory(), token);
            header.Add(single[0]);
            if (header.Count > 8192) throw new InvalidDataException("LSP header too large.");
            if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
        }
        var line = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n").FirstOrDefault(s => s.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (line is null || !int.TryParse(line["Content-Length:".Length..].Trim(), out var length) || length < 1 || length > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid LSP Content-Length.");
        var payload = new byte[length];
        await output.ReadExactlyAsync(payload.AsMemory(), token);
        using var doc = JsonDocument.Parse(payload);
        return doc.RootElement.Clone();
    }
    public void Dispose()
    {
        lifetime.Cancel();
        Workspace.Kill(process);
        try { pump.GetAwaiter().GetResult(); } catch { }
        process.Dispose();
        lifetime.Dispose();
        writeGate.Dispose();
    }
}
