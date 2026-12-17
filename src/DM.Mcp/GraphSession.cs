using System.Diagnostics;
using System.Text.Json;

internal sealed class GraphSession : IDisposable
{
    private readonly Process process;
    private readonly NativeJsonFrames frames;
    private readonly ResponseFaultStream responseFaults;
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
    // Operator-only end-to-end response corruption for one response in this
    // host. Modes cover malformed/truncated/oversized JSON and a valid frame
    // missing the protocol result object.
    private static readonly string? TestCorruptMode=
        Environment.GetEnvironmentVariable("DM_MCP_TEST_CORRUPT_NATIVE_WORKER_RESPONSES")?.Trim().ToLowerInvariant() switch
        {
            null or ""=>null,
            "malformed"=>"malformed",
            "oversized"=>"oversized",
            "truncated"=>"truncated",
            "missing_result"=>"missing_result",
            var other=>throw new ArgumentException("Unsupported DM_MCP_TEST_CORRUPT_NATIVE_WORKER_RESPONSES mode: "+other)
        };
    private static int testCorruptRemaining=TestCorruptMode is null?0:1;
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
        ProcessContainment.Assign(process);
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        process.BeginErrorReadLine();
        responseFaults=new ResponseFaultStream(process.StandardOutput.BaseStream);
        frames=new NativeJsonFrames(responseFaults,process.StandardInput.BaseStream);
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
        var corrupt=TestCorruptMode is not null&&Interlocked.Decrement(ref testCorruptRemaining)>=0;
        if(corrupt)responseFaults.Arm(TestCorruptMode!);
        try
        {
            await frames.Write(args,token);
            return await Read(token);
        }
        finally
        {
            if(corrupt)responseFaults.Disarm();
        }
    }
    public void Dispose()
    {
        Workspace.Kill(process);
        process.Dispose();
    }
}

internal sealed class ResponseFaultStream(Stream inner):Stream
{
    private static readonly byte[] Malformed="{\"broken\":true,}\n"u8.ToArray();
    private static readonly byte[] Truncated="{\"result\":"u8.ToArray();
    private static readonly byte[] MissingResult="{\"unexpected\":1}\n"u8.ToArray();
    private string? mode;
    private int offset;
    internal void Arm(string corruptionMode){mode=corruptionMode;offset=0;}
    internal void Disarm(){mode=null;offset=0;}
    private int FillFault(Span<byte> buffer)
    {
        if(mode=="oversized")
        {
            if(buffer.Length==0||offset==int.MaxValue)return 0;
            var count=(int)Math.Min(buffer.Length,(long)int.MaxValue-offset);
            buffer[..count].Fill((byte)'x');
            offset+=count;
            return count;
        }
        var payload=mode switch{"malformed"=>Malformed,"truncated"=>Truncated,"missing_result"=>MissingResult,_=>Malformed};
        if(offset>=payload.Length)return 0;
        var take=Math.Min(buffer.Length,payload.Length-offset);
        payload.AsSpan(offset,take).CopyTo(buffer);
        offset+=take;
        return take;
    }
    public override bool CanRead=>inner.CanRead;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
    public override int Read(byte[] buffer,int offset,int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(offset>buffer.Length-count)throw new ArgumentException("Invalid offset/count.");
        if(mode is null)return inner.Read(buffer,offset,count);
        return FillFault(buffer.AsSpan(offset,count));
    }
    public override int Read(Span<byte> buffer)
    {
        if(mode is null)return inner.Read(buffer);
        return FillFault(buffer);
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
    {
        if(mode is null)return await inner.ReadAsync(buffer,cancellationToken);
        return FillFault(buffer.Span);
    }
    public override void Flush(){}
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
