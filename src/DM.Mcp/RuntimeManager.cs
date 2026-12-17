using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Owns only the process it started; no arbitrary PID attachment or shell.
internal sealed class RuntimeManager(Workspace workspace) : IDisposable
{
    private sealed record Plan(string executable,string file,int port,string security,string[] arguments);
    private sealed class Session(Plan plan,Process process)
    {
        internal readonly Plan Plan=plan;
        internal readonly Process Process=process;
        internal readonly string Id=Guid.NewGuid().ToString("N");
        internal readonly DateTimeOffset Started=DateTimeOffset.UtcNow;
        internal long SourceRevision;
        internal RuntimeBuildLink? BuildLink;
        internal readonly object Sync=new();
        internal readonly Queue<RuntimeIncidents.Line> Lines=new();
        internal readonly CancellationTokenSource CaptureCancellation=new();
        internal Task Capture=Task.CompletedTask;
        internal long Sequence;
        internal int Chars;
        internal bool StopRequested;
        internal string? CaptureError;
    }
    private readonly SemaphoreSlim control=new(1,1);
    private Session? session;
    private const int MaxLines=4000;
    private const int MaxChars=512_000;
    private const int MaxLineChars=2048;
    private static readonly Regex RuntimeHeader=new(
        @"(?:^|\]\s*)(?:runtime error|runtime error in [^:]+):\s*(?<message>.+)$",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.Compiled);
    private static bool Enabled => Environment.GetEnvironmentVariable("DM_MCP_ALLOW_RUNTIME")=="1";
    private static bool TrustedEnabled => Environment.GetEnvironmentVariable("DM_MCP_ALLOW_TRUSTED_RUNTIME")=="1";
    private static void Authorize(string security)
    {
        if(!Enabled)throw new InvalidOperationException("Runtime disabled. Explicitly set DM_MCP_ALLOW_RUNTIME=1.");
        if(security=="trusted"&&!TrustedEnabled)
            throw new InvalidOperationException("Trusted runtime disabled. Set DM_MCP_ALLOW_TRUSTED_RUNTIME=1 explicitly.");
    }
    private string ResolveFile(string file)
    {
        if(string.IsNullOrWhiteSpace(file))file=Path.ChangeExtension(workspace.Dme(),".dmb");
        var full=workspace.FileInRoot(file,".dmb");
        var current=workspace.Root;
        foreach(var part in Path.GetRelativePath(workspace.Root,full).Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))
        {
            current=Path.Combine(current,part);
            if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                throw new ArgumentException("Linked runtime artifact paths are not supported.");
        }
        return full;
    }
    private Plan MakePlan(string file,int port,string security)
    {
        if(port!=0&&(port<1024||port>65535))throw new ArgumentException("Port must be 0 (automatic) or 1024..65535.");
        if(security is not ("safe" or "ultrasafe" or "trusted"))throw new ArgumentException("Security must be safe, ultrasafe or trusted.");
        var full=ResolveFile(file);
        var executable=workspace.Tool("DreamDaemon","DM_MCP_DREAMDAEMON");
        return new(executable,full,port,security,[full,port.ToString(CultureInfo.InvariantCulture),"-ip","127.0.0.1","-invisible","-close","-"+security]);
    }
    public string Info(string file,int port,string security)
    {
        var executable=workspace.Tool("DreamDaemon","DM_MCP_DREAMDAEMON");
        // Default inspection remains useful before the project has been compiled.
        string? defaultArtifact=null;
        try{defaultArtifact=Path.ChangeExtension(workspace.Dme(),".dmb");}
        catch(InvalidOperationException){}
        catch(ArgumentException){}
        var plan=string.IsNullOrWhiteSpace(file)?null:MakePlan(file,port,security);
        return JsonSerializer.Serialize(new {enabled=Enabled,trustedEnabled=TrustedEnabled,executable,
            defaultArtifact,artifactExists=defaultArtifact is not null&&File.Exists(defaultArtifact),plan,
            bindAddress="127.0.0.1",securityModes=new[]{"safe","ultrasafe","trusted"},
            maxRetainedLines=MaxLines,maxRetainedChars=MaxChars,maxLineChars=MaxLineChars,
            coverage="Requested loopback bind and invisible mode; not an OS sandbox or verified network isolation. Only trusted local projects. Process start is not world readiness."});
    }
    private static bool Running(Session s)=>!s.Process.HasExited;
    private static object State(Session? s)
    {
        if(s is null)return new {state="idle",sessionId=(string?)null};
        var alive=Running(s);
        lock(s.Sync)
        {
            return new {state=alive?"running":s.StopRequested?"stopped":"exited",sessionId=s.Id,pid=s.Process.Id,
                file=s.Plan.file,sourceRevision=s.SourceRevision,buildLink=s.BuildLink,
                buildLinkStatus=s.BuildLink is null?"untracked":"observed_before_launch",
                requestedPort=s.Plan.port,bindAddress="127.0.0.1",security=s.Plan.security,
                startedUtc=s.Started,uptimeSeconds=alive?(double?)(DateTimeOffset.UtcNow-s.Started).TotalSeconds:null,
                exitCode=alive?(int?)null:s.Process.ExitCode,process=alive?ProcessTelemetry.Sample(s.Process):null,
                stopRequested=s.StopRequested,captureComplete=s.Capture.IsCompleted,captureError=s.CaptureError,
                lastSequence=s.Sequence,retainedLines=s.Lines.Count,
                readiness="not_verified"};
        }
    }
    public async Task<string> Status(CancellationToken token)
    {
        await control.WaitAsync(token);
        try{return JsonSerializer.Serialize(State(session));}
        finally{control.Release();}
    }
    private static void Append(Session s,string stream,StringBuilder line,bool truncated)
    {
        var text=line.ToString();
        if(text.EndsWith('\r'))text=text[..^1];
        lock(s.Sync)
        {
            var entry=new RuntimeIncidents.Line(++s.Sequence,DateTimeOffset.UtcNow,stream,text,truncated);
            s.Lines.Enqueue(entry);
            s.Chars+=text.Length;
            while(s.Lines.Count>MaxLines||s.Chars>MaxChars)s.Chars-=s.Lines.Dequeue().text.Length;
        }
    }
    private static async Task Pump(Session s,StreamReader reader,string stream)
    {
        var buffer=new char[4096];
        var line=new StringBuilder();
        var truncated=false;
        try
        {
            int n;
            while((n=await reader.ReadAsync(buffer.AsMemory(),s.CaptureCancellation.Token))>0)
            {
                for(var i=0;i<n;i++)
                {
                    if(buffer[i]=='\n'){Append(s,stream,line,truncated);line.Clear();truncated=false;}
                    else if(line.Length<MaxLineChars)line.Append(buffer[i]);
                    else truncated=true;
                }
            }
        }
        catch(OperationCanceledException) when(s.CaptureCancellation.IsCancellationRequested){}
        catch(Exception ex) when(ex is IOException or InvalidOperationException)
        {lock(s.Sync)s.CaptureError=ex.GetType().Name;}
        finally{if(line.Length>0||truncated)Append(s,stream,line,truncated);}
    }
    private async Task Retire(Session s)
    {
        if(Running(s))throw new InvalidOperationException("Cannot discard an active runtime.");
        try{await s.Capture.WaitAsync(TimeSpan.FromSeconds(2));}
        catch(TimeoutException)
        {
            s.CaptureCancellation.Cancel();
            try{await s.Capture.WaitAsync(TimeSpan.FromSeconds(2));}catch(TimeoutException){}
        }
        s.Process.Dispose();
        s.CaptureCancellation.Dispose();
    }
    private async Task StartCore(Plan plan,CancellationToken token,RuntimeBuildLink? buildLink=null)
    {
        if(session is not null)
        {
            if(Running(session))throw new InvalidOperationException("A managed runtime is already running. Stop or restart it first.");
            await Retire(session);
            session=null;
        }
        token.ThrowIfCancellationRequested();
        Authorize(plan.security);
        var revision=workspace.CurrentRevision;
        if(buildLink is not null&&revision!=buildLink.observedRevision)
            throw new InvalidOperationException("Source revision changed after build observation; runtime not launched.");
        var start=workspace.StartInfo(plan.executable,plan.arguments);
        start.WorkingDirectory=Path.GetDirectoryName(plan.file)!;
        var process=Process.Start(start)??throw new InvalidOperationException("Could not start DreamDaemon.");
        ProcessContainment.Assign(process);
        var s=new Session(plan,process){SourceRevision=revision,BuildLink=buildLink};
        session=s;
        try
        {
            process.StandardInput.Close();
            s.Capture=Task.WhenAll(Pump(s,process.StandardOutput,"stdout"),Pump(s,process.StandardError,"stderr"));
        }
        catch
        {
            Workspace.Kill(process);
            throw;
        }
    }
    public async Task<string> Start(string file,int port,string security,CancellationToken token,string? expectedBuildId=null)
    {
        Authorize(security);
        await control.WaitAsync(token);
        try
        {
            var plan=MakePlan(file,port,security);
            if(session is not null&&Running(session))throw new InvalidOperationException("A managed runtime is already running. Stop or restart it first.");
            if(expectedBuildId is null)await StartCore(plan,token);
            else await workspace.Builds.WithLaunchGuard(expectedBuildId,plan.file,(link,ct)=>StartCore(plan,ct,link),token);
            return JsonSerializer.Serialize(State(session));
        }
        finally{control.Release();}
    }
    private static void CheckSession(Session s,string? expectedSession)
    {
        if(expectedSession is not null&&expectedSession!=s.Id)
            throw new InvalidOperationException("Runtime session changed; fetch current status.");
    }
    private async Task StopCore(Session s)
    {
        if(Running(s))
        {
            s.StopRequested=true;
            Workspace.Kill(s.Process);
            if(Running(s))throw new InvalidOperationException("Managed process could not be terminated.");
        }
        try{await s.Capture.WaitAsync(TimeSpan.FromSeconds(2));}
        catch(TimeoutException){s.CaptureCancellation.Cancel();}
    }
    public async Task<string> Stop(string? expectedSession,CancellationToken token)
    {
        await control.WaitAsync(token);
        try
        {
            if(session is not null){CheckSession(session,expectedSession);await StopCore(session);}
            return JsonSerializer.Serialize(State(session));
        }
        finally{control.Release();}
    }
    public async Task<string> Restart(string? expectedSession,CancellationToken token,string? expectedBuildId=null)
    {
        await control.WaitAsync(token);
        try
        {
            var previous=session??throw new InvalidOperationException("No managed runtime to restart.");
            CheckSession(previous,expectedSession);
            Authorize(previous.Plan.security);
            var plan=MakePlan(previous.Plan.file,previous.Plan.port,previous.Plan.security);
            // Preserve a previously guarded session's requirement unless
            // the caller explicitly selects another tracked build.
            var buildId=expectedBuildId??previous.BuildLink?.buildId;
            if(buildId is null)
            {
                await StopCore(previous);
                await StartCore(plan,token);
            }
            else await workspace.Builds.WithLaunchGuard(buildId,plan.file,async (link,ct)=>{
                // Check before stopping the old process. A failure after
                // stopping (e.g. a concurrent edit) may leave it stopped.
                ct.ThrowIfCancellationRequested();
                if(workspace.CurrentRevision!=link.observedRevision)
                    throw new InvalidOperationException("Source revision changed before restart.");
                await StopCore(previous);
                await StartCore(plan,ct,link);
            },token);
            return JsonSerializer.Serialize(State(session));
        }
        finally{control.Release();}
    }
    public async Task<string> Logs(long after,int limit,string stream,string query,string? expectedSession,bool errorsOnly,CancellationToken token)
    {
        if(after<0)throw new ArgumentException("after must be nonnegative.");
        if(query.Length>2048)throw new ArgumentException("Log query exceeds 2048 characters.");
        if(stream is not ("all" or "stdout" or "stderr"))throw new ArgumentException("Unknown stream.");
        await control.WaitAsync(token);
        try
        {
            var s=session;
            if(s is null)return JsonSerializer.Serialize(new {state="idle",items=Array.Empty<object>(),nextAfter=after});
            CheckSession(s,expectedSession);
            lock(s.Sync)
            {
                var oldest=s.Lines.Count==0?s.Sequence+1:s.Lines.Peek().sequence;
                var dropped=after<oldest-1;
                var items=new List<object>();
                var chars=0;
                if(after>s.Sequence)throw new ArgumentException("Cursor exceeds the current session sequence.");
                var cursor=after;
                bool hasMore=false;
                foreach(var line in s.Lines)
                {
                    if(line.sequence<=after)continue;
                    var match=errorsOnly?RuntimeHeader.Match(line.text):null;
                    if((stream!="all"&&line.stream!=stream)||!line.text.Contains(query,StringComparison.OrdinalIgnoreCase)||
                        (errorsOnly&&match?.Success!=true))
                    {cursor=line.sequence;continue;}
                    var entry=new {line.sequence,line.observedUtc,line.stream,line.text,line.truncated,
                        message=match?.Success==true?match.Groups["message"].Value:null};
                    var size=JsonSerializer.Serialize(entry).Length;
                    if(items.Count>=Math.Clamp(limit,1,100)||chars+size>80_000){hasMore=true;break;}
                    items.Add(entry);chars+=size;cursor=line.sequence;
                }
                return JsonSerializer.Serialize(new {sessionId=s.Id,after,nextAfter=cursor,hasMore,
                    droppedBeforeCursor=dropped,oldestSequence=oldest,lastSequence=s.Sequence,retainedLines=s.Lines.Count,
                    captureComplete=s.Capture.IsCompleted,items,
                    coverage=errorsOnly?"Best-effort runtime error headers from retained stdout/stderr; no stack reconstruction or error-count completeness.":"Bounded stdout/stderr; arrival order across streams may differ from emission order. Files and external logging sinks are not captured."});
            }
        }
        finally{control.Release();}
    }
    private async Task<(string id,long revision,long last,long oldest,bool complete,RuntimeIncidents.Line[] lines,RuntimeBuildLink? buildLink)> Snapshot(string id,long? through,CancellationToken token)
    {
        await control.WaitAsync(token);
        try
        {
            var s=session??throw new InvalidOperationException("No managed runtime session.");
            CheckSession(s,id);
            lock(s.Sync)
            {
                var last=through??s.Sequence;
                if(last<0||last>s.Sequence)throw new ArgumentException("Snapshot cursor outside current session.");
                var oldest=s.Lines.Count==0?s.Sequence+1:s.Lines.Peek().sequence;
                return(s.Id,s.SourceRevision,last,oldest,s.Capture.IsCompleted,s.Lines.Where(l=>l.sequence<=last).ToArray(),s.BuildLink);
            }
        }
        finally{control.Release();}
    }
    public async Task<string> Incidents(string id,long after,long? through,int limit,CancellationToken token)
    {
        var snap=await Snapshot(id,through,token);
        if(after<0||after>snap.last)throw new ArgumentException("Cursor outside snapshot.");
        var parsed=RuntimeIncidents.Parse(snap.lines);
        var page=new List<object>();
        var bytes=0;
        var matches=parsed.Where(i=>i.sequence>after).ToArray();
        long cursor=after;
        foreach(var i in matches.Take(Math.Clamp(limit,1,50)))
        {
            var v=RuntimeIncidents.Summary(i);
            bytes+=JsonSerializer.Serialize(v).Length;
            if(bytes>80_000)break;
            page.Add(v);cursor=i.sequence;
        }
        return JsonSerializer.Serialize(new {sessionId=snap.id,sourceRevision=snap.revision,buildLink=snap.buildLink,through=snap.last,after,
            nextAfter=cursor,hasMore=page.Count<matches.Length,oversizedItem=matches.Length>0&&page.Count==0,
            oldestSequence=snap.oldest,droppedBeforeCursor=after<snap.oldest-1,captureComplete=snap.complete,
            retainedIncidents=parsed.Length,items=page,coverage=RuntimeIncidents.Coverage});
    }
    public async Task<string> Analyze(string id,long sequence,long? through,long? expectedRevision,CancellationToken token)
    {
        var snap=await Snapshot(id,through,token);
        if(sequence<snap.oldest||sequence>snap.last)
            return JsonSerializer.Serialize(new {error="Incident sequence not retained in snapshot.",oldestSequence=snap.oldest,through=snap.last});
        var incident=RuntimeIncidents.Parse(snap.lines).FirstOrDefault(i=>i.sequence==sequence);
        if(incident is null)return JsonSerializer.Serialize(new {error="Sequence is not a recognized runtime header."});
        var paths=incident.frames.Select(f=>f.procedure).Distinct(StringComparer.Ordinal).ToArray();
        JsonElement result;
        try
        {
            using var analysis=JsonDocument.Parse(await workspace.Graph("runtime_procs","",JsonSerializer.Serialize(paths),false,0,100,token,expectedRevision:expectedRevision));
            result=analysis.RootElement.Clone();
        }
        catch(Exception ex) when(ex is InvalidOperationException or ArgumentException or IOException or System.ComponentModel.Win32Exception)
        {
            result=JsonSerializer.SerializeToElement(new {error=ex.Message,semanticUnavailable=true});
        }
        long? revision=result.TryGetProperty("revision",out var rev)&&rev.TryGetInt64(out var value)?value:null;
        return JsonSerializer.Serialize(new {sessionId=snap.id,sourceRevision=snap.revision,buildLink=snap.buildLink,through=snap.last,incident,
            semantic=result,sourceRevisionMatches=revision.HasValue&&revision.Value==snap.revision,
            observedBuildLaunchRevisionMatches=snap.buildLink is null?(bool?)null:revision==snap.buildLink.observedRevision,
            coverage=RuntimeIncidents.Coverage+" Semantic candidates refer to the current DME, not a verified source-to-DMB mapping. A build link is historical pre-launch evidence only; neither loaded bytes nor all compiler inputs are proven."});
    }
    public void Dispose()
    {
        control.Wait();
        try
        {
            if(session is not null)
            {
                Workspace.Kill(session.Process);
                session.CaptureCancellation.Cancel();
                try{session.Capture.Wait(TimeSpan.FromSeconds(2));}catch(AggregateException){}
                session.Process.Dispose();
                session.CaptureCancellation.Dispose();
                session=null;
            }
        }
        finally{control.Release();control.Dispose();}
    }
}
