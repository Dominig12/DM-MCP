using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

internal sealed class DapSession : IDisposable
{
    private readonly Process process;
    private readonly Stream input;
    private readonly Stream output;
    private readonly CancellationTokenSource lifetime=new();
    private readonly Channel<JsonElement> responses=Channel.CreateBounded<JsonElement>(8);
    private readonly Task pump;
    private readonly object sync=new();
    private readonly Queue<JsonElement> events=new();
    private int requestSequence;
    private long eventSequence;
    private long epoch;
    private bool initialized;
    private bool terminated;
    private string execution="unknown";
    private const int MaxMessage=8*1024*1024;
    internal string Id {get;}=Guid.NewGuid().ToString("N");
    internal bool IsAlive=>!process.HasExited&&!pump.IsCompleted;
    internal long SourceRevision {get;}
    internal bool Attached {get;set;}
    internal bool Configured {get;set;}
    internal DapSession(ProcessStartInfo start,long sourceRevision)
    {
        SourceRevision=sourceRevision;
        process=Process.Start(start)??throw new InvalidOperationException("Could not start debug adapter.");
        ProcessContainment.Assign(process);
        input=process.StandardInput.BaseStream;
        output=process.StandardOutput.BaseStream;
        process.ErrorDataReceived+=(_,_)=>{};
        process.BeginErrorReadLine();
        pump=Pump();
    }
    private async Task<JsonElement> Receive(CancellationToken token)
    {
        var header=new List<byte>();
        var single=new byte[1];
        while(header.Count<8192)
        {
            await output.ReadExactlyAsync(single.AsMemory(),token);
            header.Add(single[0]);
            int n=header.Count;
            if(n>=4&&header[n-4]==13&&header[n-3]==10&&header[n-2]==13&&header[n-1]==10)break;
        }
        var text=Encoding.ASCII.GetString(header.ToArray());
        if(!text.EndsWith("\r\n\r\n",StringComparison.Ordinal))throw new IOException("DAP header too large.");
        var lengths=text.Split("\r\n").Where(x=>x.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)).ToArray();
        if(lengths.Length!=1||!int.TryParse(lengths[0].AsSpan("Content-Length:".Length).Trim(),out var length)||length<=0||length>MaxMessage)
            throw new IOException("Invalid DAP message length.");
        var body=new byte[length];
        await output.ReadExactlyAsync(body.AsMemory(),token);
        using var doc=JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }
    private static string? Field(JsonElement body,string name,int max=2048)
    {
        if(body.ValueKind!=JsonValueKind.Object||!body.TryGetProperty(name,out var v)||v.ValueKind!=JsonValueKind.String)return null;
        var s=v.GetString()!;
        return s.Length<=max?s:s[..max];
    }
    private static long? Number(JsonElement body,string name)
        =>body.ValueKind==JsonValueKind.Object&&body.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt64(out var n)?n:null;
    private void Event(JsonElement message)
    {
        var name=message.GetProperty("event").GetString();
        var body=message.TryGetProperty("body",out var b)?b:default;
        lock(sync)
        {
            switch(name)
            {
                case "initialized":initialized=true;break;
                case "stopped":execution="stopped";epoch++;break;
                case "continued":execution="running";epoch++;break;
                case "terminated":case "exited":terminated=true;execution="terminated";epoch++;break;
            }
            events.Enqueue(JsonSerializer.SerializeToElement(new {sequence=++eventSequence,eventName=name,epoch,
                reason=Field(body,"reason"),description=Field(body,"description"),threadId=Number(body,"threadId"),
                category=Field(body,"category"),output=Field(body,"output"),exitCode=Number(body,"exitCode")}));
            while(events.Count>256)events.Dequeue();
        }
    }
    private async Task Pump()
    {
        try
        {
            while(!lifetime.IsCancellationRequested)
            {
                var message=await Receive(lifetime.Token);
                switch(message.GetProperty("type").GetString())
                {
                    case "event":Event(message);break;
                    case "response":await responses.Writer.WriteAsync(message,lifetime.Token);break;
                    default:throw new IOException("Unexpected DAP message; reverse requests are not supported.");
                }
            }
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){responses.Writer.TryComplete();}
        catch(Exception ex){responses.Writer.TryComplete(ex);}
        finally{responses.Writer.TryComplete();lock(sync){terminated=true;execution="terminated";epoch++;}}
    }
    internal async Task<JsonElement> Request(string command,object? arguments,CancellationToken token)
    {
        int seq=++requestSequence;
        var body=JsonSerializer.SerializeToUtf8Bytes(new {seq,type="request",command,arguments});
        await input.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"),token);
        await input.WriteAsync(body,token);
        await input.FlushAsync(token);
        var reply=await responses.Reader.ReadAsync(token);
        if(!reply.TryGetProperty("request_seq",out var request)||request.GetInt32()!=seq||
            !reply.TryGetProperty("command",out var received)||received.GetString()!=command)
            throw new IOException("DAP response does not match request.");
        return reply;
    }
    internal object Status()
    {
        lock(sync)return new {sessionId=Id,adapterPid=process.Id,adapterAlive=IsAlive,attached=Attached,configured=Configured,sourceRevision=SourceRevision,
            initialized,terminated,execution,epoch,lastEventSequence=eventSequence,
            coverage="Adapter events, not independent proof of debuggee state."};
    }
    internal bool Ready()
    {
        lock(sync)return Attached&&initialized&&!terminated;
    }
    internal bool IsStopped(long expectedEpoch)
    {
        lock(sync)return Configured&&!terminated&&execution=="stopped"&&epoch==expectedEpoch;
    }
    internal void ResumeRequested()
    {
        lock(sync){execution="unknown";epoch++;}
    }
    internal object Events(long after,int limit)
    {
        lock(sync)
        {
            if(after>eventSequence)throw new ArgumentException("Cursor exceeds the current debug session.");
            var oldest=events.Count==0?eventSequence+1:events.Peek().GetProperty("sequence").GetInt64();
            var items=events.Where(e=>e.GetProperty("sequence").GetInt64()>after).Take(limit).ToArray();
            return new {sessionId=Id,items,nextAfter=items.Length==0?after:items[^1].GetProperty("sequence").GetInt64(),
                lastEventSequence=eventSequence,droppedBeforeCursor=after<oldest-1,oldestSequence=oldest};
        }
    }
    public void Dispose()
    {
        lifetime.Cancel();
        Workspace.Kill(process);
        try{pump.Wait(TimeSpan.FromSeconds(2));}catch(AggregateException){}
        process.Dispose();
        lifetime.Dispose();
    }
}
