using System.Diagnostics;
using System.Text.Json;

internal sealed class GraphSession : IDisposable
{
    private readonly Process process;
    private long requestChars,responseChars,queryCount;
    internal object Traffic()=>new {queryCount,requestChars,responseChars};
    public bool IsAlive => !process.HasExited;
    internal JsonElement Initialization { get; private set; }
    internal ProcessSample? Sample() => ProcessTelemetry.Sample(process);
    public GraphSession(ProcessStartInfo start)
    {
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dm-mcp-tree.");
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        process.BeginErrorReadLine();
    }
    private async Task<JsonElement> Read(CancellationToken token)
    {
        var line = await process.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException("Semantic tree worker exited.");
        responseChars+=line.Length;
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.Clone();
    }
    public async Task Initialize(CancellationToken token)
    {
        var ready = await Read(token);
        Initialization = ready;
        if (!ready.GetProperty("ready").GetBoolean())
            throw new InvalidOperationException("Semantic tree parse failed: " + ready.GetRawText());
    }
    public async Task<JsonElement> Query(object args, CancellationToken token)
    {
        var request=JsonSerializer.Serialize(args);
        queryCount++;requestChars+=request.Length;
        await process.StandardInput.WriteLineAsync(request.AsMemory(), token);
        await process.StandardInput.FlushAsync(token);
        return await Read(token);
    }
    public void Dispose()
    {
        Workspace.Kill(process);
        process.Dispose();
    }
}
