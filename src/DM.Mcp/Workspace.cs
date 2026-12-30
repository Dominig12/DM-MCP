using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

public sealed class Workspace : IDisposable
{
    // Protocol text, never HTML. Keep Unicode and nested symbol IDs readable.
    private static readonly JsonSerializerOptions GraphText=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal WorkspaceOptions Options { get; } = WorkspaceOptions.Load();
    public string Root => Options.Root;
    internal long CurrentRevision => Interlocked.Read(ref revision);
    private readonly OperationMetrics metrics = new();
    internal QueryMetrics Usage { get; } = new();
    internal SourceSnapshots Snapshots { get; }
    internal ReferenceShardStore ShardStore { get; }
    internal BuildArtifacts Builds { get; }
    internal ProjectTests Tests { get; }
    internal RefactoringTransaction RefactoringTransaction { get; }
    internal RenamePatches RenamePatches { get; }
    internal SignaturePatches SignaturePatches { get; }
    internal TypeMovePatches TypeMovePatches { get; }
    internal RuntimeManager Runtime { get; }
    internal DebugManager Debugger { get; }
    private readonly object revisionLock = new();
    private readonly ChangeJournal changes = new();
    private long watcherEvents;
    private long watcherErrors;
    private long manualInvalidations;
    private long lastEditTimestamp;
    private double lastLspInitMs;
    private double lastGraphInitMs;
    private double lastResourceInitMs;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly FileSystemWatcher watcher;
    private LspSession? worker;
    private GraphSession? graph;
    private SourceInputState? graphInputs;
    private string? graphDme;
    private long sourceInputChecks;
    private long sourceInputChanges;
    private GraphSession? resources;
    private int resourceStarts;
    private long graphRevision = -1;
    private DateTime graphStartedUtc;
    private int graphStarts;
    private long snapshotParseStarts;
    private long residencyEvictions;
    private long revision;
    private long indexedRevision = -1;
    private int starts;
    private int requests;
    private long cacheHits;
    private long graphCacheHits;
    private long graphCacheMisses;
    private readonly RevisionResponseCache<string> graphCache = new();
    private readonly RevisionResponseCache<JsonElement> cache = new();
    private DateTime lastStartUtc;
    private TimeSpan MaxIndexAge => TimeSpan.FromSeconds(Options.MaxIndexAgeSeconds);

    public Workspace()
    {
        Snapshots = new SourceSnapshots(this);
        ShardStore = new ReferenceShardStore(this);
        Builds = new BuildArtifacts(this);
        Tests = new ProjectTests(this);
        RefactoringTransaction = new RefactoringTransaction(this);
        RenamePatches = new RenamePatches(this);
        RefactoringTransaction.SourcesReplaced += RenamePatches.InvalidateAfterWrite;
        SignaturePatches = new SignaturePatches(this);
        RefactoringTransaction.SourcesReplaced += SignaturePatches.InvalidateAfterWrite;
        TypeMovePatches = new TypeMovePatches(this);
        RefactoringTransaction.SourcesReplaced += TypeMovePatches.InvalidateAfterWrite;
        Runtime = new RuntimeManager(this);
        Debugger = new DebugManager(this);
        watcher = new FileSystemWatcher(Root) {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024
        };
        watcher.Changed += (_, e) => { if (Relevant(e.FullPath)) OnEdit("changed",e.FullPath); };
        watcher.Created += (_, e) => { if (Relevant(e.FullPath) || Directory.Exists(e.FullPath)) OnEdit("created",e.FullPath); };
        watcher.Deleted += (_, e) => { if (Relevant(e.FullPath) || string.IsNullOrEmpty(Path.GetExtension(e.FullPath))) OnEdit("deleted",e.FullPath); };
        watcher.Renamed += (_, e) => { if (Relevant(e.FullPath) || Relevant(e.OldFullPath) || Directory.Exists(e.FullPath)) OnEdit("renamed",e.FullPath,e.OldFullPath); };
        watcher.Error += (_, _) => { Interlocked.Increment(ref watcherErrors); OnEdit("watcher_error",null); };
        watcher.EnableRaisingEvents = true;
    }
    private bool Relevant(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".dm" or ".dme" or ".dmm" or ".dmp" or ".dmf" or ".dms" or ".toml"
            ||Volatile.Read(ref graphInputs)?.Contains(Path.GetFullPath(path))==true;
    // Called under the workspace gate, before consulting a retained worker or
    // returning its cache. The watcher is advisory, never the sole freshness check.
    private void ReconcileGraphInputs(CancellationToken token)
    {
        if(graphInputs is null||graphRevision!=CurrentRevision)return;
        var selected=Dme();
        if(!string.Equals(selected,graphDme,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
        {
            RecordInputChanges([selected]);return;
        }
        sourceInputChecks++;
        RecordInputChanges(graphInputs.Changed(token));
    }
    internal async Task CheckObservedInputs(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { ReconcileGraphInputs(token); }
        finally { gate.Release(); }
    }
    private void RecordInputChanges(string[] paths)
    {
        if(paths.Length==0)return;
        sourceInputChanges+=paths.Length;
        if(paths.Length>100){OnEdit("input_reconciliation",null,watcherEvent:false);return;}
        foreach(var path in paths)OnEdit("input_reconciliation",path,watcherEvent:false);
    }
    private object InputFreshness()=>new {mode="observed-input-metadata",observedInputs=graphInputs?.Count??0,
        externalInputs=graphInputs?.ExternalCount??0,checks=sourceInputChecks,changedInputs=sourceInputChanges,
        coverage="Native parsed inputs and optional sibling configuration are checked by path, existence, size, modification and creation time before reuse. Watcher events remain advisory. Same-metadata edits require dm_refresh_index. Newly discovered inputs are baselined after parsing; this is not a transactional byte snapshot. Missing unobserved external include candidates and optional LSP-only sessions are not reconciled."};
    private string? RelativeChange(string? full)
    {
        if(full is null)return null;
        return Path.GetRelativePath(Root,full).Replace('\\','/');
    }
    private void OnEdit(string kind,string? full,string? old=null,bool watcherEvent=true)
    {
        Interlocked.Exchange(ref lastEditTimestamp,Stopwatch.GetTimestamp());
        if(watcherEvent)Interlocked.Increment(ref watcherEvents);
        lock(revisionLock)
        {
            var next=revision+1;
            changes.Add(next,kind,RelativeChange(full),RelativeChange(old));
            Interlocked.Exchange(ref revision,next);
        }
    }
    public void Invalidate()
    {
        Interlocked.Increment(ref manualInvalidations);
        lock(revisionLock)
        {
            var next=revision+1;
            changes.Add(next,"manual",null,null);
            Interlocked.Exchange(ref revision,next);
        }
    }
    internal string Changes(long after,long? through,int limit)
    {
        lock(revisionLock)
        {
            var end=through??revision;
            if(after<0||end<after||end>revision)throw new ArgumentException("Invalid revision interval.");
            return JsonSerializer.Serialize(changes.Page(after,end,limit));
        }
    }
    internal async Task<string> ChangeImpact(long? expectedBaseRevision,long? expectedThrough,int offset,int limit,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await gate.WaitAsync(timeout.Token);
        try
        {
            ReconcileGraphInputs(timeout.Token);
            if(graph is null||!graph.IsAlive||graphRevision<0)
                return JsonSerializer.Serialize(new {error="No retained semantic snapshot. Run a graph query before editing to establish a baseline.",currentRevision=CurrentRevision});
            var baseline=graphRevision;
            if(expectedBaseRevision.HasValue&&expectedBaseRevision.Value!=baseline)
                return JsonSerializer.Serialize(new {error="Retained semantic baseline changed.",baseRevision=baseline,currentRevision=CurrentRevision});
            ChangeJournal.Entry[] events;bool lost;long through;
            lock(revisionLock)
            {
                through=revision;
                if(expectedThrough.HasValue&&expectedThrough.Value!=through)
                    return JsonSerializer.Serialize(new {error="More edits observed; restart impact pagination.",baseRevision=baseline,through});
                (events,lost)=changes.Snapshot(baseline,through);
            }
            var paths=events.SelectMany(e=>new[]{e.file,e.oldFile}).Where(p=>p is not null).Select(p=>p!)
                .Distinct(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal).OrderBy(p=>p,StringComparer.Ordinal).ToArray();
            var selected=paths.Take(100).ToArray();
            var broad=lost||paths.Length>100||events.Any(e=>e.file is null)||
                paths.Any(p=>!Path.GetExtension(p).Equals(".dm",StringComparison.OrdinalIgnoreCase));
            // Query the retained worker directly: Graph() would rebuild and
            // discard the pre-edit view. This is deliberately historical.
            var answer=await graph.Query(new {method="pp_edit_impact",path="",name=JsonSerializer.Serialize(selected),
                offset=Math.Max(0,offset),limit=Math.Clamp(limit,1,100)},timeout.Token);
            if(answer.TryGetProperty("error",out var error))
                return JsonSerializer.Serialize(new {error=error.GetString(),baseRevision=baseline,through});
            return JsonSerializer.Serialize(new {baseRevision=baseline,through,currentRevision=CurrentRevision,
                historyLost=lost,changeEvents=events.Length,changedPaths=paths.Length,analyzedPaths=selected,
                pathsTruncated=paths.Length>selected.Length,broadInvalidation=broad,fullReparseRequired=through!=baseline,
                historicalSnapshot=true,analysis=answer.GetProperty("result"),
                coverage="Historical pre-edit active include and macro-use relationships plus separate candidate replacement-name impact. Candidate evidence cannot authorize index reuse. New/changed directives, implicit dependencies, missed events and runtime dependencies are not predicted. Full semantic reparse remains required."});
        }
        catch{DropGraph();throw;}
        finally{gate.Release();}
    }
    internal async Task WaitForEditSettle(CancellationToken token)
    {
        if(Options.EditSettleMilliseconds==0)return;
        var start=Stopwatch.GetTimestamp();
        // Bound wait even under continuous editing. Revision checks after
        // parsing/querying still reject stale results; no events are ignored.
        while(Stopwatch.GetElapsedTime(start).TotalMilliseconds<2000)
        {
            var last=Interlocked.Read(ref lastEditTimestamp);
            if(last==0)return;
            var remaining=Options.EditSettleMilliseconds-Stopwatch.GetElapsedTime(last).TotalMilliseconds;
            if(remaining<=0)return;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining,100)),token);
        }
    }
    internal async Task<string> Performance(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            using var self=Process.GetCurrentProcess();
            return JsonSerializer.Serialize(new
            {
                revision=Interlocked.Read(ref revision),
                processes=new {host=ProcessTelemetry.Sample(self),languageServer=worker?.Sample(),semanticWorker=graph?.Sample(),resourceWorker=resources?.Sample()},
                startup=new {languageServerStarts=starts,semanticWorkerStarts=graphStarts,resourceWorkerStarts=resourceStarts,snapshotParseStarts,
                    lastLanguageServerMs=lastLspInitMs,lastSemanticWorkerMs=lastGraphInitMs,lastResourceWorkerMs=lastResourceInitMs},
                invalidation=new {watcherEvents=Interlocked.Read(ref watcherEvents),watcherErrors=Interlocked.Read(ref watcherErrors),
                    manualInvalidations=Interlocked.Read(ref manualInvalidations),editSettleMilliseconds=Options.EditSettleMilliseconds,maxIndexAgeSeconds=Options.MaxIndexAgeSeconds},
                sourceInputFreshness=InputFreshness(),
                cache=new {hits=cacheHits,entries=cache.Count,chargedChars=cache.ChargedChars,graphHits=graphCacheHits,graphMisses=graphCacheMisses,graphEntries=graphCache.Count,graphChargedChars=graphCache.ChargedChars,backend="MemoryCache"},
                operations=metrics.Snapshot(),
                coverage="Process snapshots are OS-reported cumulative CPU time and current/peak memory, not sampled CPU utilization. Operations include gate waiting and worker initialization; faulted counts exceptions, not tool-level diagnostic results."
            });
        }
        finally {gate.Release();}
    }
    public async Task<string> IndexStatus(bool refresh, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (refresh) { Invalidate(); DropWorker(); DropGraph(); DropResources(); }
            else ReconcileGraphInputs(token);
            return JsonSerializer.Serialize(new {
                revision = Interlocked.Read(ref revision), indexedRevision, workerStarts = starts,
                semanticRequests = requests, cacheHits, cacheEntries = cache.Count, cacheChargedChars=cache.ChargedChars, workerPid = worker?.Pid, dirty = worker is null || !worker.IsAlive || indexedRevision != Interlocked.Read(ref revision) || DateTime.UtcNow - lastStartUtc >= MaxIndexAge,
                navigationBackend=Options.NavigationBackend, semanticResidency=Options.SemanticResidency, residencyEvictions,
                graphCacheHits, graphCacheMisses, graphCacheEntries=graphCache.Count, graphCacheChargedChars=graphCache.ChargedChars, cacheBackend="MemoryCache",
                graphStarts, snapshotParseStarts, graphRevision, graphDirty = graph is null || !graph.IsAlive || graphRevision != Interlocked.Read(ref revision) || DateTime.UtcNow - graphStartedUtc >= MaxIndexAge,
                resourceStarts, resourceAlive = resources is not null && resources.IsAlive,
                sourceInputFreshness=InputFreshness(),
                mode = "persistent-worker/full-reparse-on-invalidation"
            });
        }
        finally { gate.Release(); }
    }
    private void DropWorker()
    {
        worker?.Dispose();
        worker = null;
        indexedRevision = -1;
        cache.Clear();
    }
    public void Dispose()
    {
        watcher.Dispose();
        Debugger.Dispose();
        Runtime.Dispose();
        DropWorker();
        DropGraph();
        DropResources();
        cache.Dispose();
        graphCache.Dispose();
        gate.Dispose();
    }
    private async Task<LspSession> GetWorker(CancellationToken token)
    {
        ReconcileGraphInputs(token);
        var current = Interlocked.Read(ref revision);
        if (worker is not null && worker.IsAlive && indexedRevision == current && DateTime.UtcNow - lastStartUtc < MaxIndexAge)
            return worker;
        await WaitForEditSettle(token);
        current = Interlocked.Read(ref revision);
        DropWorker();
        if(Options.SemanticResidency=="single"&&graph is not null){DropGraph();residencyEvictions++;}
        var started = Stopwatch.GetTimestamp();
        var lsp = new LspSession(StartInfo(Tool("dm-langserver", "DM_MCP_LANGSERVER"), []));
        try
        {
            await lsp.Request("initialize", new { processId = Environment.ProcessId, rootUri = new Uri(Path.TrimEndingDirectorySeparator(Root) + Path.DirectorySeparatorChar).AbsoluteUri, capabilities = new { } }, token);
            await lsp.Notify("initialized", new { }, token);
            await lsp.Request("workspace/symbol", new { query = "" }, token);
            worker = lsp;
            indexedRevision = current;
            lastStartUtc = DateTime.UtcNow;
            starts++;
            lastLspInitMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return lsp;
        }
        catch { lsp.Dispose(); throw; }
    }
    private void DropResources()
    {
        resources?.Dispose();
        resources = null;
    }
    internal async Task ResetResources(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { DropResources(); }
        finally { gate.Release(); }
    }
    internal Task<JsonElement> Resource(object query, CancellationToken token)
        => metrics.Track("resource", () => ResourceCore(query, token));
    private static bool IsTransientWorkerQueryFailure(Exception e)
        =>e is IOException or JsonException or InvalidDataException or ObjectDisposedException or InvalidOperationException;
    private static readonly int TestResourceTimeoutSeconds=
        int.TryParse(Environment.GetEnvironmentVariable("DM_MCP_TEST_RESOURCE_TIMEOUT_SECONDS"),out var testTimeout)&&
        testTimeout is >=1 and <=120?testTimeout:0;
    private async Task<JsonElement> ResourceCore(object query, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var effectiveTimeoutSeconds=TestResourceTimeoutSeconds>0?TestResourceTimeoutSeconds:120;
        timeout.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSeconds));
        try { await gate.WaitAsync(timeout.Token); }
        catch(OperationCanceledException) when(!token.IsCancellationRequested&&timeout.IsCancellationRequested)
        {
            return JsonSerializer.SerializeToElement(new {
                error="Timed out after "+effectiveTimeoutSeconds+"s waiting for workspace gate; no resource worker query was started.",
                revision=CurrentRevision,timedOut=true,gateWaitTimedOut=true,workerTimedOut=false,
                recovery="The workspace gate remained busy; the active worker was not discarded and no resource query was started. Retry after the active request completes."});
        }
        try
        {
            int workerRetries=0;
            while(true)
            {
                try
                {
                    if (resources is null || !resources.IsAlive)
                    {
                        DropResources();
                        var started = Stopwatch.GetTimestamp();
                        resources = new GraphSession(StartInfo(Tool("dm-mcp-resources", "DM_MCP_RESOURCES"), []));
                        resourceStarts++;
                        await resources.Initialize(timeout.Token);
                        lastResourceInitMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    }
                    var answer=await resources.Query(query, timeout.Token);
                    if(answer.ValueKind!=JsonValueKind.Object)
                        throw new InvalidDataException("Native resource worker response is not a JSON object.");
                    if(answer.TryGetProperty("error",out _))return answer;
                    if(!answer.TryGetProperty("result",out var result))
                        throw new InvalidDataException("Native resource worker response omitted result.");
                    if(result.ValueKind!=JsonValueKind.Object)
                        throw new InvalidDataException("Native resource worker response result is not an object.");
                    return result;
                }
                catch(Exception e) when(IsTransientWorkerQueryFailure(e)&&!timeout.Token.IsCancellationRequested)
                {
                    DropResources();
                    if(workerRetries++>0)
                        return JsonSerializer.SerializeToElement(new {error="Native resource worker failed after automatic restart: "+e.Message,
                            workerRecoveryAttempted=true,revision=CurrentRevision,
                            recovery="The failed worker was discarded. A later request starts a fresh worker."});
                }
            }
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested&&timeout.IsCancellationRequested)
        {
            DropResources();
            return JsonSerializer.SerializeToElement(new {error="Native resource worker query timed out; worker discarded.",
                revision=CurrentRevision,timedOut=true,gateWaitTimedOut=false,workerTimedOut=true,
                recovery="The timed-out worker was discarded. A later request starts a fresh worker."});
        }
        catch { DropResources(); throw; }
        finally { gate.Release(); }
    }
    private void DropGraph()
    {
        graph?.Dispose();
        graph = null;
        graphRevision = -1;
        graphInputs=null;
        graphDme=null;
        graphCache.Clear();
    }
    public Task<string> Graph(string method, string path, string? name, bool direct, int offset, int limit, CancellationToken token, int? definitionIndex = null, int depth = 2, string? severity = null, string? code = null, int timeoutSeconds = 300, long? expectedRevision = null, bool includeVirtual = false, string[]? fields = null, string? fieldScope = null, SubtypeFilter[]? filters = null, string? sortField = null, bool descending = false, string? subtypeMode = null, string? groupField = null, string? aggregateField = null,bool compact=false)
        => metrics.Track("graph/" + method, () => GraphCore(method, path, name, direct, offset, limit, token, definitionIndex, depth, severity, code, timeoutSeconds, expectedRevision, includeVirtual, fields, fieldScope, filters, sortField, descending, subtypeMode, groupField, aggregateField,compact));
    private async Task<string> GraphCore(string method, string path, string? name, bool direct, int offset, int limit, CancellationToken token, int? definitionIndex, int depth, string? severity, string? code, int timeoutSeconds, long? expectedRevision, bool includeVirtual, string[]? fields, string? fieldScope, SubtypeFilter[]? filters, string? sortField, bool descending, string? subtypeMode, string? groupField, string? aggregateField,bool compact)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var effectiveTimeoutSeconds=Math.Clamp(timeoutSeconds,1,1800);
        timeout.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSeconds));
        try { await gate.WaitAsync(timeout.Token); }
        catch(OperationCanceledException) when(!token.IsCancellationRequested&&timeout.IsCancellationRequested)
        {
            return JsonSerializer.Serialize(new {
                error="Timed out after "+effectiveTimeoutSeconds+"s waiting for workspace gate; no semantic worker query was started.",
                revision=CurrentRevision,timedOut=true,gateWaitTimedOut=true,workerTimedOut=false,
                recovery="The workspace gate remained busy; the cached worker and graph were not discarded and no semantic query was started. Retry after the active request completes."});
        }
        try
        {
            int workerRetries=0;
            string WorkerFailure(long current,string message)=>JsonSerializer.Serialize(new {error=message,revision=current,
                workerRecoveryAttempted=true,recovery="The failed worker was discarded. A later request starts a fresh worker."});
            for (int attempt = 0; attempt < 2; attempt++)
            {
                ReconcileGraphInputs(timeout.Token);
                var current = Interlocked.Read(ref revision);
                if (expectedRevision.HasValue && expectedRevision.Value != current)
                    return JsonSerializer.Serialize(new { error = "Index changed; restart pagination.", revision = current });
                if (graph is null || !graph.IsAlive || graphRevision != current || DateTime.UtcNow - graphStartedUtc >= MaxIndexAge)
                {
                    await WaitForEditSettle(timeout.Token);
                    current = Interlocked.Read(ref revision);
                    if (expectedRevision.HasValue && expectedRevision.Value != current)
                        return JsonSerializer.Serialize(new { error = "Index changed; restart pagination.", revision = current });
                    var knownInputs=graphInputs?.Recapture(Root,timeout.Token);
                    DropGraph();
                    if(Options.SemanticResidency=="single"&&worker is not null){DropWorker();residencyEvictions++;}
                    var started = Stopwatch.GetTimestamp();
                    var selectedDme=Dme();
                    graph = new GraphSession(StartInfo(Tool("dm-mcp-tree", "DM_MCP_TREE"), [selectedDme]));
                    graphStarts++;
                    try
                    {
                        await graph.Initialize(timeout.Token);
                        graphInputs=SourceInputState.Capture(graph.Initialization,Root,timeout.Token);
                        if(knownInputs is not null)
                        {
                            var changedDuringParse=graphInputs.ChangedSince(knownInputs);
                            if(changedDuringParse.Length>0)
                            {
                                RecordInputChanges(changedDuringParse);
                                DropGraph();continue;
                            }
                        }
                    }
                    catch(Exception e) when(IsTransientWorkerQueryFailure(e)&&!timeout.Token.IsCancellationRequested)
                    {
                        DropGraph();
                        if(workerRetries++>0)return WorkerFailure(current,"Native semantic worker failed after automatic restart: "+e.Message);
                        attempt=Math.Max(0,attempt-1);
                        continue;
                    }
                    graphRevision = current;
                    graphDme=selectedDme;
                    graphStartedUtc = DateTime.UtcNow;
                    lastGraphInitMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
                if (expectedRevision.HasValue && expectedRevision.Value != current)
                    return JsonSerializer.Serialize(new { error = "Index changed; restart pagination.", revision = current });
                var parameters=new { method, path, name, direct, definitionIndex, severity, code, includeVirtual, fields, fieldScope, filters=filters?.Select(f=>new {field=f.Field,op=f.Op,value=f.Value}).ToArray(), sortField, descending, subtypeMode, groupField, aggregateField, compact, depth = Math.Clamp(depth, 1, method == "pp_dependencies" ? 64 : method == "pp_macro_dependencies" ? 16 : 5), offset = Math.Max(0, offset), limit = Math.Clamp(limit, 1, 100) };
                // Pure, deterministic queries only. Diagnostics and indexes
                // with hit counters are not cached at the host layer.
                string? cacheKey=method is "context" or "proc" or "subtypes" or "overrides" or "var_context" or "var_list" or
                    "pp_info" or "pp_search" or "pp_macro" or "pp_uses" or "pp_includes" or "pp_dependencies" or "pp_macro_dependencies" or "pp_membership" or
                    "runtime_procs" or "procedure_inventory" or "resource_types" or "native_symbols" or "native_type" or "native_document" or "native_definition" or "native_hover" or "native_implementations"
                    ? JsonSerializer.Serialize(parameters):null;
                if(cacheKey is not null&&graphCache.TryGetValue(cacheKey,out var cached)&&current==CurrentRevision)
                {
                    graphCacheHits++;
                    return cached;
                }
                if(cacheKey is not null)graphCacheMisses++;
                JsonElement answer;
                try {
                    answer = await graph.Query(parameters, timeout.Token);
                    if(answer.ValueKind!=JsonValueKind.Object)
                        throw new InvalidDataException("Native semantic worker response is not a JSON object.");
                }
                catch(Exception e) when(IsTransientWorkerQueryFailure(e)&&!timeout.Token.IsCancellationRequested)
                {
                    DropGraph();
                    if(workerRetries++>0)return WorkerFailure(current,"Native semantic worker failed after automatic restart: "+e.Message);
                    attempt=Math.Max(0,attempt-1);
                    continue;
                }
                ReconcileGraphInputs(timeout.Token);
                if (current != Interlocked.Read(ref revision)) continue;
                if (answer.TryGetProperty("error", out var error))
                    return JsonSerializer.Serialize(new { error = error.GetString(), revision = current });
                if(!answer.TryGetProperty("result",out var resultElement))
                {
                    DropGraph();
                    if(workerRetries++>0)return WorkerFailure(current,"Native semantic worker failed after automatic restart: native response omitted result.");
                    attempt=Math.Max(0,attempt-1);
                    continue;
                }
                var raw=resultElement.GetRawText();
                using var document=JsonDocument.Parse(raw);
                if(document.RootElement.ValueKind!=JsonValueKind.Object)
                    return CacheGraphResult(cacheKey,raw);
                var data=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(raw)!;
                data["revision"]=JsonSerializer.SerializeToElement(current);
                return CacheGraphResult(cacheKey,JsonSerializer.Serialize(data,GraphText));
            }
            throw new InvalidOperationException("Workspace changed during graph analysis; retry after edits settle.");
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested&&timeout.IsCancellationRequested)
        {
            DropGraph();
            var current=Interlocked.Read(ref revision);
            return JsonSerializer.Serialize(new {error="Native semantic worker query timed out after "+effectiveTimeoutSeconds+"s; worker discarded.",
                revision=current,timedOut=true,gateWaitTimedOut=false,workerTimedOut=true,
                recovery="The timed-out worker was discarded. A later request starts a fresh worker."});
        }
        catch { DropGraph(); throw; }
        finally { gate.Release(); }
    }
    internal async Task<SnapshotExport> ExportSnapshotDependencies(string executable,long expectedRevision,CancellationToken token,bool environment=false,string[]? shardFiles=null,
        bool collectSemanticDependencies=false,
        JsonElement? restoreShards=null,
        bool collectEditFingerprints=false,
        SemanticEditFingerprints.Observation? expectedEdits=null,string[]? editBodyFiles=null,
        Func<SnapshotExport,CancellationToken,Task<(bool accepted,int[]? restoreIndices)>>? acceptWorker=null)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(300));
        await gate.WaitAsync(timeout.Token);
        GraphSession? fresh=null;
        try
        {
            ReconcileGraphInputs(timeout.Token);
            if(CurrentRevision!=expectedRevision)throw new InvalidOperationException("Workspace changed before snapshot parse.");
            var knownInputs=graphInputs?.Recapture(Root,timeout.Token);
            DropGraph();
            if(Options.SemanticResidency=="single"&&worker is not null){DropWorker();residencyEvictions++;}
            var started=Stopwatch.GetTimestamp();
            var selectedDme=Dme();
            fresh=new GraphSession(StartInfo(executable,[selectedDme]));
            snapshotParseStarts++;
            await fresh.Initialize(timeout.Token);
            var freshInputs=SourceInputState.Capture(fresh.Initialization,Root,timeout.Token);
            if(knownInputs is not null)RecordInputChanges(freshInputs.ChangedSince(knownInputs));
            var initMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var parsedUtc=DateTime.UtcNow;
            // Publish only after the caller has verified the fresh projection
            // under this gate. No query can observe a candidate worker early.
            void Adopt()
            {
                timeout.Token.ThrowIfCancellationRequested();
                RecordInputChanges(freshInputs.Changed(timeout.Token));
                if(CurrentRevision!=expectedRevision||fresh is null||!fresh.IsAlive)
                    throw new InvalidOperationException("Workspace or worker changed before adoption.");
                graph=fresh;
                graphInputs=freshInputs;
                graphDme=selectedDme;
                fresh=null;
                graphRevision=expectedRevision;
                graphStartedUtc=parsedUtc;
                graphStarts++;
                lastGraphInitMs=initMs;
            }
            var response=await fresh.Query(new {method=environment?"semantic_environment":"pp_snapshot_edges",compact=true,replacementCandidates=!environment||collectSemanticDependencies},timeout.Token);
            if(response.TryGetProperty("error",out var error))throw new InvalidOperationException(error.GetString());
            var result=response.GetProperty("result");
            if(result.GetProperty("partial").GetBoolean()||CurrentRevision!=expectedRevision)
                throw new InvalidOperationException("Cannot save baseline from partial or changed parse.");
            if(shardFiles is null)
            {
                var projection=new SnapshotExport(result);
                if(acceptWorker is not null)
                {
                    var observationDecision=await acceptWorker(projection,timeout.Token);
                    if(observationDecision.accepted)Adopt();
                }
                return projection;
            }
            JsonElement? editFingerprints=null;
            double? editFingerprintMs=null;
            if(collectEditFingerprints)
            {
                var fingerprintStarted=Stopwatch.GetTimestamp();
                var projection=await fresh.Query(new {method="semantic_edit_fingerprints",path="/",files=shardFiles,bodyFiles=editBodyFiles,
                    expectedDeclarations=expectedEdits?.declarations,expectedPreprocessor=expectedEdits?.preprocessor},timeout.Token);
                editFingerprintMs=Stopwatch.GetElapsedTime(fingerprintStarted).TotalMilliseconds;
                if(projection.TryGetProperty("error",out var projectionError))
                    throw new InvalidOperationException(projectionError.GetString());
                editFingerprints=projection.GetProperty("result").Clone();
            }
            var dependencyParts=new List<JsonElement>();
            double? dependencyMs=null;
            if(collectSemanticDependencies)
            {
                var dependencyStarted=Stopwatch.GetTimestamp();
                var dependencies=await fresh.Query(new {method="semantic_dependencies",path="/",files=shardFiles},timeout.Token);
                dependencyMs=Stopwatch.GetElapsedTime(dependencyStarted).TotalMilliseconds;
                if(dependencies.TryGetProperty("error",out var dependencyError))
                    throw new InvalidOperationException(dependencyError.GetString());
                dependencyParts.Add(dependencies.GetProperty("result").Clone());
            }
            // Export from the SAME fresh worker as the dependency observation,
            // inside the hash bracket. No second parse or resident graph.
            var shardStarted=Stopwatch.GetTimestamp();
            var shards=new List<object>();long totalBytes=0;
            var includeFreeShards=new List<string>();
            int retainedShards=0;
            foreach(var file in restoreShards.HasValue?Array.Empty<string>():shardFiles)
            {
                var uses=new List<JsonElement>();var counts=new List<JsonElement>();
                int offset=0,countsOffset=0,usesTotal=-1,countsTotal=-1,pages=0;
                JsonElement header=default;
                while(true)
                {
                    if(++pages>256)throw new InvalidOperationException("Shard export page limit exceeded.");
                    var pageResponse=await fresh.Query(new {method="native_reference_shard",path=file,
                        name=JsonSerializer.Serialize(new {countsOffset}),offset,limit=100,
                        includeEditMetadata=pages==1&&collectEditFingerprints,
                        includeDependencies=pages==1&&dependencyParts.Count>0},timeout.Token);
                    if(pageResponse.TryGetProperty("error",out var pageError))throw new InvalidOperationException(pageError.GetString());
                    var page=pageResponse.GetProperty("result");
                    if(page.GetProperty("status").GetString()!="exported"||page.GetProperty("partial").GetBoolean()||
                        page.GetProperty("accessScanTruncated").GetBoolean()||page.GetProperty("formatVersion").GetInt32()!=1)
                        throw new InvalidOperationException("Cannot capture an oversized, partial or access-truncated shard: "+file);
                    if(pages==1)
                    {
                        header=page.Clone();
                        if(dependencyParts.Count>0)dependencyParts.Add(page.GetProperty("dependencies").Clone());
                    }
                    retainedShards=page.GetProperty("semanticReferenceIndex").GetProperty("files").GetInt32();
                    var up=page.GetProperty("uses");var cp=page.GetProperty("candidateCounts");
                    if(pages==1){usesTotal=up.GetProperty("total").GetInt32();countsTotal=cp.GetProperty("total").GetInt32();}
                    if(up.GetProperty("total").GetInt32()!=usesTotal||cp.GetProperty("total").GetInt32()!=countsTotal||
                        up.GetProperty("offset").GetInt32()!=offset||cp.GetProperty("offset").GetInt32()!=countsOffset||
                        usesTotal<0||usesTotal>8192||countsTotal<0||countsTotal>16384||
                        up.GetProperty("oversizedItem").GetBoolean()||cp.GetProperty("oversizedItem").GetBoolean())
                        throw new InvalidOperationException("Shard page changed or exceeded bounds.");
                    foreach(var row in up.GetProperty("items").EnumerateArray())
                    {
                        totalBytes+=System.Text.Encoding.UTF8.GetByteCount(row.GetRawText());
                        if(totalBytes>12*1024*1024)throw new InvalidOperationException("Shard payload exceeds 12 MiB.");
                        uses.Add(row.Clone());
                    }
                    foreach(var row in cp.GetProperty("items").EnumerateArray())
                    {
                        totalBytes+=System.Text.Encoding.UTF8.GetByteCount(row.GetRawText());
                        if(totalBytes>12*1024*1024)throw new InvalidOperationException("Shard payload exceeds 12 MiB.");
                        counts.Add(row.Clone());
                    }
                    if(uses.Count>usesTotal||counts.Count>countsTotal)throw new InvalidOperationException("Shard row count overflow.");
                    if(uses.Count==usesTotal&&counts.Count==countsTotal)break;
                    var nextUses=up.GetProperty("nextOffset");var nextCounts=cp.GetProperty("nextOffset");
                    if((uses.Count<usesTotal&&(nextUses.ValueKind!=JsonValueKind.Number||nextUses.GetInt32()!=uses.Count||uses.Count<=offset))||
                        (counts.Count<countsTotal&&(nextCounts.ValueKind!=JsonValueKind.Number||nextCounts.GetInt32()!=counts.Count||counts.Count<=countsOffset)))
                        throw new InvalidOperationException("Shard pagination did not advance.");
                    offset=uses.Count;countsOffset=counts.Count;
                }
                var relativeFile=Path.GetRelativePath(Root,file).Replace('\\','/');
                if(header.TryGetProperty("branchIncludes",out var branchIncludes)&&!branchIncludes.GetBoolean())
                    includeFreeShards.Add(relativeFile);
                shards.Add(new {file=relativeFile,
                    formatVersion=1,symbolIdVersion=header.GetProperty("symbolIdVersion").GetInt32(),
                    sourceFile=header.GetProperty("sourceFile").GetString(),
                    candidateCount=header.GetProperty("candidateCount").GetInt32(),
                    symbolCount=header.GetProperty("symbolCount").GetInt32(),uses,counts});
            }
            if(CurrentRevision!=expectedRevision)throw new InvalidOperationException("Workspace changed during shard capture.");
            var assemblyStarted=Stopwatch.GetTimestamp();
            var combined=new SnapshotExport(result);
            combined.SetValue("capturedShards",shards);
            combined.SetValue("includeFreeShards",includeFreeShards);
            combined.SetValue("retainedShards",retainedShards);
            if(dependencyParts.Count>0)combined.SetValue("semanticDependencyParts",dependencyParts);
            if(editFingerprints.HasValue)combined.Set("editFingerprints",editFingerprints.Value);
            var projectionAssemblyMs=Stopwatch.GetElapsedTime(assemblyStarted).TotalMilliseconds;
            combined.SetValue("captureMetrics",new {
                workerStartupAndParseMs=initMs,dependencyExportMs=dependencyMs,editFingerprintMs,
                shardExportMs=Stopwatch.GetElapsedTime(shardStarted).TotalMilliseconds,
                workerPeakWorkingSetBytes=fresh.Sample()?.peakWorkingSetBytes,
                shardBuilds=shards.Count,retainedShards,workerStarts=1,projectionAssemblyMs,ipc=fresh.Traffic()});
            // The caller's final hash scan and exact row comparison run under
            // this gate. No query can observe the candidate worker beforehand.
            var decision=acceptWorker is not null?await acceptWorker(combined,timeout.Token):default;
            if(decision.accepted)
            {
                if(restoreShards.HasValue)
                {
                    var importStarted=Stopwatch.GetTimestamp();
                    var indices=decision.restoreIndices??Enumerable.Range(0,shardFiles.Length).ToArray();
                    if(indices.Length>0)
                    {
                        var restored=await fresh.Query(new {method="native_restore_reference_shards",
                            files=indices.Select(i=>shardFiles[i]).ToArray(),
                            shards=indices.Select(i=>restoreShards.Value[i]).ToArray()},timeout.Token);
                        if(restored.TryGetProperty("error",out var restoreError))
                            throw new InvalidOperationException(restoreError.GetString());
                        retainedShards=restored.GetProperty("result").GetProperty("restoredShards").GetInt32();
                        if(retainedShards!=indices.Length)throw new InvalidOperationException("Incomplete reference shard restore.");
                    }
                    combined.SetValue("retainedShards",retainedShards);
                    combined.SetValue("captureMetrics",new {
                        workerStartupAndParseMs=initMs,editFingerprintMs,restoreMs=Stopwatch.GetElapsedTime(importStarted).TotalMilliseconds,
                        workerPeakWorkingSetBytes=fresh.Sample()?.peakWorkingSetBytes,
                        shardBuilds=0,retainedShards,workerStarts=1,projectionAssemblyMs,ipc=fresh.Traffic()});
                }
                Adopt();
            }
            return combined;
        }
        finally{fresh?.Dispose();gate.Release();}
    }
    private string CacheGraphResult(string? key,string result)
    {
        if(key is not null)graphCache.Store(key,result,result.Length);
        return result;
    }
    public string Dme()
    {
        var selection=DmeSelection.Inspect(this);
        return selection.SelectedDme is not null?FileInRoot(selection.SelectedDme,".dme"):
            throw new DmeSelectionException(selection);
    }
    public string FileInRoot(string path, string extension, bool requireExisting=true)
    {
        var full = Path.GetFullPath(path, Root);
        var relative = Path.GetRelativePath(Root, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative))
            throw new ArgumentException("Path outside workspace.");
        if (!Path.GetExtension(full).Equals(extension, StringComparison.OrdinalIgnoreCase) || requireExisting&&!File.Exists(full))
            throw new ArgumentException("Expected an existing " + extension + " file.");
        return full;
    }
    public string Tool(string name, string env)
    {
        var configured = Environment.GetEnvironmentVariable(env);
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var executable = name + (OperatingSystem.IsWindows() ? ".exe" : "");
        foreach (var dir in new[] { Path.Combine(AppContext.BaseDirectory, "tools"), Path.Combine(AppContext.BaseDirectory, "..", "tools") })
        {
            var path = Path.GetFullPath(Path.Combine(dir, executable));
            if (File.Exists(path)) return path;
        }
        return executable;
    }
    public ProcessStartInfo StartInfo(string executable, IEnumerable<string> arguments)
    {
        var psi = new ProcessStartInfo(executable) { WorkingDirectory = Root, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        return psi;
    }
    internal async Task<bool> WithRefactorWriteGate(long expectedRevision,Func<CancellationToken,Task<bool>> action,CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            await WaitForEditSettle(token);
            if(CurrentRevision!=expectedRevision)return false;
            return await action(token);
        }
        finally{gate.Release();}
    }

    public Task<string> Run(string executable, IEnumerable<string> args, int timeout, CancellationToken token)
        => metrics.Track("external-process", () => RunCore(executable, args, timeout, token));
    internal Task<string> RunForRevision(string executable,IEnumerable<string> args,int timeout,long expectedRevision,CancellationToken token)
        =>metrics.Track("external-process",()=>RunCore(executable,args,timeout,token,expectedRevision));
    private async Task<string> RunCore(string executable, IEnumerable<string> args, int timeout, CancellationToken token,long? expectedRevision=null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeout, 1, 1800)));
        await gate.WaitAsync(limit.Token);
        try
        {
            if(expectedRevision.HasValue)
            {
                await WaitForEditSettle(limit.Token);
                if(CurrentRevision!=expectedRevision.Value)
                    return JsonSerializer.Serialize(new {error="Workspace changed before process launch.",revision=CurrentRevision});
            }
            var stopwatch = Stopwatch.StartNew();
            using var process = Process.Start(StartInfo(executable, args)) ?? throw new InvalidOperationException("Cannot start process.");
            ProcessContainment.Assign(process);
            try
            {
                process.StandardInput.Close();
                var stdout = Capture(process.StandardOutput, limit.Token);
                var stderr = Capture(process.StandardError, limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return JsonSerializer.Serialize(new { exitCode = process.ExitCode, elapsedMs = stopwatch.ElapsedMilliseconds, stdout = await stdout, stderr = await stderr });
            }
            finally { Kill(process); }
        }
        finally { gate.Release(); }
    }
    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(3000); } }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
    private static async Task<string> Capture(StreamReader reader, CancellationToken token)
    {
        const int half = 12000;
        var head = new StringBuilder();
        var tail = new StringBuilder();
        var buffer = new char[4096];
        long total = 0;
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            total += n;
            var take = Math.Min(n, half - head.Length);
            if (take > 0) head.Append(buffer, 0, take);
            if (take < n)
            {
                tail.Append(buffer, take, n - take);
                if (tail.Length > half) tail.Remove(0, tail.Length - half);
            }
        }
        return head.ToString() + (total > half * 2 ? "\n[output truncated; end follows]\n" : "") + tail.ToString();
    }
    public Task<string> PrepareRename(string file, int line, int column, string newName, int offset, int limit, long? expectedRevision, CancellationToken token, string[]? referenceFiles = null)
        => metrics.Track("rename-preview", () => Options.NavigationBackend=="native"
            ? PrepareNativeRename(file,line,column,newName,offset,limit,expectedRevision,referenceFiles,token)
            : referenceFiles is {Length:>0} ? throw new ArgumentException("Explicit reference files require native navigation.")
            : PrepareRenameCore(file, line, column, newName, offset, limit, expectedRevision, token));

    private async Task<string> PrepareNativeRename(string file,int line,int column,string newName,int offset,int limit,long? expectedRevision,string[]? referenceFiles,CancellationToken token)
    {
        RenamePreview.ValidateName(newName);
        if(line<1||column<1||column>ushort.MaxValue)throw new ArgumentException("Expected one-based DM source coordinates.");
        if(referenceFiles is {Length:>15})throw new ArgumentException("At most 15 additional reference files.");
        var full=FileInRoot(file,".dm");
        var current=CurrentRevision;
        if(expectedRevision.HasValue&&expectedRevision.Value!=current)
            return JsonSerializer.Serialize(new {error="Index changed; restart rename preview.",revision=current});
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(300));
        var planner=new RenamePreview(this);
        var source=planner.Load(full);
        var (oldName,start)=planner.Origin(source,line,column);
        if(oldName==newName)throw new ArgumentException("New name equals old name.");
        var files=(referenceFiles??[]).Select(p=>FileInRoot(p,".dm")).Distinct().ToArray();
        // Keep the entire bounded plan on one revision. Do not hold gate
        // across Graph calls: Graph owns the worker lifecycle and locking.
        async Task<JsonElement> Query(string method,string path,string name)
        {
            using var doc=JsonDocument.Parse(await Graph(method,path,name,false,0,100,timeout.Token,expectedRevision:current));
            return doc.RootElement.Clone();
        }
        var references=await Query("native_references",full,JsonSerializer.Serialize(new {line,column=start+1,referenceFiles=files}));
        if(references.TryGetProperty("error",out _))return references.GetRawText();
        var symbols=await Query("native_symbols","",newName);
        if(symbols.TryGetProperty("error",out _))return symbols.GetRawText();
        JsonElement scopeConflicts;
        RenamePreview.Point? verifiedDeclaration=null;
        if(references.TryGetProperty("symbol",out var symbol)&&symbol.ValueKind==JsonValueKind.Object&&
            symbol.TryGetProperty("symbolId",out var identity)&&identity.ValueKind==JsonValueKind.String)
        {
            scopeConflicts=await Query("native_rename_conflicts",full,JsonSerializer.Serialize(new {line,column=start+1,newName,expectedSymbolId=identity.GetString()}));
            if(scopeConflicts.TryGetProperty("error",out _))return scopeConflicts.GetRawText();
            if(symbol.TryGetProperty("kind",out var kind)&&kind.GetString()=="var"&&
                symbol.TryGetProperty("declarationLocation",out var declaration)&&
                planner.DeclarationToken(declaration,oldName) is { } candidate)
            {
                var point=await Query("native_definition",new Uri(candidate.uri).LocalPath,
                    JsonSerializer.Serialize(new {line=candidate.line+1,column=candidate.column+1}));
                if(point.TryGetProperty("error",out _))return point.GetRawText();
                if(point.TryGetProperty("items",out var matches)&&matches.ValueKind==JsonValueKind.Array&&matches.GetArrayLength()==1)
                {
                    var found=matches[0];
                    if(found.TryGetProperty("symbolId",out var id)&&id.GetString()==identity.GetString()&&
                        found.TryGetProperty("resolution",out var resolution)&&resolution.GetString()=="field_declaration")
                        verifiedDeclaration=candidate;
                }
            }
        }
        else scopeConflicts=JsonSerializer.SerializeToElement(new {status="unsupported",blockingConflicts=0,complete=false,lexicalScopesChecked=false});
        var result=planner.BuildNative(source,new RenamePreview.Point(new Uri(full).AbsoluteUri,line-1,start),
            oldName,newName,references,symbols,scopeConflicts,offset,limit,current,verifiedDeclaration);
        if(CurrentRevision!=current)
            return JsonSerializer.Serialize(new {error="Workspace changed during rename preview; retry.",revision=CurrentRevision});
        return result;
    }
    private async Task<string> PrepareRenameCore(string file, int line, int column, string newName, int offset, int limit, long? expectedRevision, CancellationToken token)
    {
        RenamePreview.ValidateName(newName);
        if (line < 1 || column < 1) throw new ArgumentException("Line and column are one-based.");
        var full = FileInRoot(file, ".dm");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(300));
        await gate.WaitAsync(timeout.Token);
        try
        {
            var lsp = await GetWorker(timeout.Token);
            var current = indexedRevision;
            if (expectedRevision.HasValue && expectedRevision.Value != current)
                return JsonSerializer.Serialize(new { error = "Index changed; restart rename preview.", revision = current });
            var planner = new RenamePreview(this);
            var source = planner.Load(full);
            var (oldName, start) = planner.Origin(source, line, column);
            if (oldName == newName) throw new ArgumentException("New name equals old name.");
            var uri = new Uri(full).AbsoluteUri;
            var parameters = new { textDocument = new { uri }, position = new { line = line - 1, character = start }, context = new { includeDeclaration = true } };
            await lsp.Notify("textDocument/didOpen", new { textDocument = new { uri, languageId = "dm", version = 1, text = source.text } }, timeout.Token);
            JsonElement definitions, references, implementations, symbols;
            try
            {
                definitions = await lsp.Request("textDocument/definition", parameters, timeout.Token);
                references = await lsp.Request("textDocument/references", parameters, timeout.Token);
                implementations = await lsp.Request("textDocument/implementation", parameters, timeout.Token);
                // The pinned LSP builds its reference table asynchronously.
                // Retry a bounded number of times; empty is never proof of absence.
                for (int i = 0; i < 3 && references.ValueKind == JsonValueKind.Null && implementations.ValueKind == JsonValueKind.Null; i++)
                {
                    await Task.Delay(150 * (i + 1), timeout.Token);
                    references = await lsp.Request("textDocument/references", parameters, timeout.Token);
                    implementations = await lsp.Request("textDocument/implementation", parameters, timeout.Token);
                }
                symbols = await lsp.Request("workspace/symbol", new { query = newName }, timeout.Token);
            }
            finally { await lsp.Notify("textDocument/didClose", new { textDocument = new { uri } }, timeout.Token); }
            var result = planner.Build(source, new RenamePreview.Point(uri, line - 1, start), oldName, newName,
                definitions, references, implementations, symbols, offset, limit, current);
            if (current != Interlocked.Read(ref revision))
                return JsonSerializer.Serialize(new { error = "Workspace changed during rename preview; retry.", revision = Interlocked.Read(ref revision) });
            return result;
        }
        catch { DropWorker(); throw; }
        finally { gate.Release(); }
    }
    public Task<string> Semantic(string method, object parameters, string? document, int offset, int limit, CancellationToken token, int childrenOffset = 0, int varsOffset = 0, int procsOffset = 0, long? expectedRevision = null,int timeoutSeconds=300)
        => metrics.Track("lsp/" + method, () => SemanticCore(method, parameters, document, offset, limit, token, childrenOffset, varsOffset, procsOffset, expectedRevision,timeoutSeconds));
    private async Task<string> SemanticCore(string method, object parameters, string? document, int offset, int limit, CancellationToken token, int childrenOffset, int varsOffset, int procsOffset, long? expectedRevision,int timeoutSeconds)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds,1,1800)));
        await gate.WaitAsync(timeout.Token);
        try
        {
            JsonElement value = default;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (expectedRevision.HasValue && expectedRevision.Value != Interlocked.Read(ref revision))
                    throw new InvalidOperationException("Index changed; restart pagination using the new revision.");
                var lsp = await GetWorker(timeout.Token);
                if (expectedRevision.HasValue && expectedRevision.Value != Interlocked.Read(ref revision))
                    throw new InvalidOperationException("Index changed; restart pagination using the new revision.");
                string? key = document is null && (method is "workspace/symbol" or "experimental/dreammaker/objectTree2")
                    ? method + "\n" + JsonSerializer.Serialize(parameters) : null;
                if (key is not null && cache.TryGetValue(key, out var cached) && indexedRevision == Interlocked.Read(ref revision))
                {
                    value = cached;
                    cacheHits++;
                    break;
                }
                var uri = document is null ? null : new Uri(document).AbsoluteUri;
                if (document is not null)
                {
                    var text = await File.ReadAllTextAsync(document, timeout.Token);
                    await lsp.Notify("textDocument/didOpen", new { textDocument = new { uri, languageId = "dm", version = 1, text } }, timeout.Token);
                }
                value = await lsp.Request(method, parameters, timeout.Token);
                if (uri is not null)
                    await lsp.Notify("textDocument/didClose", new { textDocument = new { uri } }, timeout.Token);
                if (indexedRevision == Interlocked.Read(ref revision))
                {
                    if(key is not null)cache.Store(key,value,value.GetRawText().Length);
                    break;
                }
                if (attempt == 1) throw new InvalidOperationException("Workspace changed during analysis; retry after edits settle.");
            }
            requests++;
            if (method == "experimental/dreammaker/objectTree2")
            {
                if (expectedRevision.HasValue && expectedRevision.Value != indexedRevision)
                    throw new InvalidOperationException("Index changed; restart pagination using the new revision.");
                return TypePage.Render(value, childrenOffset, varsOffset, procsOffset, Math.Clamp(limit, 1, 100), indexedRevision);
            }
            if (value.ValueKind == JsonValueKind.Null && (method is "workspace/symbol" or "textDocument/references" or "textDocument/documentSymbol" or "textDocument/implementation"))
                value = JsonSerializer.SerializeToElement(Array.Empty<object>());
            offset = Math.Max(0, offset);
            limit = Math.Clamp(limit, 1, 100);
            if (value.ValueKind == JsonValueKind.Array)
            {
                var page = new List<JsonElement>();
                var chars = 0;
                foreach (var item in value.EnumerateArray().Skip(offset).Take(limit))
                {
                    chars += item.GetRawText().Length;
                    if (chars > 40000) break;
                    page.Add(item);
                }
                return JsonSerializer.Serialize(new { total = value.GetArrayLength(), offset, nextOffset = page.Count > 0 && offset + page.Count < value.GetArrayLength() ? (int?)(offset + page.Count) : null, items = page, oversizedItem = page.Count == 0 && offset < value.GetArrayLength() });
            }
            var raw = value.GetRawText();
            return raw.Length <= 40000 ? raw : JsonSerializer.Serialize(new { truncated = true, preview = raw[..40000] });
        }
        catch { DropWorker(); throw; }
        finally { gate.Release(); }
    }
}
