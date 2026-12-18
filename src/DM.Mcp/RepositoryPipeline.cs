using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

public sealed class RepositoryQueryStep
{
    public string Id {get;init;}="";
    public string Operation {get;init;}="";
    public string? From {get;init;}
    public string[]? Patterns {get;init;}
    public string[]? Include {get;init;}
    public string[]? Exclude {get;init;}
    public string? Mode {get;init;}
    public string GroupBy {get;init;}="file";
    public string Sort {get;init;}="count";
    public bool IgnoreCase {get;init;}
    public int Context {get;init;}
    public int Offset {get;init;}
    public int Limit {get;init;}=100;
    public int RangeBefore {get;init;}=10;
    public int RangeAfter {get;init;}=30;
    public RepositoryRange[]? Ranges {get;init;}
    public string? Format {get;init;}
    public int Before {get;init;}
    public int Count {get;init;}=80;
    public int MaxInputs {get;init;}=16;
    public bool? Emit {get;init;}
}

internal static class RepositoryPipeline
{
    private const int MaxSteps=4, MaxRetainedBytes=512*1024, MaxEmittedBytes=160*1024;
    private const long MaxReadBytes=256L*1024*1024;
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private sealed record StepResult(RepositoryQueryStep Step,JsonElement Data,bool CoverageComplete,bool PageLimited);
    private sealed record Input(string File,int StartLine,int Count);
    private static string Mode(RepositoryQueryStep s)=>s.Mode??"matches";
    private static void Validate(RepositoryQueryStep[] steps,int timeoutSeconds)
    {
        if(steps is null||steps.Length is <1 or >MaxSteps||timeoutSeconds is <1 or >60)
            throw new ArgumentException("Pipeline requires 1..4 steps and timeoutSeconds 1..60.");
        var seen=new Dictionary<string,RepositoryQueryStep>(StringComparer.Ordinal);
        int walks=0;
        foreach(var s in steps)
        {
            if(s is null||string.IsNullOrEmpty(s.Id)||s.Id.Length>32||!s.Id.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'||c=='-')||seen.ContainsKey(s.Id))
                throw new ArgumentException("Step ids must be unique and contain 1..32 ASCII letters/digits/_/-.");
            if(s.Operation is not ("list" or "search" or "read")||s.MaxInputs is <1 or >16||s.Offset<0||s.Limit is <1 or >500)
                throw new ArgumentException("Invalid pipeline operation or limits.");
            if(s.From is not null)
            {
                if(!seen.TryGetValue(s.From,out var source))throw new ArgumentException("from must reference an earlier step.");
                if(s.Operation=="list"||s.Include is not null||s.Exclude is not null||s.Ranges is not null)
                    throw new ArgumentException("Referenced steps cannot supply globs or explicit ranges; list cannot reference another step.");
                if(source.Operation=="list"&&source.GroupBy!="file"||source.Operation=="search"&&Mode(source)=="count"&&source.GroupBy!="file")
                    throw new ArgumentException("Referenced list/count results must group by file.");
            }
            else if(s.Operation is "list" or "search")
            {
                if(++walks>1)throw new ArgumentException("Only one full workspace walk is permitted; use from for scoped searches.");
            }
            if(s.Operation=="search"&&(s.Patterns is not {Length:>0 and <=8}||Mode(s) is not ("count" or "matches" or "ranges")))
                throw new ArgumentException("Search requires 1..8 patterns and a supported mode.");
            if(s.Operation=="read"&&(s.Before is <0 or >399||s.Count is <1 or >400||s.From is null&&s.Ranges is not {Length:>0 and <=16}))
                throw new ArgumentException("Read requires ranges or from; before 0..399, count 1..400.");
            if(s.Format is not null&&(s.Operation!="read"||s.Format is not ("text" or "json")))
                throw new ArgumentException($"Step '{s.Id}': format must be text or json and is only supported by read.");
            if(s.Operation!="read"&&s.Ranges is not null||s.Operation!="search"&&s.Patterns is not null||
                s.Operation=="read"&&(s.Include is not null||s.Exclude is not null))
                throw new ArgumentException("Arguments do not belong to this operation.");
            seen.Add(s.Id,s);
        }
    }
    private static bool Flag(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.True;
    private static bool PageLimited(JsonElement e)=>Flag(e,"oversizedItem")||e.TryGetProperty("nextOffset",out var next)&&next.ValueKind!=JsonValueKind.Null||
        e.TryGetProperty("offset",out var offset)&&offset.GetInt64()>0;
    private static JsonElement Items(StepResult r)=>r.Step.Operation switch
    {
        "list"=>r.Data.GetProperty("entries").GetProperty("items"),
        "search"=>r.Data.GetProperty("results").GetProperty("items"),
        _=>r.Data.GetProperty("sections")
    };
    private static Input[] Inputs(StepResult source,RepositoryQueryStep step)
    {
        var inputs=new List<Input>();
        foreach(var row in Items(source).EnumerateArray())
        {
            var file=row.GetProperty(source.Step.Operation=="list"||source.Step.Operation=="search"&&Mode(source.Step)=="count"?"path":"file").GetString()!;
            int start=1,count=step.Count;
            if(step.Operation=="read")
            {
                if(source.Step.Operation=="search"&&Mode(source.Step)=="matches")
                    start=Math.Max(1,row.GetProperty("line").GetInt32()-step.Before);
                else if(source.Step.Operation=="search"&&Mode(source.Step)=="ranges")
                {
                    start=row.GetProperty("startLine").GetInt32();
                    count=row.GetProperty("endLine").GetInt32()-start+1;
                }
                else if(source.Step.Operation=="read")start=row.GetProperty("startLine").GetInt32();
            }
            inputs.Add(new(file,start,count));
        }
        return inputs.Distinct().ToArray();
    }
    // Keep typed sections internally for downstream references, even when emitting text.
    private static JsonElement TextResult(JsonElement data)
    {
        var text=new StringBuilder();
        foreach(var section in data.GetProperty("sections").EnumerateArray())
        {
            text.AppendLine($"--- {section.GetProperty("file").GetString()}:{section.GetProperty("startLine").GetInt32()} ---");
            foreach(var row in section.GetProperty("lines").EnumerateArray())
                text.AppendLine($"{row.GetProperty("line").GetInt32()}: {row.GetProperty("text").GetString()}");
            var next=section.GetProperty("nextLine");
            text.AppendLine($"[nextLine: {(next.ValueKind==JsonValueKind.Null?"EOF":next.GetInt32().ToString())}]");
        }
        if(Flag(data,"truncated"))text.AppendLine("[output truncated; request the remaining ranges]");
        return JsonSerializer.SerializeToElement(new{format="text",text=text.ToString(),truncated=Flag(data,"truncated"),
            requestedRanges=data.GetProperty("requestedRanges"),returnedRanges=data.GetProperty("returnedRanges")},Json);
    }
    internal static async Task<string> Run(Workspace ws,RepositoryQueryStep[] steps,int timeoutSeconds,CancellationToken caller)
    {
        Validate(steps,timeoutSeconds);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var token=deadline.Token;
        var budget=new SurveyReadBudget(MaxReadBytes);
        var completed=new Dictionary<string,StepResult>(StringComparer.Ordinal);
        var output=new List<Dictionary<string,object?>>();
        int retained=0,emitted=0;
        bool coverageComplete=true;
        string status="ok";
        foreach(var step in steps)
        {
            var info=new Dictionary<string,object?>{{"id",step.Id},{"operation",step.Operation},{"from",step.From}};
            try
            {
                token.ThrowIfCancellationRequested();
                Input[]? inputs=null;
                bool sourceLimited=false,inputsTruncated=false;
                if(step.From is not null)
                {
                    var source=completed[step.From];
                    inputs=Inputs(source,step);
                    sourceLimited=!source.CoverageComplete||source.PageLimited;
                    inputsTruncated=inputs.Length>step.MaxInputs;
                    info["inputItems"]=inputs.Length;
                    inputs=inputs.Take(step.MaxInputs).ToArray();
                    info["inputsUsed"]=inputs.Length;
                }
                info["sourceLimited"]=sourceLimited;
                info["inputsTruncated"]=inputsTruncated;
                string result;
                switch(step.Operation)
                {
                    case "list":
                        result=RepositorySurvey.List(ws,step.Include,step.Exclude,step.GroupBy,step.Offset,step.Limit,token);
                        break;
                    case "search":
                        var include=inputs is null&&step.Include is not {Length:>0}?new[]{"**/*.dm"}:step.Include;
                        result=await RepositorySurvey.Search(ws,step.Patterns!,include,step.Exclude,Mode(step),step.GroupBy,step.Sort,step.IgnoreCase,
                            step.Context,step.Offset,step.Limit,token,step.RangeBefore,step.RangeAfter,inputs?.Select(i=>i.File).ToArray(),budget);
                        break;
                    default:
                        var ranges=inputs?.Select(i=>new RepositoryRange(i.File,i.StartLine,i.Count)).ToArray()??step.Ranges!;
                        result=ranges.Length==0?"{\"sections\":[],\"truncated\":false,\"requestedRanges\":0,\"returnedRanges\":0}":
                            await RepositorySurvey.Read(ws,null,1,80,ranges,"json",token,budget);
                        break;
                }
                token.ThrowIfCancellationRequested();
                int cost=Encoding.UTF8.GetByteCount(result);
                if(retained+cost>MaxRetainedBytes)throw new InvalidOperationException("Pipeline retained-result budget exceeded.");
                retained+=cost;
                using var doc=JsonDocument.Parse(result);
                var data=doc.RootElement.Clone();
                bool ownComplete=step.Operation=="read"?!Flag(data,"truncated")&&
                    !data.GetProperty("sections").EnumerateArray().Any(section=>Flag(section,"linesTruncated")):Flag(data,"complete");
                bool pageLimited=step.Operation switch
                {
                    "list"=>PageLimited(data.GetProperty("entries")),
                    "search"=>PageLimited(data.GetProperty("results")),
                    _=>Flag(data,"truncated")
                };
                bool covered=ownComplete&&!sourceLimited&&!inputsTruncated;
                completed.Add(step.Id,new(step,data,covered,pageLimited));
                info["coverageComplete"]=covered;
                info["pageLimited"]=pageLimited;
                if(step.Operation=="search")info["countsAreLowerBounds"]=!covered;
                if(!covered)info["warning"]="Incomplete coverage: upstream pages, input limits, scan or read limits may omit evidence. Zero matches do not establish absence.";
                else if(pageLimited)info["warning"]="Only a result page is returned; downstream references will consume only this page.";
                info["resultBytes"]=cost;
                coverageComplete&=covered;
                if(step.Emit??ReferenceEquals(step,steps[^1]))
                {
                    var payload=step.Operation=="read"&&step.Format=="text"?TextResult(data):data;
                    int payloadCost=Encoding.UTF8.GetByteCount(payload.GetRawText());
                    info["emittedResultBytes"]=payloadCost;
                    if(emitted+payloadCost<=MaxEmittedBytes){info["result"]=payload;emitted+=payloadCost;}
                    else{info.Remove("emittedResultBytes");info["resultOmitted"]="output_budget";coverageComplete=false;}
                }
            }
            catch(OperationCanceledException) when(!caller.IsCancellationRequested&&deadline.IsCancellationRequested)
            {
                info["error"]="Pipeline cooperative deadline exceeded.";
                coverageComplete=false;status="timed_out";
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
            {
                Console.Error.WriteLine($"dm_query_pipeline step '{step.Id}': {e}");
                info["error"]=e.Message;
                coverageComplete=false;status="error";
            }
            output.Add(info);
            if(status!="ok")break;
        }
        caller.ThrowIfCancellationRequested();
        return JsonSerializer.Serialize(new{status,coverageComplete,warning=coverageComplete?null:"Pipeline coverage is incomplete; absence cannot be inferred from empty/zero results.",steps=output,completedSteps=completed.Count,requestedSteps=steps.Length,
            bytesRead=budget.Used,readByteLimit=MaxReadBytes,retainedBytes=retained,emittedResultBytes=emitted,
            coverage="Live read-only pipeline. References consume only returned pages. Scoped search reads whole selected files, not selected ranges. No atomic filesystem snapshot."},Json);
    }
}
