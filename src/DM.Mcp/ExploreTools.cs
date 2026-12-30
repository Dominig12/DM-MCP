using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ExploreStep(string Op, Dictionary<string,JsonElement>? Args=null, bool? Emit=null, string[]? Select=null);

// Only these two tools are registered with the SDK. The private operations have
// already been intersected with the operator's enabled groups at startup.
internal sealed class ExploreTools(Workspace workspace, IReadOnlyDictionary<string,McpServerTool> operations)
{
    private const int MaxRetained=512*1024, MaxOutput=128*1024;
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    private static CallToolResult Reply(object value,int budget,bool error=false)
    {
        var text=JsonSerializer.Serialize(value,Json);
        int bytes=Encoding.UTF8.GetByteCount(text);
        if(bytes>budget)
        {
            text=JsonSerializer.Serialize(new {error="Output omitted. Reduce limit/count, use select or raise maxBytes.",
                code="output_budget",requiredBytes=bytes,maxBytes=budget});
            error=true;
        }
        return new(){IsError=error,Content=[new TextContentBlock{Text=text}]};
    }

    [McpServerTool(Name="dm_discover",ReadOnly=true,OpenWorld=false),
     Description("Find read-only BYOND DM operations for dm_query. Empty query lists names. Search by name or keyword for signatures (! required), schema=true for descriptions and JSON schemas (3/page). Use offset for more.")]
    public CallToolResult Discover(string query="",bool schema=false,int offset=0,int limit=50)
    {
        const int budget=16*1024;
        if(query is null||query.Length>128||offset<0||limit is <1 or >50)
            return Reply(new{error="Use query up to 128 characters, offset >= 0, limit 1..50."},budget,true);
        var terms=query.Split([' ','_'],StringSplitOptions.RemoveEmptyEntries);
        var catalog=operations.Values.Select(t=>t.ProtocolTool);
        bool exact=catalog.Any(t=>t.Name.Equals(query,StringComparison.OrdinalIgnoreCase));
        var matches=catalog.Where(t=>exact?t.Name.Equals(query,StringComparison.OrdinalIgnoreCase):terms.All(term=>
                t.Name.Contains(term,StringComparison.OrdinalIgnoreCase)||t.Description?.Contains(term,StringComparison.OrdinalIgnoreCase)==true))
            .OrderByDescending(t=>terms.All(term=>t.Name.Contains(term,StringComparison.OrdinalIgnoreCase)))
            .ThenBy(t=>t.Name,StringComparer.Ordinal).ToArray();
        var items=new List<object>();
        foreach(var tool in matches.Skip(offset).Take(schema?Math.Min(limit,3):limit))
        {
            if(schema)items.Add(new{op=tool.Name,description=tool.Description,inputSchema=tool.InputSchema});
            else if(terms.Length==0)items.Add(tool.Name);
            else
            {
                var required=Required(tool.InputSchema).ToHashSet(StringComparer.Ordinal);
                var args=tool.InputSchema.GetProperty("properties").EnumerateObject().Select(p=>p.Name+(required.Contains(p.Name)?"!":""));
                items.Add($"{tool.Name}({string.Join(',',args)})");
            }
        }
        int? next=offset+items.Count<matches.Length?offset+items.Count:null;
        return Reply(new{items,total=matches.Length,nextOffset=next},budget);
    }

    private static IEnumerable<string> Required(JsonElement schema)=>schema.TryGetProperty("required",out var keys)
        ? keys.EnumerateArray().Select(k=>k.GetString()!) : [];

    [McpServerTool(Name="dm_query",ReadOnly=true,OpenWorld=false),
     Description("Run 1..4 read-only steps {op,args} from dm_discover. Example dm_search_symbols {query:'proc/fire',matchMode:'exact',compact:true} then dm_read_source {file:{$ref:'0.items.0.file'},startLine:{$ref:'0.items.0.line'},count:8}. $ref copies a scalar from an earlier raw result (zero-based). Only last emits by default. emit=true includes a step, select=['items.*.name','total'] picks paths (one array wildcard). Tables use $columns/$rows plus optional $shared per row. maxBytes 1024..131072 caps UTF-8 result text. One inventory/search walk. Live files, partial evidence.")]
    public async Task<CallToolResult> Query(ExploreStep[] steps,RequestContext<CallToolRequestParams> context,
        int maxBytes=12288,int timeoutSeconds=120,bool tables=true,CancellationToken cancellationToken=default)
    {
        if(steps is not {Length:>=1 and <=4}||maxBytes is <1024 or >MaxOutput||timeoutSeconds is <1 or >300)
            return Reply(new{error="Expected 1..4 steps, maxBytes 1024..131072, timeoutSeconds 1..300."},1024,true);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var token=deadline.Token;
        var raw=new List<JsonElement>();
        var output=new List<Dictionary<string,object>>();
        int retained=0,index=0,walks=0;
        long? revision=null;
        try
        {
            for(;index<steps.Length;index++)
            {
                var step=steps[index];
                if(step is null||string.IsNullOrEmpty(step.Op)||!operations.TryGetValue(step.Op,out var tool))
                    throw new ArgumentException("Unknown or disabled operation. Use dm_discover.");
                if(step.Op is ("dm_search_text" or "dm_list_repository" or "dm_list_project_files" or "dm_query_pipeline") && ++walks>1)
                    throw new ArgumentException("Only one workspace walk. Use dm_query_pipeline for scoped searches.");
                if(step.Op=="dm_query_pipeline"&&steps.Length!=1)
                    throw new ArgumentException("Run dm_query_pipeline as a single operation.");
                if(step.Select is not null && (step.Emit==false||step.Select.Length is <1 or >12||
                    step.Select.Any(s=>!ValidPath(s,allowWildcard:true))||step.Select.Distinct(StringComparer.Ordinal).Count()!=step.Select.Length))
                    throw new ArgumentException("select requires 1..12 distinct dot paths and cannot use emit=false.");
                ValidateArguments(step.Args,tool.ProtocolTool.InputSchema);
            }
            for(index=0;index<steps.Length;index++)
            {
                token.ThrowIfCancellationRequested();
                var step=steps[index];
                var tool=operations[step.Op];
                Dictionary<string,JsonElement> args;
                try { args=Bind(step.Args,raw); }
                catch(ArgumentException ex) when(raw.Count>0)
                {
                    return Reply(new{step=index,error=ex.Message,revision,sources=raw.Select(Summary)},maxBytes,true);
                }
                var properties=tool.ProtocolTool.InputSchema.GetProperty("properties");
                if(revision.HasValue && properties.TryGetProperty("expectedRevision",out _))
                {
                    if(args.TryGetValue("expectedRevision",out var expected)&&expected.ValueKind!=JsonValueKind.Null&&
                        (expected.ValueKind!=JsonValueKind.Number||!expected.TryGetInt64(out var requested)||requested!=revision))
                        throw new ArgumentException("Conflicting expectedRevision. Restart the query.");
                    args["expectedRevision"]=JsonSerializer.SerializeToElement(revision.Value);
                }
                CheckArgumentSize(args); // Include resolved references and the injected revision.
                if(revision.HasValue && workspace.CurrentRevision!=revision)return Stale(index,maxBytes);
                var request=new CallToolRequestParams{Name=step.Op,Arguments=args};
                var nested=new RequestContext<CallToolRequestParams>(context.Server,context.JsonRpcRequest,request)
                    {Services=context.Services,MatchedPrimitive=tool};
                var result=await workspace.Usage.Track(nested,()=>tool.InvokeAsync(nested,token),cancellationToken,inner:true);
                token.ThrowIfCancellationRequested();
                if(result.Content is not [TextContentBlock {Text:var text}])
                    throw new InvalidDataException("Expected a single text result.");
                if(result.IsError==true)return Failure(index,text,maxBytes);
                retained+=Encoding.UTF8.GetByteCount(text);
                if(retained>MaxRetained)throw new InvalidOperationException("Retained data exceeded 512 KiB. Use smaller pages.");
                bool plain=step.Op=="dm_read_source"&&(!args.TryGetValue("format",out var format)||format.GetString()=="text");
                var data=plain?JsonSerializer.SerializeToElement(text,Json):JsonElement.Parse(text);
                if(data.ValueKind==JsonValueKind.Object)
                {
                    if(step.Op=="dm_query_pipeline"&&data.GetProperty("status").GetString()!="ok")
                    {
                        var failed=data.GetProperty("steps").EnumerateArray().Last();
                        return Reply(new{step=index,error="Pipeline failed",status=data.GetProperty("status"),
                            completedSteps=data.GetProperty("completedSteps"),detail=failed},maxBytes,true);
                    }
                    if(data.TryGetProperty("error",out var error)&&error.ValueKind!=JsonValueKind.Null)
                        return Reply(new{step=index,error="Operation failed",detail=data},maxBytes,true);
                    if(data.TryGetProperty("revision",out var stamp)&&stamp.ValueKind==JsonValueKind.Number)
                    {
                        revision??=stamp.GetInt64();
                        if(stamp.GetInt64()!=revision)return Stale(index,maxBytes);
                    }
                }
                raw.Add(data);
                var item=new Dictionary<string,object>{{"op",step.Op}};
                bool emit=step.Emit??(step.Select!=null||index==steps.Length-1);
                if(!emit||step.Select!=null)
                {
                    item["view"]=emit?"selected":"omitted";
                    item["summary"]=Summary(data);
                }
                if(emit)
                {
                    var view=step.Select==null?data:Project(data,step.Select,token);
                    var packed=tables?ExploreTables.Pack(view,token):view;
                    if(!packed.Equals(view))item["packed"]=true;
                    item["result"]=packed;
                }
                output.Add(item);
            }
            // A live file read after a semantic lookup may overlap an external edit.
            if(revision.HasValue&&steps.Length>1)
            {
                await workspace.CheckObservedInputs(token);
                if(revision!=workspace.CurrentRevision)return Stale(steps.Length-1,maxBytes);
            }
            token.ThrowIfCancellationRequested();
            var response=new Dictionary<string,object>{{"steps",output}};
            if(revision.HasValue)response["revision"]=revision.Value;
            if(output.Any(o=>o.ContainsKey("view")))response["warning"]="Selected or omitted results may hide evidence. Check original pages before inferring absence.";
            return Reply(response,maxBytes);
        }
        catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested&&deadline.IsCancellationRequested)
        {
            return Reply(new{step=Math.Min(index,steps.Length-1),error="Query deadline exceeded.",timedOut=true},maxBytes,true);
        }
        catch(DmeSelectionException error)
        {
            return Reply(new{step=index,error="DME selection failed",detail=JsonElement.Parse(error.ToJson())},maxBytes,true);
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException
            or UnauthorizedAccessException or JsonException or FormatException or ModelContextProtocol.McpException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(index,ex.Message,maxBytes);
        }
    }

    private CallToolResult Stale(int step,int budget)=>Reply(new{step,error="Workspace changed. Restart the query.",revision=workspace.CurrentRevision},budget,true);
    private static CallToolResult Failure(int step,string error,int budget)=>Reply(new{step,error=error.Length>320?error[..320]+"…":error},budget,true);

    private static void ValidateArguments(Dictionary<string,JsonElement>? args,JsonElement schema)
    {
        var properties=schema.GetProperty("properties");
        foreach(var key in Required(schema))
            if(args==null||!args.TryGetValue(key,out var value)||value.ValueKind==JsonValueKind.Null)
                throw new ArgumentException($"Missing required argument '{key}'.");
        if(args==null)return;
        foreach(var key in args.Keys)
            if(!properties.TryGetProperty(key,out _))throw new ArgumentException($"Unknown argument '{key}'. Use dm_discover with schema=true.");
        CheckArgumentSize(args);
    }

    private static void CheckArgumentSize(Dictionary<string,JsonElement> args)
    {
        if(JsonSerializer.SerializeToUtf8Bytes(args,Json).Length>64*1024)
            throw new ArgumentException("Step arguments exceed 64 KiB.");
    }

    private static bool ValidPath(string path,bool allowWildcard=false)=>!string.IsNullOrEmpty(path)&&path.Length<=192&&
        path.Count(c=>c=='*')<=(allowWildcard?1:0)&&
        path.Split('.').All(p=>p=="*"||p.Length>0&&p.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'));

    private static JsonElement Resolve(JsonElement data,IEnumerable<string> path)
    {
        foreach(var part in path)
        {
            if(data.ValueKind==JsonValueKind.Object&&data.TryGetProperty(part,out var child))data=child;
            else if(data.ValueKind==JsonValueKind.Array&&int.TryParse(part,out var index)&&index>=0&&index<data.GetArrayLength())data=data[index];
            else throw new ArgumentException($"Missing result path segment '{part}'. Check the source page and empty results.");
        }
        return data;
    }

    private static Dictionary<string,JsonElement> Bind(Dictionary<string,JsonElement>? args,List<JsonElement> raw)
    {
        var bound=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        if(args==null)return bound;
        foreach(var (key,value) in args)
        {
            if(value.ValueKind!=JsonValueKind.Object){bound.Add(key,value);continue;}
            if(value.GetPropertyCount()!=1||!value.TryGetProperty("$ref",out var reference)||reference.ValueKind!=JsonValueKind.String||
                !ValidPath(reference.GetString()!))throw new ArgumentException("Expected {$ref:'0.items.0.name'} as an argument value.");
            var parts=reference.GetString()!.Split('.');
            if(parts.Length<2||!int.TryParse(parts[0],out int index)||index<0||index>=raw.Count)
                throw new ArgumentException("$ref must address a field of an earlier step.");
            var scalar=Resolve(raw[index],parts.Skip(1));
            if(scalar.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null||scalar.GetRawText().Length>16384)
                throw new ArgumentException("$ref needs a non-null scalar of at most 16384 characters.");
            bound.Add(key,scalar);
        }
        return bound;
    }

    private static JsonElement Project(JsonElement data,string[] paths,CancellationToken token)
    {
        var projection=new Dictionary<string,JsonElement>();
        int bytes=0;
        foreach(var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var parts=path.Split('.');
            var star=Array.IndexOf(parts,"*");
            var value=Resolve(data,star<0?parts:parts[..star]);
            if(star>=0)
            {
                if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength()>1024)
                    throw new ArgumentException("Wildcard requires an array of up to 1024 items.");
                var tail=parts[(star+1)..];
                value=JsonSerializer.SerializeToElement(value.EnumerateArray().Select(row=>Resolve(row,tail)),Json);
            }
            bytes+=Encoding.UTF8.GetByteCount(value.GetRawText());
            if(bytes>MaxRetained)throw new ArgumentException("Projection exceeds 512 KiB.");
            projection.Add(path,value);
        }
        return JsonSerializer.SerializeToElement(projection,Json);
    }

    private static Dictionary<string,JsonElement> Summary(JsonElement data)
    {
        var result=new Dictionary<string,JsonElement>();
        if(data.ValueKind!=JsonValueKind.Object)return result;
        void Page(JsonElement page,string prefix)
        {
            foreach(var p in page.EnumerateObject())
                if(p.Name is "total" or "returned" or "offset" or "nextOffset" or "oversizedItem" or "truncated" or "complete" or
                   "partial" or "parseErrors" or "countsAreLowerBounds" or "coverageComplete" or "semanticPartial" or "snapshot" or
                   "sha256" or "status" or "pages" or "filterUnknownCounts" or "listBudgetExhausted" or "accessScanTruncated" or
                   "annotationDiagnosticsTruncated" or "requestedRanges" or "returnedRanges")
                    result.Add(prefix+p.Name,p.Value);
        }
        Page(data,"");
        foreach(var p in data.EnumerateObject())
            if(p.Value.ValueKind==JsonValueKind.Object&&p.Value.TryGetProperty("nextOffset",out _))Page(p.Value,p.Name+".");
        if(data.TryGetProperty("sections",out var sections)&&sections.ValueKind==JsonValueKind.Array)
        {
            result["nextLines"]=JsonSerializer.SerializeToElement(sections.EnumerateArray().Select(s=>s.GetProperty("nextLine")));
            if(sections.EnumerateArray().Any(s=>s.GetProperty("linesTruncated").GetBoolean()))
                result["linesTruncated"]=JsonSerializer.SerializeToElement(true);
        }
        if(data.TryGetProperty("results",out var results)&&results.ValueKind==JsonValueKind.Object&&
            results.TryGetProperty("items",out var rows)&&rows.ValueKind==JsonValueKind.Array)
            foreach(var key in new[]{"contextTruncated","linesTruncated"})
                if(rows.EnumerateArray().Any(row=>row.ValueKind==JsonValueKind.Object&&row.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.True))
                    result[key]=JsonSerializer.SerializeToElement(true);
        return result;
    }
}
