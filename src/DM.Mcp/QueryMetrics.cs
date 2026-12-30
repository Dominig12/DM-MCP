using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

// Keep only known operation names, finite mode labels and counters. Never retain
// request objects, expressions, paths, source excerpts or diagnostic messages.
internal sealed class QueryMetrics
{
    private const int MaxShapes=256;
    private readonly DateTimeOffset startedUtc=DateTimeOffset.UtcNow;
    private readonly Dictionary<string,Counter> calls=new(StringComparer.Ordinal), steps=new(StringComparer.Ordinal);
    private readonly object sync=new();

    private sealed class Counter
    {
        internal long Calls,Errors,Cancelled,Timeouts,Empty,Partial,More,Budget,Bytes,MaxBytes,Packed,Rejected;
        internal double TotalMs;
    }

    private const string ParentOutcome="DM.Mcp.QueryMetrics.OuterCall";
    private sealed class Outcome
    {
        internal long Bytes;
        internal bool Error,Cancelled,Timeout,Empty,Partial,More,Budget,Packed,Rejected;
    }

    private static JsonElement Field(JsonElement obj,string key)
        => obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var v)?v:default;
    private static string? Label(JsonElement v)=>v.ValueKind==JsonValueKind.String?v.GetString():null;
    private static string Variant(string name,JsonElement option)
    {
        string Mode(params ReadOnlySpan<string> choices)
        {
            if(option.ValueKind==JsonValueKind.Undefined)return choices[0];
            if(option.ValueKind==JsonValueKind.String)
                foreach(var choice in choices)if(option.ValueEquals(choice))return choice;
            return "?";
        }
        return name switch
        {
            "dm_search_text" => name+"/"+Mode("count","matches","ranges"),
            "dm_search_symbols" => name+"/"+Mode("legacy","prefix","exact","contains"),
            "dm_find_subtypes" => name+"/"+Mode("rows","count"),
            "dm_read_source" => name+"/"+Mode("text","json"),
            "dm_discover" => option.ValueKind==JsonValueKind.True?"dm_discover/schema":"dm_discover/search",
            _ => name
        };
    }
    private static string ModeKey(string name)=>name switch
    {
        "dm_search_symbols"=>"matchMode", "dm_read_source"=>"format", "dm_discover"=>"schema", _=>"mode"
    };

    private static string? Shape(CallToolRequestParams? request)
    {
        if(request?.Name is not { } name)return "unknown";
        if(name=="dm_get_performance")return null;
        JsonElement Arg(string key)=>request.Arguments?.TryGetValue(key,out var v)==true?v:default;
        if(name=="dm_query")
        {
            var sequence=Arg("steps");
            if(sequence.ValueKind!=JsonValueKind.Array||sequence.GetArrayLength() is <1 or >4)return "dm_query/invalid";
            var labels=new List<string>();
            foreach(var step in sequence.EnumerateArray())
            {
                var op=ToolGroups.ExplorationName(Field(step,"op"));
                if(op is null)return "dm_query/invalid";
                if(op=="dm_get_performance"&&sequence.GetArrayLength()==1)return null;
                labels.Add(Variant(op,Field(Field(step,"args"),ModeKey(op)))+
                    (Field(step,"select").ValueKind==JsonValueKind.Array?"[select]":""));
            }
            return "dm_query:"+string.Join(" > ",labels);
        }
        return name=="dm_discover"||ToolGroups.KnownOperation(name)?Variant(name,Arg(ModeKey(name))):"unknown";
    }

    // Only inspect known envelope fields. Source text and arbitrary nested DM
    // values are never interpreted as response statuses.
    private static void Inspect(JsonElement data,Outcome outcome)
    {
        if(data.ValueKind!=JsonValueKind.Object)return;
        bool Flag(string key)=>Field(data,key).ValueKind==JsonValueKind.True;
        var status=Label(Field(data,"status"));
        var code=Label(Field(data,"code"));
        outcome.Budget|=code=="output_budget";
        outcome.Rejected|=code=="tool_concurrency_limit";
        outcome.Timeout|=Flag("timedOut")||status=="timed_out";
        var exitCode=Field(data,"exitCode");
        outcome.Error|=exitCode.ValueKind==JsonValueKind.Number&&exitCode.TryGetInt32(out var exit)&&exit!=0||
            Field(data,"error").ValueKind is JsonValueKind.String or JsonValueKind.Object ||
            status is "error" or "failed" or "compile_failed" || outcome.Timeout;
        outcome.Partial|=Flag("partial")||Flag("semanticPartial")||Flag("truncated")||Flag("linesTruncated")||
            Flag("countsAreLowerBounds")||Flag("oversizedItem")||Field(data,"complete").ValueKind==JsonValueKind.False||
            Field(data,"coverageComplete").ValueKind==JsonValueKind.False;
        var matches=Field(Field(data,"results"),"items");
        if(matches.ValueKind==JsonValueKind.Array)
            outcome.Partial|=matches.EnumerateArray().Any(row=>Field(row,"contextTruncated").ValueKind==JsonValueKind.True||
                Field(row,"linesTruncated").ValueKind==JsonValueKind.True);
        foreach(var page in new[]{data,Field(data,"entries"),Field(data,"results"),Field(data,"files")})
        {
            var total=Field(page,"total");
            outcome.Empty|=total.ValueKind==JsonValueKind.Number&&total.TryGetInt64(out long n)&&n==0;
            outcome.More|=Field(page,"nextOffset").ValueKind==JsonValueKind.Number;
            outcome.Partial|=Field(page,"oversizedItem").ValueKind==JsonValueKind.True;
        }
        var pages=Field(data,"pages");
        if(pages.ValueKind==JsonValueKind.Object)
            foreach(var page in pages.EnumerateObject())outcome.More|=Field(page.Value,"nextOffset").ValueKind==JsonValueKind.Number;
        var sections=Field(data,"sections");
        if(sections.ValueKind==JsonValueKind.Array)
            foreach(var section in sections.EnumerateArray())
            {
                outcome.Partial|=Field(section,"linesTruncated").ValueKind==JsonValueKind.True;
                outcome.More|=Field(section,"nextLine").ValueKind==JsonValueKind.Number;
            }
    }

    private static void Measure(CallToolResult result,Outcome outcome)
    {
        outcome.Error=result.IsError==true;
        foreach(var block in result.Content.OfType<TextContentBlock>())
        {
            outcome.Bytes+=Encoding.UTF8.GetByteCount(block.Text);
            if(outcome.Bytes>512*1024||!block.Text.StartsWith('{'))continue;
            try
            {
                using var doc=JsonDocument.Parse(block.Text);
                var data=doc.RootElement;
                Inspect(data,outcome);
                Inspect(Field(data,"detail"),outcome);
                var sequence=Field(data,"steps");
                if(sequence.ValueKind!=JsonValueKind.Array)continue;
                foreach(var step in sequence.EnumerateArray())
                {
                    outcome.Packed|=Field(step,"packed").ValueKind==JsonValueKind.True;
                    // dm_query operations already contributed their raw flags before packing.
                    if(Field(step,"operation").ValueKind==JsonValueKind.String)
                    {
                        Inspect(step,outcome);
                        Inspect(Field(step,"result"),outcome);
                    }
                }
            }
            catch(JsonException){ /* Plain text still contributes to the byte count. */ }
        }
    }

    internal async ValueTask<CallToolResult> Track(RequestContext<CallToolRequestParams> context,
        Func<ValueTask<CallToolResult>> invoke,CancellationToken caller,bool inner=false)
    {
        var key=Shape(context.Params);
        if(key is null)return await invoke();
        var start=Stopwatch.GetTimestamp();
        var outcome=new Outcome();
        if(!inner&&context.Params?.Name=="dm_query")context.Items[ParentOutcome]=outcome;
        try
        {
            var result=await invoke();
            Measure(result,outcome);
            return result;
        }
        catch(OperationCanceledException)
        {
            outcome.Cancelled=caller.IsCancellationRequested;
            outcome.Timeout=outcome.Error=!outcome.Cancelled;
            throw;
        }
        catch { outcome.Error=true; throw; }
        finally
        {
            if(inner&&context.Items.TryGetValue(ParentOutcome,out var parent)&&parent is Outcome call)
            {
                call.Empty|=outcome.Empty;
                call.Partial|=outcome.Partial;
                call.More|=outcome.More;
                call.Timeout|=outcome.Timeout;
            }
            Record(inner?steps:calls,key,outcome,Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    internal void Rejected(string text)=>Record(calls,"rejected",new Outcome
        {Rejected=true,Error=true,Bytes=Encoding.UTF8.GetByteCount(text)},0);

    private void Record(Dictionary<string,Counter> target,string key,Outcome outcome,double ms)
    {
        lock(sync)
        {
            if(target.Count>=MaxShapes&&!target.ContainsKey(key))key="other";
            if(!target.TryGetValue(key,out var c))target.Add(key,c=new());
            c.Calls++; c.TotalMs+=ms; c.Bytes+=outcome.Bytes; c.MaxBytes=Math.Max(c.MaxBytes,outcome.Bytes);
            if(outcome.Error)c.Errors++;
            if(outcome.Cancelled)c.Cancelled++;
            if(outcome.Timeout)c.Timeouts++;
            if(outcome.Empty)c.Empty++;
            if(outcome.Partial)c.Partial++;
            if(outcome.More)c.More++;
            if(outcome.Budget)c.Budget++;
            if(outcome.Packed)c.Packed++;
            if(outcome.Rejected)c.Rejected++;
        }
    }

    private static object Row(KeyValuePair<string,Counter> entry)
    {
        var c=entry.Value;
        return new {query=entry.Key,calls=c.Calls,errors=c.Errors,cancelled=c.Cancelled,timeouts=c.Timeouts,
            empty=c.Empty,partial=c.Partial,more=c.More,budget=c.Budget,packed=c.Packed,rejected=c.Rejected,
            bytes=c.Bytes,meanBytes=Math.Round((double)c.Bytes/c.Calls,1),maxBytes=c.MaxBytes,
            totalMs=Math.Round(c.TotalMs,3),meanMs=Math.Round(c.TotalMs/c.Calls,3)};
    }

    internal string Snapshot(string view,string sort,int offset,int limit)
    {
        if(view is not ("usage" or "steps")||sort is not ("calls" or "bytes" or "errors" or "time")||offset<0||limit is <1 or >50)
            return JsonSerializer.Serialize(new {error="Use view=host/usage/steps, sort=calls/bytes/errors/time, offset >= 0 and limit 1..50."});
        var source=view=="steps"?steps:calls;
        object result;
        lock(sync)
        {
            var rows=source.OrderByDescending(x=>sort switch {"bytes"=>x.Value.Bytes,"errors"=>x.Value.Errors,
                "time"=>x.Value.TotalMs,_=>x.Value.Calls}).ThenBy(x=>x.Key,StringComparer.Ordinal)
                .Skip(offset).Take(limit).Select(Row).ToArray();
            result=new {view,sort,startedUtc,total=source.Count,offset,nextOffset=offset+rows.Length<source.Count?(int?)(offset+rows.Length):null,
                totalCalls=source.Values.Sum(c=>c.Calls),totalBytes=source.Values.Sum(c=>c.Bytes),totalErrors=source.Values.Sum(c=>c.Errors),items=rows,
                coverage="Session only. UTF-8 text bytes. Flags may overlap and require recognized result fields. Excludes standalone performance reads."};
        }
        return JsonSerializer.Serialize(result);
    }

    internal object Report()
    {
        lock(sync)return new {schema=1,mode=ToolGroups.Mode,startedUtc,endedUtc=DateTimeOffset.UtcNow,
            calls=calls.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(Row).ToArray(),
            steps=steps.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(Row).ToArray()};
    }
}
