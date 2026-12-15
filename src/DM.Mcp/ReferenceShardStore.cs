using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class ReferenceShardStore(Workspace workspace)
{
    private const int Schema=2, MaxBytes=16*1024*1024, MaxFiles=8;
    private readonly SemaphoreSlim control=new(1,1);
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private sealed record Stored(string id,JsonElement payload,long bytes);
    private static string? Storage()=>Environment.GetEnvironmentVariable("DM_MCP_REFERENCE_CACHE_DIR");
    private (string path,string dme) Location()
    {
        var raw=Storage();
        if(string.IsNullOrWhiteSpace(raw))throw new InvalidOperationException("Set DM_MCP_REFERENCE_CACHE_DIR to an existing directory outside the workspace.");
        var dir=Path.GetFullPath(raw);
        var relative=Path.GetRelativePath(workspace.Root,dir);
        if(!Directory.Exists(dir)||(relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!Path.IsPathRooted(relative)))
            throw new ArgumentException("Reference cache directory must exist and be outside the workspace.");
        for(var item=new DirectoryInfo(dir);item is not null;item=item.Parent)
            if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new ArgumentException("Linked cache directories are unsupported.");
        var dme=Path.GetRelativePath(workspace.Root,workspace.Dme()).Replace('\\','/');
        var key=Path.TrimEndingDirectorySeparator(workspace.Root)+"\n"+dme;
        if(OperatingSystem.IsWindows())key=key.ToLowerInvariant();
        return(Path.Combine(dir,"dm-mcp-references-"+Hash(Encoding.UTF8.GetBytes(key))+".json"),dme);
    }
    private static void RejectLink(string path)
    {
        if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new ArgumentException("Linked cache files are unsupported.");
    }
    private async Task<Stored?> Load(string path,string dme,CancellationToken token)
    {
        if(!File.Exists(path))return null;
        RejectLink(path);
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        if(stream.Length>MaxBytes)throw new InvalidOperationException("Reference bundle exceeds size limit.");
        using var buffer=new MemoryStream();var chunk=new byte[65536];int n;
        while((n=await stream.ReadAsync(chunk.AsMemory(),token))>0)
        {
            if(buffer.Length+n>MaxBytes)throw new InvalidOperationException("Reference bundle exceeds size limit.");
            buffer.Write(chunk,0,n);
        }
        using var doc=JsonDocument.Parse(buffer.ToArray());
        var envelope=doc.RootElement;
        var payload=envelope.GetProperty("payload");
        var id=envelope.GetProperty("sha256").GetString();
        if(id!=Hash(JsonSerializer.SerializeToUtf8Bytes(payload))||
            payload.GetProperty("schema").GetInt32() is not (1 or Schema)||
            !Paths.Equals(payload.GetProperty("root").GetString(),Path.TrimEndingDirectorySeparator(workspace.Root))||
            !Paths.Equals(payload.GetProperty("dme").GetString(),dme)||
            payload.GetProperty("shards").GetArrayLength()>MaxFiles)
            throw new InvalidOperationException("Reference bundle checksum, schema or workspace mismatch.");
        return new(id!,payload.Clone(),buffer.Length);
    }
    private static object Identity(Stored stored)=>new {
        id=stored.id,bytes=stored.bytes,
        fingerprint=stored.payload.GetProperty("fingerprint").GetString(),
        createdUtc=stored.payload.GetProperty("createdUtc").GetString(),
        allObservedFilesHashed=stored.payload.GetProperty("allObservedFilesHashed").GetBoolean(),
        schema=stored.payload.GetProperty("schema").GetInt32(),
        hasDependencyManifest=stored.payload.TryGetProperty("manifest",out _),
        shards=stored.payload.GetProperty("shards").EnumerateArray().Select(s=>new {
            file=s.GetProperty("file").GetString(),uses=s.GetProperty("uses").GetArrayLength(),
            candidateCounts=s.GetProperty("counts").GetArrayLength()
        }).ToArray(),
        semanticReuseAllowed=false
    };
    internal async Task<string> Info(CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(Storage()))return JsonSerializer.Serialize(new {enabled=false,semanticReuseAllowed=false});
        await control.WaitAsync(token);
        try{
            var (path,dme)=Location();var stored=await Load(path,dme,token);
            return JsonSerializer.Serialize(new {enabled=true,exists=stored is not null,bundle=stored is null?null:Identity(stored),semanticReuseAllowed=false});
        }
        finally{control.Release();}
    }
    private string[] SelectFiles(string[] files)
    {
        if(files is null||files.Length==0||files.Length>MaxFiles)throw new ArgumentException("Select one to eight DM files.");
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Reference cache requires native navigation.");
        var selected=files.Select(f=>workspace.FileInRoot(f,".dm")).Distinct(Paths).OrderBy(f=>f,StringComparer.Ordinal).ToArray();
        foreach(var file in selected)
            for(FileSystemInfo? item=new FileInfo(file);item is not null;item=item is FileInfo fi?fi.Directory:((DirectoryInfo)item).Parent)
                if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new ArgumentException("Linked capture inputs are unsupported.");
        return selected;
    }
    // Historical dependency candidates only. A negative edge test never
    // proves that a DM declaration or macro cannot affect another file.
    internal async Task<string> PlanInvalidation(string expectedBundleId,string? expectedSourceFingerprint,int offset,int limit,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(expectedBundleId))throw new ArgumentException("Supply the saved bundle ID.");
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();
            var stored=await Load(path,dme,token)??throw new InvalidOperationException("No saved reference bundle.");
            if(stored.id!=expectedBundleId)throw new InvalidOperationException("Bundle differs; inspect its current ID.");
            if(!stored.payload.TryGetProperty("manifest",out var manifest))
                return JsonSerializer.Serialize(new {status="manifest_missing",bundleId=stored.id,semanticReuseAllowed=false,
                    coverage="Version 1 bundles require recapture for file-level invalidation planning."});
            var now=await workspace.Snapshots.ObserveManifest(token);
            if(expectedSourceFingerprint is not null&&expectedSourceFingerprint!=now.fingerprint)
                return JsonSerializer.Serialize(new {status="source_fingerprint_mismatch",bundleId=stored.id,
                    sourceFingerprint=now.fingerprint,revision=now.revision,semanticReuseAllowed=false});
            var entries=manifest.GetProperty("files").Deserialize<SourceSnapshots.Entry[]>()??throw new InvalidOperationException("Missing manifest files.");
            var includes=manifest.GetProperty("includes").Deserialize<SourceSnapshots.Edge[]>()??throw new InvalidOperationException("Missing include edges.");
            var macros=manifest.GetProperty("macroUses").Deserialize<SourceSnapshots.Edge[]>()??throw new InvalidOperationException("Missing macro edges.");
            if(entries.Length>50_000||includes.Length>100_000||macros.Length>100_000||
                Hash(JsonSerializer.SerializeToUtf8Bytes(entries))!=stored.payload.GetProperty("sourceFingerprint").GetString())
                throw new InvalidOperationException("Dependency manifest exceeds bounds or differs from source fingerprint.");
            var old=entries.ToDictionary(e=>e.file,Paths);var current=now.files.ToDictionary(e=>e.file,Paths);
            var changed=old.Keys.Union(current.Keys,Paths).Where(file=>!old.TryGetValue(file,out var a)||
                !current.TryGetValue(file,out var b)||a.sha256!=b.sha256).ToHashSet(Paths);
            var reverse=includes.GroupBy(e=>e.to,Paths).ToDictionary(g=>g.Key,g=>g.Select(e=>e.from).Distinct(Paths).ToArray(),Paths);
            var macroForward=macros.GroupBy(e=>e.from,Paths).ToDictionary(g=>g.Key,g=>g.Select(e=>e.to).Distinct(Paths).ToArray(),Paths);
            var reached=new Dictionary<string,int>(Paths);var seen=new HashSet<string>(changed,Paths);
            var pending=new Queue<(string file,int distance)>(changed.Select(f=>(f,0)));
            int work=0;bool capped=false;
            while(pending.TryDequeue(out var item)&&!capped)
            {
                foreach(var next in reverse.GetValueOrDefault(item.file,Array.Empty<string>()).Concat(
                    macroForward.GetValueOrDefault(item.file,Array.Empty<string>())))
                {
                    if(++work>200_000||seen.Count>=100_000){capped=true;break;}
                    if(seen.Add(next)){reached[next]=item.distance+1;pending.Enqueue((next,item.distance+1));}
                }
            }
            bool analyzerChanged=now.analyzerSha256!=stored.payload.GetProperty("analyzerSha256").GetString();
            bool coverageLimited=!stored.payload.GetProperty("allObservedFilesHashed").GetBoolean()||
                manifest.GetProperty("externalEdges").GetInt32()!=0||manifest.GetProperty("unknownMacroLocations").GetInt32()!=0||
                manifest.GetProperty("skippedLinks").GetInt32()!=0||now.skippedLinks!=0||capped;
            var rows=stored.payload.GetProperty("shards").EnumerateArray().Select(shard=>{
                var file=shard.GetProperty("file").GetString()!;
                old.TryGetValue(file,out var previous);current.TryGetValue(file,out var next);
                var reasons=new List<string>();
                if(!current.ContainsKey(file))reasons.Add("source_missing");
                else if(changed.Contains(file))reasons.Add("source_changed");
                if(reached.ContainsKey(file))reasons.Add("historical_dependency_changed");
                if(analyzerChanged)reasons.Add("analyzer_changed");
                if(coverageLimited)reasons.Add("coverage_incomplete");
                // Even with no historical path, changes elsewhere can add
                // declarations, override inherited members or alter macros.
                if(changed.Count>0&&reasons.Count==0)reasons.Add("unmodeled_semantic_dependencies");
                var status=reasons.Count==0?"unchanged_candidate":
                    reasons.Any(r=>r is "source_missing" or "source_changed" or "historical_dependency_changed" or "analyzer_changed")?
                    "rebuild_required":"revalidation_required";
                return new {file,status,reasons,previousSha256=previous?.sha256,currentSha256=next?.sha256,
                    historicalDistance=reached.TryGetValue(file,out var distance)?(int?)distance:null,semanticReuseAllowed=false};
            }).ToArray();
            var changes=changed.OrderBy(f=>f,StringComparer.Ordinal).Select(file=>new {
                file,status=!old.ContainsKey(file)?"added":!current.ContainsKey(file)?"removed":"modified",
                previousSha256=old.GetValueOrDefault(file)?.sha256,currentSha256=current.GetValueOrDefault(file)?.sha256
            }).ToArray();
            int start=Math.Clamp(offset,0,changes.Length);var page=new List<object>();int chars=0;
            foreach(var row in changes.Skip(start).Take(Math.Clamp(limit,1,100)))
            {
                chars+=JsonSerializer.Serialize(row).Length;if(chars>80_000)break;page.Add(row);
            }
            var end=start+page.Count;
            if(workspace.CurrentRevision!=now.revision)throw new InvalidOperationException("Workspace changed during invalidation planning.");
            return JsonSerializer.Serialize(new {status="planned",bundleId=stored.id,revision=now.revision,
                sourceFingerprint=now.fingerprint,analyzerChanged,coverageLimited,traversalTruncated=capped,
                changedFiles=new {total=changes.Length,offset=start,returned=page.Count,
                    nextOffset=end<changes.Length&&end>start?(int?)end:null,oversizedItem=end==start&&start<changes.Length,items=page},
                shards=rows,summary=new {rebuildRequired=rows.Count(r=>r.status=="rebuild_required"),
                    revalidationRequired=rows.Count(r=>r.status=="revalidation_required"),
                    unchangedCandidates=rows.Count(r=>r.status=="unchanged_candidate")},
                semanticReuseAllowed=false,
                coverage="Historical include reverse edges and macro definition-to-use edges, combined transitively; no fresh parse. Unmodeled inheritance, new declarations, inactive branches, configuration and external inputs can change resolution anywhere. Candidates are not safe-to-reuse proofs. No disk writes or index mutation."});
        }
        finally{control.Release();}
    }
    internal async Task<string> ValidateAndWarm(string expectedBundleId,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(expectedBundleId))throw new ArgumentException("Supply the saved bundle ID.");
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();
            var stored=await Load(path,dme,token)??throw new InvalidOperationException("No saved reference bundle.");
            if(stored.id!=expectedBundleId)throw new InvalidOperationException("Bundle differs; inspect its current ID.");
            var expected=stored.payload.GetProperty("shards");
            var selected=SelectFiles(expected.EnumerateArray().Select(s=>s.GetProperty("file").GetString()!).ToArray());
            if(selected.Length!=expected.GetArrayLength())throw new InvalidOperationException("Duplicate saved shard paths.");
            if(!stored.payload.GetProperty("allObservedFilesHashed").GetBoolean())
                return JsonSerializer.Serialize(new {status="incomplete_saved_inputs",bundleId=stored.id,workerAdopted=false,semanticReuseAllowed=false});
            using var observation=JsonDocument.Parse(await workspace.Snapshots.SemanticFingerprint(
                stored.payload.GetProperty("fingerprint").GetString(),0,1,token,selected,expected));
            var observed=observation.RootElement;
            if(observed.TryGetProperty("error",out var error))
                return JsonSerializer.Serialize(new {status="fingerprint_mismatch",bundleId=stored.id,
                    fingerprint=observed.GetProperty("fingerprint").GetString(),revision=observed.GetProperty("revision").GetInt64(),
                    workerAdopted=false,semanticReuseAllowed=false,error=error.GetString()});
            var adopted=observed.GetProperty("canAdoptVerifiedWorker").GetBoolean();
            var rowsMatch=observed.GetProperty("bundleRowsMatch").GetBoolean();
            return JsonSerializer.Serialize(new {status=adopted?"verified_and_warmed":!rowsMatch?"shard_mismatch":"coverage_or_residency_limit",
                bundleId=stored.id,fingerprint=observed.GetProperty("fingerprint").GetString(),
                revision=observed.GetProperty("revision").GetInt64(),rowsMatch,
                retainedShards=observed.GetProperty("retainedShards").GetInt32(),workerAdopted=adopted,
                semanticReuseAllowed=false,persistedRowsImported=false,
                coverage="Full fresh parse and exact comparison of all exported shard rows. Only the newly built worker is adopted; stored rows are never installed. No acceleration of cold parsing or shard reconstruction."});
        }
        finally{control.Release();}
    }
    internal async Task<string> Capture(string[] files,string? expectedBundleId,CancellationToken token)
    {
        if(files is null||files.Length==0||files.Length>MaxFiles)throw new ArgumentException("Select one to eight DM files.");
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Reference cache requires native navigation.");
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();
            var previous=await Load(path,dme,token);
            if(previous?.id!=expectedBundleId)throw new InvalidOperationException("Bundle differs; supply its exact ID for replacement.");
            var selected=SelectFiles(files);
            using var observation=JsonDocument.Parse(await workspace.Snapshots.SemanticFingerprint(null,0,1,token,selected));
            var observed=observation.RootElement;
            var revision=observed.GetProperty("revision").GetInt64();
            if(workspace.CurrentRevision!=revision)throw new InvalidOperationException("Workspace changed during capture.");
            var payload=JsonSerializer.SerializeToElement(new {
                schema=Schema,root=Path.TrimEndingDirectorySeparator(workspace.Root),dme,createdUtc=DateTimeOffset.UtcNow,
                fingerprint=observed.GetProperty("fingerprint").GetString(),
                analyzerSha256=observed.GetProperty("analyzerSha256").GetString(),
                sourceFingerprint=observed.GetProperty("sourceFingerprint").GetString(),
                dependencyFingerprint=observed.GetProperty("dependencyFingerprint").GetString(),
                allObservedFilesHashed=observed.GetProperty("allObservedFilesHashed").GetBoolean(),
                externalObservedFiles=observed.GetProperty("externalObservedFiles").GetInt32(),
                untrackedObservedFiles=observed.GetProperty("untrackedObservedFiles").GetInt32(),
                unresolvedObservedFiles=observed.GetProperty("unresolvedObservedFiles").GetInt32(),
                shards=observed.GetProperty("capturedShards"),
                manifest=observed.GetProperty("captureManifest"),semanticReuseAllowed=false});
            var id=Hash(JsonSerializer.SerializeToUtf8Bytes(payload));
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {sha256=id,payload});
            if(bytes.Length>MaxBytes)throw new InvalidOperationException("Reference bundle exceeds 16 MiB.");
            var lockPath=path+".lock";
            RejectLink(lockPath);
            await using var handle=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if((await Load(path,dme,token))?.id!=previous?.id)throw new InvalidOperationException("Bundle changed during capture.");
            var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                {
                    await output.WriteAsync(bytes.AsMemory(),token);
                    await output.FlushAsync(token);output.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                if(workspace.CurrentRevision!=revision)throw new InvalidOperationException("Workspace changed before cache save.");
                File.Move(temp,path,true);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
            return JsonSerializer.Serialize(new {bundle=Identity(new(id,payload,bytes.Length)),revision,semanticReuseAllowed=false});
        }
        finally{control.Release();}
    }
}
