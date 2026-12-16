using System.Text.Json;

// Diagnostic-only snapshot projection. Never used to authorize semantic reuse.
internal static class MacroCandidateSnapshot
{
    internal sealed record Definition(string name,string file);
    internal sealed record Use(string name,string file,int sites);
    internal sealed record Edge(string from,string to);
    internal sealed record Evidence(int version,bool scanLimited,Definition[] definitions,Use[] uses,Edge[] edges);
    internal sealed record FileImpact(string file,long candidateUseAnnotations,string[] witness);
    internal sealed record Impact(int rootMacroNames,int candidateDependentNames,int examinedEdges,bool walkLimited,
        bool depthBoundary,bool scanLimited,FileImpact[] files);
    private const int MaxRows=100_000,MaxNames=2_000,MaxWalkEdges=20_000,MaxDepth=16;
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private static bool ValidName(string? name)=>name is {Length:>0 and <=512}&&
        name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_');

    internal static Evidence Capture(SnapshotExport data,string root,SourceSnapshots.Entry[] inventory,CancellationToken token)
    {
        if(!data.TryGetProperty("replacementCandidates",out var candidate))throw new InvalidOperationException("Native worker did not export the required macro candidate projection.");
        if(candidate.GetProperty("version").GetInt32()!=1||candidate.GetProperty("complete").GetBoolean())
            throw new InvalidOperationException("Invalid macro candidate projection.");
        bool limited=candidate.GetProperty("scanLimited").GetBoolean();
        var tracked=inventory.ToDictionary(e=>e.file,Paths);
        string? Local(JsonElement value)
        {
            var path=value.GetString();
            if(path is null||!Path.IsPathFullyQualified(path))return null;
            var relative=Path.GetRelativePath(root,path).Replace('\\','/');
            return tracked.GetValueOrDefault(relative)?.file;
        }
        JsonElement Rows(string key)
        {
            var rows=candidate.GetProperty(key);
            if(rows.GetArrayLength()>MaxRows)throw new InvalidOperationException("Macro candidate row limit exceeded.");
            return rows;
        }
        var defs=new HashSet<Definition>();var uses=new HashSet<Use>();var edges=new HashSet<Edge>();
        foreach(var row in Rows("definitions").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if(row.GetArrayLength()!=2)throw new InvalidOperationException("Invalid macro definition row.");
            var name=row[0].GetString();var file=Local(row[1]);
            if(!ValidName(name)||file is null){limited=true;continue;}
            defs.Add(new(name!,file));
        }
        foreach(var row in Rows("uses").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if(row.GetArrayLength()!=3)throw new InvalidOperationException("Invalid macro use row.");
            var name=row[0].GetString();var file=Local(row[1]);var sites=row[2].GetInt32();
            if(sites is <1 or >100_000)throw new InvalidOperationException("Invalid macro use count.");
            if(!ValidName(name)||file is null){limited=true;continue;}
            uses.Add(new(name!,file,sites));
        }
        foreach(var row in Rows("edges").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if(row.GetArrayLength()!=2)throw new InvalidOperationException("Invalid macro edge row.");
            var from=row[0].GetString();var to=row[1].GetString();
            if(!ValidName(from)||!ValidName(to)){limited=true;continue;}
            edges.Add(new(from!,to!));
        }
        var evidence=new Evidence(1,limited,
            defs.OrderBy(v=>v.name,StringComparer.Ordinal).ThenBy(v=>v.file,StringComparer.Ordinal).ToArray(),
            uses.OrderBy(v=>v.name,StringComparer.Ordinal).ThenBy(v=>v.file,StringComparer.Ordinal).ToArray(),
            edges.OrderBy(v=>v.from,StringComparer.Ordinal).ThenBy(v=>v.to,StringComparer.Ordinal).ToArray());
        if(!Valid(evidence,inventory))throw new InvalidOperationException("Invalid macro candidate projection.");
        return evidence;
    }
    internal static bool Valid(Evidence value,SourceSnapshots.Entry[] inventory)
    {
        if(value.version!=1||value.definitions is null||value.uses is null||value.edges is null||
            value.definitions.Length>MaxRows||value.uses.Length>MaxRows||value.edges.Length>MaxRows)return false;
        var files=inventory.Select(e=>e.file).ToHashSet(StringComparer.Ordinal);
        return value.definitions.All(d=>d is not null&&ValidName(d.name)&&d.file is not null&&files.Contains(d.file))&&
            value.uses.All(u=>u is not null&&ValidName(u.name)&&u.file is not null&&files.Contains(u.file)&&u.sites is >0 and <=100_000)&&
            value.edges.All(e=>e is not null&&ValidName(e.from)&&ValidName(e.to))&&
            value.definitions.Distinct().Count()==value.definitions.Length&&
            value.uses.Select(u=>(u.name,u.file)).Distinct().Count()==value.uses.Length&&
            value.edges.Distinct().Count()==value.edges.Length;
    }
    internal sealed record MembershipChange(string name,string file,string status);
    internal sealed record EdgeChange(string from,string to,string status);
    internal sealed record UseChange(string name,string file,int beforeSites,int afterSites);
    internal sealed record Delta(MembershipChange[] definitions,EdgeChange[] edges,UseChange[] uses,bool scanLimited);

    // Compare observed projections, never infer that absent rows prove
    // absence of dependencies. A limited projection can omit real edges.
    internal static Delta Difference(Evidence before,Evidence after,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var oldDefinitions=before.definitions.ToHashSet();
        var newDefinitions=after.definitions.ToHashSet();
        var definitions=oldDefinitions.Except(newDefinitions).Select(d=>new MembershipChange(d.name,d.file,"removed_from_projection"))
            .Concat(newDefinitions.Except(oldDefinitions).Select(d=>new MembershipChange(d.name,d.file,"added_to_projection")))
            .OrderBy(d=>d.name,StringComparer.Ordinal).ThenBy(d=>d.file,StringComparer.Ordinal).ThenBy(d=>d.status,StringComparer.Ordinal).ToArray();
        token.ThrowIfCancellationRequested();
        var oldEdges=before.edges.ToHashSet();
        var newEdges=after.edges.ToHashSet();
        var edges=oldEdges.Except(newEdges).Select(e=>new EdgeChange(e.from,e.to,"removed_from_projection"))
            .Concat(newEdges.Except(oldEdges).Select(e=>new EdgeChange(e.from,e.to,"added_to_projection")))
            .OrderBy(e=>e.from,StringComparer.Ordinal).ThenBy(e=>e.to,StringComparer.Ordinal).ThenBy(e=>e.status,StringComparer.Ordinal).ToArray();
        token.ThrowIfCancellationRequested();
        var oldUses=before.uses.ToDictionary(u=>(u.name,u.file),u=>u.sites);
        var newUses=after.uses.ToDictionary(u=>(u.name,u.file),u=>u.sites);
        var uses=new List<UseChange>();
        foreach(var key in oldUses.Keys.Union(newUses.Keys))
        {
            token.ThrowIfCancellationRequested();
            var oldCount=oldUses.GetValueOrDefault(key);
            var newCount=newUses.GetValueOrDefault(key);
            if(oldCount!=newCount)uses.Add(new(key.name,key.file,oldCount,newCount));
        }
        return new(definitions,edges,uses.OrderBy(u=>u.name,StringComparer.Ordinal).ThenBy(u=>u.file,StringComparer.Ordinal).ToArray(),
            before.scanLimited||after.scanLimited);
    }

    internal static Impact Compare(Evidence value,HashSet<string> changed,CancellationToken token)
    {
        var seeds=value.definitions.Where(d=>changed.Contains(d.file)).Select(d=>d.name)
            .Distinct(StringComparer.Ordinal).OrderBy(n=>n,StringComparer.Ordinal).ToArray();
        bool limited=seeds.Length>MaxNames;
        var selected=seeds.Take(MaxNames).ToArray();
        var seen=selected.ToHashSet(StringComparer.Ordinal);
        var allSeeds=seeds.ToHashSet(StringComparer.Ordinal);
        var reverse=value.edges.GroupBy(e=>e.to,StringComparer.Ordinal).ToDictionary(g=>g.Key,
            g=>g.Select(e=>e.from).OrderBy(n=>n,StringComparer.Ordinal).ToArray(),StringComparer.Ordinal);
        var queue=new Queue<string[]>(selected.Select(n=>new[]{n}));
        var reached=new Dictionary<string,string[]>(StringComparer.Ordinal);
        int examined=0;bool depthBoundary=false;bool walkLimited=false;
        while(queue.TryDequeue(out var witness)&&!walkLimited)
        {
            token.ThrowIfCancellationRequested();
            if(!reverse.TryGetValue(witness[^1],out var next))continue;
            foreach(var name in next)
            {
                if(examined>=MaxWalkEdges){walkLimited=true;break;}
                examined++;
                if(seen.Contains(name)||allSeeds.Contains(name))continue;
                if(witness.Length>MaxDepth){depthBoundary=true;continue;}
                if(seen.Count>=MaxNames){walkLimited=true;break;}
                seen.Add(name);
                string[] path=[..witness,name];
                reached.Add(name,path);queue.Enqueue(path);
            }
        }
        var files=new Dictionary<string,FileImpact>(Paths);
        foreach(var use in value.uses)
        {
            token.ThrowIfCancellationRequested();
            if(!reached.TryGetValue(use.name,out var witness))continue;
            if(files.TryGetValue(use.file,out var previous))
            {
                var best=witness.Length<previous.witness.Length||
                    (witness.Length==previous.witness.Length&&StringComparer.Ordinal.Compare(string.Join("\n",witness),string.Join("\n",previous.witness))<0)
                    ?witness:previous.witness;
                files[use.file]=previous with {candidateUseAnnotations=previous.candidateUseAnnotations+use.sites,witness=best};
            }
            else if(files.Count<MaxNames)files.Add(use.file,new(use.file,use.sites,witness));
            else limited=true;
        }
        return new(seeds.Length,reached.Count,examined,walkLimited,depthBoundary,value.scanLimited||limited,
            files.Values.OrderBy(v=>v.file,StringComparer.Ordinal).ToArray());
    }
}
