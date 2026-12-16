using System.Diagnostics;
using System.Text.Json;

internal sealed class GraphSession : IDisposable
{
    private readonly Process process;
    private readonly NativeJsonFrames frames;
    internal object Traffic()=>frames.Traffic();
    public bool IsAlive => !process.HasExited;
    internal JsonElement Initialization { get; private set; }
    internal ProcessSample? Sample() => ProcessTelemetry.Sample(process);
    public GraphSession(ProcessStartInfo start)
    {
        start.StandardInputEncoding=new System.Text.UTF8Encoding(false);
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dm-mcp-tree.");
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        process.BeginErrorReadLine();
        frames=new NativeJsonFrames(process.StandardOutput.BaseStream,process.StandardInput.BaseStream);
    }
    private Task<JsonElement> Read(CancellationToken token)=>frames.Read(token);
    public async Task Initialize(CancellationToken token)
    {
        var ready = await Read(token);
        Initialization = ready;
        if (!ready.GetProperty("ready").GetBoolean())
            throw new InvalidOperationException("Semantic tree parse failed: " + ready.GetRawText());
    }
    public async Task<JsonElement> Query(object args, CancellationToken token)
    {
        await frames.Write(args,token);
        return await Read(token);
    }
    public void Dispose()
    {
        Workspace.Kill(process);
        process.Dispose();
    }
}
