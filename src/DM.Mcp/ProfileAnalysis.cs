using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

internal static class ProfileAnalysis
{
    private static readonly string[] Columns=["name","self","total","real","over","calls"];
    private const int MaxBytes=32*1024*1024;
    private const int MaxRows=250_000;
    private sealed record Row(string name,decimal self,decimal total,decimal real,decimal over,long calls,int occurrences=1);
    private sealed record Profile(string file,string sha256,string format,Dictionary<string,Row> rows,int rawRows);
    private static decimal Metric(JsonElement e)
    {
        decimal value;
        if(e.ValueKind==JsonValueKind.Number&&e.TryGetDecimal(out value)
            || e.ValueKind==JsonValueKind.String&&decimal.TryParse(e.GetString(),NumberStyles.Float,CultureInfo.InvariantCulture,out value))
        {
            if(value>=0&&value<=1_000_000_000_000m)return value;
        }
        throw new ArgumentException("Profile metric must be finite and nonnegative (maximum 10^12).");
    }
    private static Row ParseRow(JsonElement[] fields)
    {
        if(fields.Length!=6||fields[0].ValueKind!=JsonValueKind.String)throw new ArgumentException("Expected six profile columns.");
        var name=fields[0].GetString()!;
        if(string.IsNullOrWhiteSpace(name)||name.Length>1024)throw new ArgumentException("Invalid profile procedure name.");
        var calls=Metric(fields[5]);
        if(calls!=decimal.Truncate(calls))throw new ArgumentException("Call count must be integral.");
        return new(name,Metric(fields[1]),Metric(fields[2]),Metric(fields[3]),Metric(fields[4]),(long)calls);
    }
    private static bool Header(JsonElement[] fields)=>fields.Length>=6&&Columns.Select((name,i)=>
        fields[i].ValueKind==JsonValueKind.String&&fields[i].GetString()==name).All(x=>x);
    private static JsonElement[] ObjectFields(JsonElement e)
    {
        if(e.ValueKind!=JsonValueKind.Object||Columns.Any(c=>!e.TryGetProperty(c,out _)))
            throw new ArgumentException("Expected a procedure record with name, self, total, real, over, calls.");
        return Columns.Select(e.GetProperty).ToArray();
    }
    private static (string format,IEnumerable<Row> rows) Decode(JsonElement root)
    {
        if(root.ValueKind==JsonValueKind.Object)
        {
            // Accept explicitly named containers only. Never mistake a sendmaps
            // profile or an unrelated JSON object for procedure measurements.
            foreach(var key in new[]{"procs","procedures","data","rows","profile"})
                if(root.TryGetProperty(key,out var nested)&&nested.ValueKind==JsonValueKind.Array)
                {
                    var (format,rows)=Decode(nested);
                    return (key+"/"+format,rows);
                }
            throw new ArgumentException("Unsupported profile object. Expected a procedure record array or headered flat list.");
        }
        if(root.ValueKind!=JsonValueKind.Array)throw new ArgumentException("Expected a JSON profile array.");
        if(root.GetArrayLength()==0)return ("empty",Array.Empty<Row>());
        var first=root[0];
        if(first.ValueKind==JsonValueKind.Object)return ("objects",root.EnumerateArray().Select(e=>ParseRow(ObjectFields(e))));
        if(first.ValueKind==JsonValueKind.Array)
        {
            var header=Header(first.EnumerateArray().ToArray());
            return ("row_arrays",root.EnumerateArray().Skip(header?1:0).Select(e=>ParseRow(e.EnumerateArray().ToArray())));
        }
        if(root.GetArrayLength()<6||!Header(root.EnumerateArray().Take(6).ToArray())||(root.GetArrayLength()-6)%6!=0)
            throw new ArgumentException("Invalid flat profile; expected BYOND's six-column header.");
        return ("flat",root.EnumerateArray().Skip(6).Chunk(6).Select(ParseRow));
    }
    private static async Task<Profile> Load(Workspace workspace,string file,string? expectedHash,CancellationToken token)
    {
        var full=workspace.FileInRoot(file,".json");
        var relative=Path.GetRelativePath(workspace.Root,full);
        var current=workspace.Root;
        foreach(var part in relative.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))
        {
            current=Path.Combine(current,part);
            if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new ArgumentException("Linked profile paths are unsupported.");
        }
        await using var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        if(stream.Length>MaxBytes)throw new ArgumentException("Profile exceeds 32 MiB.");
        using var buffer=new MemoryStream();
        var chunk=new byte[65536];
        int n;
        while((n=await stream.ReadAsync(chunk.AsMemory(),token))>0)
        {
            if(buffer.Length+n>MaxBytes)throw new ArgumentException("Profile exceeds 32 MiB.");
            buffer.Write(chunk,0,n);
        }
        var bytes=buffer.ToArray();
        var hash=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if(expectedHash is not null&&!string.Equals(expectedHash,hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Profile changed; restart pagination.");
        var start=bytes.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf})?3:0;
        using var doc=JsonDocument.Parse(bytes.AsMemory(start),new JsonDocumentOptions{MaxDepth=16});
        var (format,rows)=Decode(doc.RootElement);
        var map=new Dictionary<string,Row>(StringComparer.Ordinal);
        var count=0;
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if(++count>MaxRows)throw new ArgumentException("Profile exceeds 250,000 records.");
            if(map.TryGetValue(row.name,out var previous))
                map[row.name]=new(row.name,previous.self+row.self,previous.total+row.total,previous.real+row.real,
                    previous.over+row.over,checked(previous.calls+row.calls),previous.occurrences+1);
            else map.Add(row.name,row);
        }
        return new(relative.Replace('\\','/'),hash,format,map,count);
    }
    private static object Identity(Profile p)=>new {p.file,p.sha256,p.format,rawRows=p.rawRows,
        uniqueNames=p.rows.Count,duplicateRows=p.rawRows-p.rows.Count};
    private static void ValidateMode(string timeMode)
    {
        if(timeMode!="total")throw new ArgumentException("Only cumulative total-time exports are supported. Do not use PROFILE_AVERAGE.");
    }
    private static decimal? PerCall(decimal seconds,long calls)=>calls==0?null:seconds*1000/calls;
    private static decimal? Rate(decimal? seconds,decimal? duration)=>seconds.HasValue&&duration.HasValue?seconds.Value/duration.Value:null;
    private static double? Percent(decimal? delta,decimal? baseline)
        => delta.HasValue&&baseline.HasValue&&baseline.Value>0?(double)delta.Value/(double)baseline.Value*100:null;
    private static decimal? Score(Row r,string sort)=>sort switch
    {
        "self"=>r.self,"total"=>r.total,"real"=>r.real,"over"=>r.over,"calls"=>r.calls,
        "selfPerCall"=>PerCall(r.self,r.calls),"totalPerCall"=>PerCall(r.total,r.calls),
        _=>throw new ArgumentException("Unknown profile metric.")
    };
    private static void ValidateSort(string sort)
    {
        if(sort is not ("self" or "total" or "real" or "over" or "calls" or "selfPerCall" or "totalPerCall"))
            throw new ArgumentException("Unknown profile metric.");
    }
    private static object Page<T>(T[] all,int offset,int limit)
    {
        var start=Math.Clamp(offset,0,all.Length);
        var items=new List<T>();
        int chars=0;
        foreach(var row in all.Skip(start).Take(Math.Clamp(limit,1,100)))
        {
            chars+=JsonSerializer.Serialize(row).Length;
            if(chars>80_000)break;
            items.Add(row);
        }
        int end=start+items.Count;
        return new {total=all.Length,offset=start,returned=items.Count,nextOffset=end<all.Length&&end>start?(int?)end:null,
            oversizedItem=end==start&&start<all.Length,items};
    }
    internal static async Task<string> Read(Workspace workspace,string file,string sort,string query,int offset,int limit,
        string? expectedSha256,string timeMode,bool resolve,long? expectedRevision,CancellationToken token)
    {
        ValidateMode(timeMode);ValidateSort(sort);
        var p=await Load(workspace,file,expectedSha256,token);
        var selfSum=p.rows.Values.Sum(r=>r.self);
        var all=p.rows.Values.Where(r=>r.name.Contains(query,StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r=>Score(r,sort)).ThenBy(r=>r.name,StringComparer.Ordinal).ToArray();
        var rows=all.Select(r=>new {r.name,selfSeconds=r.self,totalSeconds=r.total,realSeconds=r.real,overSeconds=r.over,
            r.calls,r.occurrences,selfMsPerCall=PerCall(r.self,r.calls),totalMsPerCall=PerCall(r.total,r.calls),
            selfShare=selfSum==0?(decimal?)null:r.self/selfSum}).ToArray();
        JsonElement? semantic=null;
        if(resolve)
        {
            var names=all.Skip(Math.Clamp(offset,0,all.Length)).Take(Math.Clamp(limit,1,16)).Select(r=>r.name).ToArray();
            try
            {
                using var result=JsonDocument.Parse(await workspace.Graph("runtime_procs","",JsonSerializer.Serialize(names),false,0,100,token,expectedRevision:expectedRevision));
                semantic=result.RootElement.Clone();
            }
            catch(Exception ex) when(ex is IOException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {semantic=JsonSerializer.SerializeToElement(new {error=ex.Message});}
        }
        return JsonSerializer.Serialize(new {profile=Identity(p),sort,query,timeMode,summary=new {selfSeconds=selfSum,
            calls=p.rows.Values.Sum(r=>r.calls),procedures=p.rows.Count},procedures=Page(rows,offset,limit),semantic,
            coverage="Cumulative procedure profile; time fields are seconds. Self share uses sum of recorded self times, not wall-clock utilization. Inclusive total/real times overlap and must not be summed as world runtime. Duplicate raw names are aggregated; source resolution is a current-DME candidate only."});
    }
    internal static async Task<string> Coverage(Workspace workspace,string file,string scope,bool descendants,string query,string status,int offset,int limit,
        string? expectedSha256,long? expectedRevision,string timeMode,CancellationToken token)
    {
        ValidateMode(timeMode);
        if(scope.Length>1024||query.Length>1024)throw new ArgumentException("Scope/query too long.");
        var p=await Load(workspace,file,expectedSha256,token);
        var payload=JsonSerializer.Serialize(new {query,status,entries=p.rows.Values.Select(r=>new {r.name,r.calls})});
        if(System.Text.Encoding.UTF8.GetByteCount(payload)>8*1024*1024)throw new ArgumentException("Profile observation payload exceeds 8 MiB.");
        using var answer=JsonDocument.Parse(await workspace.Graph("profile_coverage",scope,payload,descendants,offset,limit,token,expectedRevision:expectedRevision));
        return JsonSerializer.Serialize(new {profile=Identity(p),timeMode,analysis=answer.RootElement,
            sourceIdentityVerified=false,coverage="Observed procedure-group fraction in the selected current source scope, not line or branch coverage. No source-to-DMB identity proof; do not treat notObserved as unexecuted."});
    }
    private static decimal? Duration(decimal? d)
    {
        if(d.HasValue&&(d.Value<0.000001m||d.Value>1_000_000_000_000m))throw new ArgumentException("Capture duration must be between 0.000001 and 10^12 seconds.");
        return d;
    }
    internal static async Task<string> Compare(Workspace workspace,string baseline,string candidate,string sort,string query,int offset,int limit,
        decimal? baselineDurationSeconds,decimal? candidateDurationSeconds,string? expectedBaselineSha256,string? expectedCandidateSha256,
        string timeMode,CancellationToken token)
    {
        ValidateMode(timeMode);ValidateSort(sort);
        var bd=Duration(baselineDurationSeconds);var cd=Duration(candidateDurationSeconds);
        if(bd.HasValue!=cd.HasValue)throw new ArgumentException("Provide both capture durations or neither.");
        var a=await Load(workspace,baseline,expectedBaselineSha256,token);
        var b=await Load(workspace,candidate,expectedCandidateSha256,token);
        var rows=a.rows.Keys.Union(b.rows.Keys,StringComparer.Ordinal).Where(n=>n.Contains(query,StringComparison.OrdinalIgnoreCase))
            .Select(name=>{
                a.rows.TryGetValue(name,out var old);b.rows.TryGetValue(name,out var next);
                decimal? before=old is null?null:Score(old,sort);
                decimal? after=next is null?null:Score(next,sort);
                // Per-call metrics already normalize by invocation count.
                bool normalize=bd.HasValue&&sort is not ("selfPerCall" or "totalPerCall");
                decimal? comparedBefore=normalize?Rate(before,bd):before;
                decimal? comparedAfter=normalize?Rate(after,cd):after;
                decimal? delta=comparedAfter-comparedBefore;
                return new {name,status=old is null?"added":next is null?"removed":"matched",
                    before,after,comparedBefore,comparedAfter,delta,
                    percent=Percent(delta,comparedBefore),
                    baselineCalls=old?.calls,candidateCalls=next?.calls,
                    baselineSelfMsPerCall=old is null?null:PerCall(old.self,old.calls),
                    candidateSelfMsPerCall=next is null?null:PerCall(next.self,next.calls)};
            }).OrderByDescending(r=>r.delta.HasValue).ThenByDescending(r=>r.delta).ThenBy(r=>r.name,StringComparer.Ordinal).ToArray();
        return JsonSerializer.Serialize(new {baseline=Identity(a),candidate=Identity(b),sort,query,timeMode,
            normalization=bd.HasValue&&sort is not ("selfPerCall" or "totalPerCall")?"per_capture_second":"raw_metric",
            baselineDurationSeconds=bd,candidateDurationSeconds=cd,
            summary=new {matched=rows.Count(r=>r.status=="matched"),added=rows.Count(r=>r.status=="added"),removed=rows.Count(r=>r.status=="removed")},
            procedures=Page(rows,offset,limit),
            coverage="Matched by exact raw procedure name. Missing rows are unknown, not zero. Positive delta is increased measured cost or call count, not proof of regression. Compare equivalent workloads and capture intervals; duration normalization is not workload normalization."});
    }
}
