using System.Text.Json;

internal sealed class DebugManager(Workspace workspace) : IDisposable
{
    private readonly SemaphoreSlim control=new(1,1);
    private DapSession? session;
    private static bool Enabled=>Environment.GetEnvironmentVariable("DM_MCP_ALLOW_DEBUG")=="1";
    private static int? Port=>int.TryParse(Environment.GetEnvironmentVariable("DM_MCP_DEBUG_PORT"),out var p)&&p>=1024&&p<=65535?p:null;
    private string Adapter=>workspace.Tool("dm-langserver","DM_MCP_LANGSERVER");
    public string Info()=>JsonSerializer.Serialize(new {enabled=Enabled,port=Port,address="127.0.0.1",adapter=Adapter,
        engine="Selected by SpacemanDMM.toml",launchSupported=false,attachOnly=true,
        coverage="Requires a compatible, explicitly configured local Extools/Auxtools debug hook and matching source/DMB. No DLL installation, launch, arbitrary expression evaluation or variable mutation."});
    private static void Authorize()
    {
        if(!Enabled)throw new InvalidOperationException("Debugging disabled. Set DM_MCP_ALLOW_DEBUG=1 explicitly.");
    }
    private DapSession Require(string id)
    {
        if(session is null||session.Id!=id||!session.IsAlive)throw new InvalidOperationException("No matching live debug adapter session.");
        return session;
    }
    private void Drop(){session?.Dispose();session=null;}
    private static bool Success(JsonElement response)=>response.GetProperty("success").GetBoolean();
    private static object Result(DapSession s,JsonElement response,string? pageKey=null,int offset=0,int limit=30)
    {
        var body=response.TryGetProperty("body",out var b)?b:JsonSerializer.SerializeToElement<object?>(null);
        object? data=body;
        if(pageKey is not null&&body.ValueKind==JsonValueKind.Object&&body.TryGetProperty(pageKey,out var a)&&a.ValueKind==JsonValueKind.Array)
        {
            int start=Math.Clamp(offset,0,a.GetArrayLength());
            var items=new List<JsonElement>();
            int chars=0;
            foreach(var item in a.EnumerateArray().Skip(start).Take(Math.Clamp(limit,1,100)))
            {
                chars+=item.GetRawText().Length;
                if(chars>80_000)break;
                items.Add(item);
            }
            var end=start+items.Count;
            data=new {collection=pageKey,totalReturnedByAdapter=a.GetArrayLength(),offset=start,items,
                nextOffset=end<a.GetArrayLength()&&end>start?(int?)end:null,oversizedItem=end==start&&start<a.GetArrayLength()};
        }
        else if(body.GetRawText().Length>80_000)data=new {truncated=true};
        return new {sessionId=s.Id,success=Success(response),command=response.GetProperty("command").GetString(),
            message=response.TryGetProperty("message",out var m)?m.GetString():null,body=data,status=s.Status()};
    }
    private async Task<JsonElement> Send(DapSession s,string command,object? args,CancellationToken token)
    {
        try{return await s.Request(command,args,token);}
        catch{Drop();throw;}
    }
    private static CancellationTokenSource Timeout(CancellationToken token,int seconds=30)
    {
        var cts=CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }
    public async Task<string> Open(CancellationToken token)
    {
        Authorize();
        using var timeout=Timeout(token,180);
        await control.WaitAsync(timeout.Token);
        try
        {
            if(session?.IsAlive==true)throw new InvalidOperationException("A debug adapter is already open.");
            Drop();
            var dreamseeker=workspace.Tool("DreamSeeker","DM_MCP_DREAMSEEKER");
            var s=new DapSession(workspace.StartInfo(Adapter,["--debugger","--dreamseeker-exe",dreamseeker]),workspace.CurrentRevision);
            session=s;
            var response=await Send(s,"initialize",new {clientID="dm-mcp",adapterID="dm",linesStartAt1=true,columnsStartAt1=true,pathFormat="path",supportsVariableType=true,supportsVariablePaging=false,supportsRunInTerminalRequest=false},timeout.Token);
            var result=JsonSerializer.Serialize(Result(s,response));
            if(!Success(response))Drop();
            return result;
        }
        finally{control.Release();}
    }
    public async Task<string> Attach(string id,CancellationToken token)
    {
        Authorize();
        int port=Port??throw new InvalidOperationException("Set DM_MCP_DEBUG_PORT to the explicitly authorized loopback debug hook port.");
        using var timeout=Timeout(token);
        await control.WaitAsync(timeout.Token);
        try
        {
            var s=Require(id);
            if(s.Attached)throw new InvalidOperationException("Adapter already attached or attaching.");
            if(s.SourceRevision!=workspace.CurrentRevision)throw new InvalidOperationException("Workspace changed since adapter opened; close and reopen.");
            var response=await Send(s,"attach",new {port},timeout.Token);
            if(Success(response))s.Attached=true;
            return JsonSerializer.Serialize(Result(s,response));
        }
        finally{control.Release();}
    }
    public async Task<string> Status(CancellationToken token)
    {
        await control.WaitAsync(token);
        try{return JsonSerializer.Serialize(session?.Status()??new {state="idle"});}
        finally{control.Release();}
    }
    public async Task<string> Events(string id,long after,int limit,CancellationToken token)
    {
        if(after<0)throw new ArgumentException("Negative event cursor.");
        await control.WaitAsync(token);
        try
        {
            if(session is null||session.Id!=id)throw new InvalidOperationException("Unknown debug session.");
            return JsonSerializer.Serialize(session.Events(after,Math.Clamp(limit,1,50)));
        }
        finally{control.Release();}
    }
    public async Task<string> Breakpoints(string id,string file,int[] lines,CancellationToken token)
    {
        Authorize();
        if(lines.Length>100||lines.Any(l=>l<1))throw new ArgumentException("Provide at most 100 positive one-based lines.");
        var path=Path.GetRelativePath(workspace.Root,workspace.FileInRoot(file,".dm"));
        return await Command(id,"setBreakpoints",new {source=new {path},breakpoints=lines.Distinct().Select(line=>new {line}).ToArray(),sourceModified=false},null,null,0,100,token);
    }
    public async Task<string> Configure(string id,bool breakOnRuntime,CancellationToken token)
    {
        Authorize();
        using var timeout=Timeout(token);
        await control.WaitAsync(timeout.Token);
        try
        {
            var s=Require(id);
            if(!s.Ready()||s.Configured)throw new InvalidOperationException("Wait for initialized event after attach; configure only once.");
            var filters=await Send(s,"setExceptionBreakpoints",new {filters=breakOnRuntime?new[]{"runtimes"}:Array.Empty<string>()},timeout.Token);
            if(!Success(filters))return JsonSerializer.Serialize(Result(s,filters));
            var response=await Send(s,"configurationDone",null,timeout.Token);
            if(Success(response))s.Configured=true;
            return JsonSerializer.Serialize(Result(s,response));
        }
        finally{control.Release();}
    }
    private async Task<string> Command(string id,string command,object? args,long? stoppedEpoch,string? pageKey,int offset,int limit,CancellationToken token)
    {
        Authorize();
        using var timeout=Timeout(token);
        await control.WaitAsync(timeout.Token);
        try
        {
            var s=Require(id);
            if(!s.Ready())throw new InvalidOperationException("Wait for initialized event after attach.");
            if(command=="setBreakpoints"&&s.SourceRevision!=workspace.CurrentRevision)throw new InvalidOperationException("Workspace changed since adapter opened; rebuild and reopen before setting breakpoints.");
            if(stoppedEpoch.HasValue&&!s.IsStopped(stoppedEpoch.Value))throw new InvalidOperationException("Stale stop epoch or debuggee is not stopped.");
            if(command!="setBreakpoints"&&!s.Configured)throw new InvalidOperationException("Complete debug configuration first.");
            bool resume=command is "continue" or "next" or "stepIn" or "stepOut";
            if(resume)s.ResumeRequested();
            var response=await Send(s,command,args,timeout.Token);
            // Do not hand out stale frame/variable references if execution changed
            // while a read-only request was in flight.
            if(stoppedEpoch.HasValue&&!resume&&!s.IsStopped(stoppedEpoch.Value))
                throw new InvalidOperationException("Execution changed during inspection; refresh stop epoch.");
            return JsonSerializer.Serialize(Result(s,response,pageKey,offset,limit));
        }
        finally{control.Release();}
    }
    public Task<string> ExceptionInfo(string id,long epoch,long threadId,CancellationToken token)
        =>Command(id,"exceptionInfo",new {threadId},epoch,null,0,1,token);
    public Task<string> Threads(string id,CancellationToken token)=>Command(id,"threads",null,null,"threads",0,100,token);
    public Task<string> Stack(string id,long epoch,long threadId,int offset,int limit,CancellationToken token)
        =>Command(id,"stackTrace",new {threadId},epoch,"stackFrames",offset,limit,token);
    public Task<string> Scopes(string id,long epoch,long frameId,CancellationToken token)
        =>Command(id,"scopes",new {frameId},epoch,"scopes",0,100,token);
    public Task<string> Variables(string id,long epoch,long variablesReference,int offset,int limit,CancellationToken token)
    {
        if(variablesReference<=0)throw new ArgumentException("Expected a positive variable reference.");
        return Command(id,"variables",new {variablesReference},epoch,"variables",offset,limit,token);
    }
    public Task<string> Control(string id,string action,long threadId,long? epoch,CancellationToken token)
    {
        if(action is not ("continue" or "next" or "stepIn" or "stepOut" or "pause"))throw new ArgumentException("Unsupported debug action.");
        if(action!="pause"&&!epoch.HasValue)throw new ArgumentException("Stop epoch required for resume or step.");
        return Command(id,action,new {threadId},action=="pause"?null:epoch,null,0,1,token);
    }
    public async Task<string> Close(string id,CancellationToken token)
    {
        using var timeout=Timeout(token,10);
        await control.WaitAsync(timeout.Token);
        try
        {
            if(session is null||session.Id!=id)throw new InvalidOperationException("Unknown debug session.");
            var s=session;
            bool acknowledged=false;
            try
            {
                if(s.IsAlive&&s.Attached)acknowledged=Success(await s.Request("disconnect",new {terminateDebuggee=false},timeout.Token));
            }
            finally{Drop();}
            return JsonSerializer.Serialize(new {state="closed",sessionId=id,disconnectAcknowledged=acknowledged,terminateDebuggeeRequested=false});
        }
        finally{control.Release();}
    }
    public void Dispose()
    {
        control.Wait();
        try
        {
            if(session?.IsAlive==true&&session.Attached)
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try{session.Request("disconnect",new {terminateDebuggee=false},timeout.Token).GetAwaiter().GetResult();}
                catch(Exception){/* Best effort on shutdown; never terminate external debuggee. */}
            }
            Drop();
        }
        finally{control.Release();control.Dispose();}
    }
}
