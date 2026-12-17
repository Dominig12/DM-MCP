using System.Diagnostics;
using System.Text.Json;

internal sealed class GraphSession : IDisposable
{
    private readonly Process process;
    private readonly NativeJsonFrames frames;
    // Operator-only fault injection for native worker restart tests. No MCP
    // request can set environment variables. The first N Query calls across
    // workers in this host terminate their worker before writing the request.
    private static readonly int TestKillQueries=
        int.TryParse(Environment.GetEnvironmentVariable("DM_MCP_TEST_KILL_NATIVE_WORKER_QUERIES"),out var count)&&
        count is >=1 and <=16?count:0;
    private static int testQueryAttempts;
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
        if(TestKillQueries>0&&Interlocked.Increment(ref testQueryAttempts)<=TestKillQueries)
            Workspace.Kill(process);
        await frames.Write(args,token);
        return await Read(token);
    }
    public void Dispose()
    {
        Workspace.Kill(process);
        process.Dispose();
    }
}
