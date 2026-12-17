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
    // Operator-only hang injection: the selected global Query ordinal in
    // this host waits on the caller's cancellation token without sending a
    // request. Tests use it to exercise bounded host timeouts and disposal.
    private static readonly int TestHangQuery=
        int.TryParse(Environment.GetEnvironmentVariable("DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES"),out var ordinal)&&
        ordinal is >=1 and <=16?ordinal:0;
    private static int testQueryAttempts;
    internal object Traffic()=>frames.Traffic();
    public bool IsAlive => !process.HasExited;
    internal JsonElement Initialization { get; private set; }
    internal ProcessSample? Sample() => ProcessTelemetry.Sample(process);
    public GraphSession(ProcessStartInfo start)
    {
        start.StandardInputEncoding=new System.Text.UTF8Encoding(false);
        start.Environment["DM_MCP_PARENT_PID"]=Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dm-mcp-tree.");
        NativeWorkerContainment.Assign(process);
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
        if(TestKillQueries>0||TestHangQuery>0)
        {
            var attempt=Interlocked.Increment(ref testQueryAttempts);
            if(TestKillQueries>0&&attempt<=TestKillQueries)Workspace.Kill(process);
            if(TestHangQuery>0&&attempt==TestHangQuery)await Task.Delay(Timeout.Infinite,token);
        }
        await frames.Write(args,token);
        return await Read(token);
    }
    public void Dispose()
    {
        Workspace.Kill(process);
        process.Dispose();
    }
}
