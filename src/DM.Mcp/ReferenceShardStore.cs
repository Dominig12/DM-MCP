using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class ReferenceShardStore(Workspace workspace)
{
    private const int Schema=4, MaxBytes=16*1024*1024, MaxFiles=8;
    private const long DirectoryQuota=256L*1024*1024;
    private const string BundlePrefix="dm-mcp-references-";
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
        return(Path.Combine(dir,BundlePrefix+Hash(Encoding.UTF8.GetBytes(key))+".json"),dme);
    }
    private static void RejectLink(string path)
    {
        var file=new FileInfo(path);
        if(file.LinkTarget is not null||file.Exists&&(file.Attributes&FileAttributes.ReparsePoint)!=0)
            throw new ArgumentException("Linked cache files are unsupported.");
    }
    private async Task<Stored?> Load(string path,string dme,CancellationToken token)
    {
        RejectLink(path);
        if(!File.Exists(path))return null;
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
            payload.GetProperty("schema").GetInt32()!=Schema||
            !Paths.Equals(payload.GetProperty("root").GetString(),Path.TrimEndingDirectorySeparator(workspace.Root))||
            !Paths.Equals(payload.GetProperty("dme").GetString(),dme)||
            payload.GetProperty("shards").GetArrayLength()>MaxFiles)
            throw new InvalidOperationException("Reference bundle checksum, schema or workspace mismatch.");
        return new(id!,payload.Clone(),buffer.Length);
    }
    // Called with both the workspace bundle lock and the directory quota lock.
    // Only abandoned staging files for this bundle are eligible for removal.
    private static void CheckQuota(string path,int nextBytes,CancellationToken token)
    {
        var directory=Path.GetDirectoryName(path)!;
        var bundleName=Path.GetFileName(path);
        var staleBefore=DateTime.UtcNow.AddDays(-1);
        long bytes=nextBytes;
        int examined=0;
        foreach(var file in new DirectoryInfo(directory).EnumerateFiles(BundlePrefix+"*"))
        {
            token.ThrowIfCancellationRequested();
            if(++examined>4096)throw new InvalidOperationException("Reference cache directory exceeds file limit.");
            if(file.LinkTarget is not null||(file.Attributes&FileAttributes.ReparsePoint)!=0)continue;
            var name=file.Name;
            if(name.Length==bundleName.Length+37&&name.StartsWith(bundleName+".",StringComparison.Ordinal)&&name.EndsWith(".tmp",StringComparison.Ordinal)&&
                Guid.TryParseExact(name.AsSpan(bundleName.Length+1,name.Length-bundleName.Length-5),"N",out _)&&
                file.LastWriteTimeUtc<staleBefore)
            {
                file.Delete();
                continue;
            }
            if(Paths.Equals(name,bundleName))continue;
            if(name.EndsWith(".json",StringComparison.Ordinal)||name.EndsWith(".tmp",StringComparison.Ordinal))
            {
                bytes+=file.Length;
                if(bytes>DirectoryQuota)throw new InvalidOperationException("Reference cache directory exceeds 256 MiB quota.");
            }
        }
    }
    private static object Identity(Stored stored)=>new {
        id=stored.id,bytes=stored.bytes,
        fingerprint=stored.payload.GetProperty("fingerprint").GetString(),
        createdUtc=stored.payload.GetProperty("createdUtc").GetString(),
        allObservedFilesHashed=stored.payload.GetProperty("allObservedFilesHashed").GetBoolean(),
        schema=stored.payload.GetProperty("schema").GetInt32(),
        hasDependencyManifest=true,
        macroCandidateFingerprint=stored.payload.GetProperty("manifest").GetProperty("macroCandidateFingerprint").GetString(),
        semanticDependencyFingerprint=stored.payload.GetProperty("manifest").GetProperty("semanticDependencyFingerprint").GetString(),
        hasEditFingerprints=stored.payload.GetProperty("manifest").GetProperty("edit").ValueKind==JsonValueKind.Object,
        referenceEnvironmentFingerprint=stored.payload.TryGetProperty("referenceEnvironmentFingerprint",out var referenceFingerprint)?
            referenceFingerprint.GetString():null,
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
    private string[] SelectFiles(string[] files,bool allowMissing=false)
    {
        if(files is null||files.Length==0||files.Length>MaxFiles)throw new ArgumentException("Select one to eight DM files.");
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Reference cache requires native navigation.");
        var selected=files.Select(f=>workspace.FileInRoot(f,".dm",requireExisting:!allowMissing)).Distinct(Paths).OrderBy(f=>f,StringComparer.Ordinal).ToArray();
        foreach(var file in selected)
            for(FileSystemInfo? item=new FileInfo(file);item is not null;item=item is FileInfo fi?fi.Directory:((DirectoryInfo)item).Parent)
                if(item.LinkTarget is not null||item.Exists&&(item.Attributes&FileAttributes.ReparsePoint)!=0)
                    throw new ArgumentException("Linked capture inputs are unsupported.");
        return selected;
    }
    internal async Task<string> PlanInvalidation(string expectedBundleId,string? expectedSourceFingerprint,int offset,int limit,
        string? dependencyFile,string? dependencySymbolId,string dependencyDirection,int dependencyOffset,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(expectedBundleId))throw new ArgumentException("Supply the saved bundle ID.");
        if(dependencyFile is not null&&dependencySymbolId is not null)
            throw new ArgumentException("Select either a historical dependency file or a SymbolId.");
        if(dependencyFile is not null)
        {
            dependencyFile=dependencyFile.Replace('\\','/');
            if(dependencyFile.Length>4096||Path.IsPathRooted(dependencyFile)||
                dependencyFile.Split('/').Any(part=>part is "" or "." or ".."))
                throw new ArgumentException("Use a workspace-relative dependency file from the saved baseline.");
        }
        if(dependencySymbolId is {Length:0 or >16384}||dependencyDirection is not ("providers" or "dependents"))
            throw new ArgumentException("Invalid dependency SymbolId or direction.");
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();
            var stored=await Load(path,dme,token)??throw new InvalidOperationException("No saved reference bundle.");
            if(stored.id!=expectedBundleId)throw new InvalidOperationException("Bundle differs; inspect its current ID.");
            var manifest=stored.payload.GetProperty("manifest");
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
            var semantic=SemanticDependencyIndex.Read(manifest.GetProperty("semantic"),
                manifest.GetProperty("semanticDependencyFingerprint").GetString(),old,token);
            var macroCandidates=manifest.GetProperty("macroCandidates").Deserialize<MacroCandidateSnapshot.Evidence>()
                ??throw new InvalidOperationException("Missing macro candidate evidence.");
            if(!MacroCandidateSnapshot.Valid(macroCandidates,entries)||
                SemanticDependencyIndex.Fingerprint(macroCandidates)!=manifest.GetProperty("macroCandidateFingerprint").GetString())
                throw new InvalidOperationException("Macro candidate evidence fingerprint or projection mismatch.");
            var candidateImpact=MacroCandidateSnapshot.Compare(macroCandidates,changed,token);
            var candidateFiles=candidateImpact.files.ToDictionary(file=>file.file,Paths);
            var index=new SemanticDependencyIndex(includes,macros,semantic,token);
            var (reached,capped)=index.Trace(changed,token);
            var dependencyKey=dependencyFile??dependencySymbolId;
            var dependencyPage=dependencyKey is null?null:DependencyPage(
                index.Lookup(dependencyKey,dependencySymbolId is not null,dependencyDirection=="dependents"),dependencyOffset,limit);
            bool analyzerChanged=now.analyzerSha256!=stored.payload.GetProperty("analyzerSha256").GetString();
            bool coverageLimited=!stored.payload.GetProperty("allObservedFilesHashed").GetBoolean()||
                manifest.GetProperty("externalEdges").GetInt32()!=0||manifest.GetProperty("unknownMacroLocations").GetInt32()!=0||
                manifest.GetProperty("skippedLinks").GetInt32()!=0||now.skippedLinks!=0||capped||
                semantic is {truncated:true}||semantic is {excludedEdges:>0};
            bool addedSources=changed.Any(file=>!old.ContainsKey(file));
            var rows=stored.payload.GetProperty("shards").EnumerateArray().Select(shard=>{
                var file=shard.GetProperty("file").GetString()!;
                old.TryGetValue(file,out var previous);current.TryGetValue(file,out var next);
                var reasons=new List<string>();
                if(!current.ContainsKey(file))reasons.Add("source_missing");
                else if(changed.Contains(file))reasons.Add("source_changed");
                var impact=reached.GetValueOrDefault(file);
                if(impact is not null)reasons.Add("historical_dependency_changed");
                var candidate=candidateFiles.GetValueOrDefault(file);
                if(candidate is not null)reasons.Add("historical_macro_candidate_changed");
                if(analyzerChanged)reasons.Add("analyzer_changed");
                if(coverageLimited)reasons.Add("coverage_incomplete");
                if(changed.Count>0&&impact is null&&!changed.Contains(file))
                {
                    if(addedSources)reasons.Add("new_source_may_change_resolution");
                    reasons.Add("unmodeled_semantic_dependencies");
                }
                var status=reasons.Count==0?"unchanged_candidate":
                    reasons.Any(r=>r is "source_missing" or "source_changed" or "historical_dependency_changed" or "analyzer_changed")?
                    "rebuild_required":"revalidation_required";
                return new {file,status,reasons,previousSha256=previous?.sha256,currentSha256=next?.sha256,
                    historicalDistance=impact?.distance,historicalWitness=impact,macroCandidateWitness=candidate,semanticReuseAllowed=false};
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
                semanticDependencies=new {semantic.version,edges=semantic.edges.Length,
                    semantic.truncated,semantic.excludedEdges,semantic.unresolvedCalls},
                macroCandidateImpact=new {candidateImpact.rootMacroNames,candidateImpact.candidateDependentNames,
                    candidateImpact.examinedEdges,candidateImpact.walkLimited,candidateImpact.depthBoundary,candidateImpact.scanLimited,
                    affectedFiles=candidateImpact.files.Length,complete=false,semanticReuseAllowed=false},
                dependencyDirection=dependencyKey is null?null:dependencyDirection,dependencyEdges=dependencyPage,
                nextSemanticAction=changed.Count>0||coverageLimited||analyzerChanged?"full_reparse":"fresh_validation",
                changedFiles=new {total=changes.Length,offset=start,returned=page.Count,
                    nextOffset=end<changes.Length&&end>start?(int?)end:null,oversizedItem=end==start&&start<changes.Length,items=page},
                shards=rows,summary=new {rebuildRequired=rows.Count(r=>r.status=="rebuild_required"),
                    revalidationRequired=rows.Count(r=>r.status=="revalidation_required"),
                    unchangedCandidates=rows.Count(r=>r.status=="unchanged_candidate")},
                semanticReuseAllowed=false,
                coverage="Historical dependency evidence from the saved baseline. Macro candidate witnesses require revalidation, not automatic reuse or proof of a changed binding. The traversal includes only recorded edges. New declarations, dynamic dispatch, configuration and untracked inputs may change resolution beyond those edges."});
        }
        finally{control.Release();}
    }
    private static object DependencyPage(IReadOnlyList<SemanticDependencyIndex.Edge> edges,int offset,int limit)
    {
        int start=Math.Clamp(offset,0,edges.Count),bytes=0;
        var page=new List<SemanticDependencyIndex.Edge>();
        foreach(var edge in edges.Skip(start).Take(Math.Clamp(limit,1,100)))
        {
            bytes+=JsonSerializer.SerializeToUtf8Bytes(edge).Length;
            if(bytes>80_000)break;
            page.Add(edge);
        }
        int end=start+page.Count;
        return new {total=edges.Count,offset=start,returned=page.Count,items=page,
            nextOffset=end>start&&end<edges.Count?(int?)end:null,oversizedItem=end==start&&start<edges.Count};
    }
    internal async Task<string> ValidateAndWarm(string expectedBundleId,bool restore,bool selective,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(expectedBundleId))throw new ArgumentException("Supply the saved bundle ID.");
        if(selective&&!restore)throw new ArgumentException("Selective restoration requires restore=true.");
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();
            var stored=await Load(path,dme,token)??throw new InvalidOperationException("No saved reference bundle.");
            if(stored.id!=expectedBundleId)throw new InvalidOperationException("Bundle differs; inspect its current ID.");
            var expected=stored.payload.GetProperty("shards");
            SemanticEditFingerprints.Baseline? editBaseline=null;
            var selected=SelectFiles(expected.EnumerateArray().Select(s=>s.GetProperty("file").GetString()!).ToArray(),allowMissing:selective);
            if(selected.Length!=expected.GetArrayLength())throw new InvalidOperationException("Duplicate saved shard paths.");
            if(!stored.payload.GetProperty("allObservedFilesHashed").GetBoolean())
                return JsonSerializer.Serialize(new {status="incomplete_saved_inputs",bundleId=stored.id,workerAdopted=false,semanticReuseAllowed=false});
            if(restore)
            {
                var fingerprints=stored.payload.GetProperty("resolutionFingerprints");
                if(fingerprints.GetArrayLength()!=selected.Length)
                    throw new InvalidOperationException("Missing reference shard resolution fingerprints.");
                for(int i=0;i<selected.Length;i++)
                {
                    token.ThrowIfCancellationRequested();
                    var file=Path.GetRelativePath(workspace.Root,selected[i]).Replace('\\','/');
                    if(!Paths.Equals(expected[i].GetProperty("file").GetString(),file)||
                        SemanticDependencyIndex.Fingerprint(expected[i])!=fingerprints[i].GetString())
                        throw new InvalidOperationException("Reference shard path or resolution fingerprint mismatch.");
                }
                var manifest=stored.payload.GetProperty("manifest");
                if(selective&&manifest.TryGetProperty("edit",out var edit)&&edit.ValueKind==JsonValueKind.Object&&
                    manifest.GetProperty("editEnvironmentFingerprint").GetString() is { } environment)
                {
                    if(manifest.GetProperty("files").GetArrayLength()>50_000||edit.GetProperty("files").GetArrayLength()>50_000||
                        edit.GetProperty("procedures").GetArrayLength()>16_384||manifest.GetProperty("includeFreeShards").GetArrayLength()>MaxFiles)
                        throw new InvalidOperationException("Semantic edit baseline exceeds limits.");
                    var sources=manifest.GetProperty("files").Deserialize<SourceSnapshots.Entry[]>()!;
                    if(SemanticDependencyIndex.Fingerprint(sources)!=stored.payload.GetProperty("sourceFingerprint").GetString())
                        throw new InvalidOperationException("Semantic edit source manifest mismatch.");
                    var editObservation=edit.Deserialize<SemanticEditFingerprints.Observation>()!;
                    if(editObservation.version==1&&editObservation.implementationScope=="project")
                        editBaseline=new(environment,sources,editObservation,manifest.GetProperty("includeFreeShards").Deserialize<string[]>()!);
                }
            }
            using var observation=JsonDocument.Parse(await workspace.Snapshots.SemanticFingerprint(
                stored.payload.GetProperty("fingerprint").GetString(),0,1,token,selected,
                expectedShards:restore?null:expected,restoreShards:restore?expected:null,
                expectedReferenceFingerprint:restore?stored.payload.GetProperty("referenceEnvironmentFingerprint").GetString():null,
                editBaseline:editBaseline));
            var observed=observation.RootElement;
            if(observed.TryGetProperty("error",out var error))
                return JsonSerializer.Serialize(new {status="fingerprint_mismatch",bundleId=stored.id,
                    fingerprint=observed.GetProperty("fingerprint").GetString(),revision=observed.GetProperty("revision").GetInt64(),
                    workerAdopted=false,persistedRowsImported=false,semanticReuseAllowed=false,error=error.GetString(),
                    hostMetrics=observed.GetProperty("hostMetrics"),editObservationStatus=observed.GetProperty("editObservationStatus").GetString(),
                    editObservation=observed.TryGetProperty("editObservation",out var rejectedEdit)?rejectedEdit:(JsonElement?)null});
            var adopted=observed.GetProperty("canAdoptVerifiedWorker").GetBoolean();
            if(restore)
            {
                var invalidation=observed.GetProperty("selectiveInvalidation");
                var retained=observed.GetProperty("retainedShards").GetInt32();
                var status=!adopted?"coverage_limit":observed.GetProperty("rebuildAfterEdit").GetBoolean()?"rebuild_required":
                    invalidation.ValueKind==JsonValueKind.Object?"selective":"restored";
                return JsonSerializer.Serialize(new {status,bundleId=stored.id,
                    fingerprint=observed.GetProperty("fingerprint").GetString(),revision=observed.GetProperty("revision").GetInt64(),
                    retainedShards=retained,workerAdopted=adopted,
                    metrics=observed.GetProperty("captureMetrics"),hostMetrics=observed.GetProperty("hostMetrics"),persistedRowsImported=adopted&&retained>0,semanticReuseAllowed=adopted&&retained>0,
                    selectiveInvalidation=invalidation,editObservation=observed.GetProperty("editObservation"),
                    editObservationStatus=observed.GetProperty("editObservationStatus").GetString(),
                    wholeWorkspaceFingerprintMatches=observed.GetProperty("wholeWorkspaceFingerprintMatches").GetBoolean(),
                    referenceEnvironmentFingerprint=observed.GetProperty("referenceEnvironmentFingerprint").GetString(),
                    coverage="Fresh DME parse and bounded reference reuse. After DM body changes, invalidated shards are built on demand."});
            }
            var rowsMatch=observed.GetProperty("bundleRowsMatch").GetBoolean();
            return JsonSerializer.Serialize(new {status=adopted?"verified_and_warmed":!rowsMatch?"shard_mismatch":"coverage_or_residency_limit",
                bundleId=stored.id,fingerprint=observed.GetProperty("fingerprint").GetString(),
                revision=observed.GetProperty("revision").GetInt64(),rowsMatch,
                retainedShards=observed.GetProperty("retainedShards").GetInt32(),workerAdopted=adopted,
                metrics=observed.GetProperty("captureMetrics"),hostMetrics=observed.GetProperty("hostMetrics"),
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
            var manifest=observed.GetProperty("captureManifest");
            if(manifest.GetProperty("semantic").ValueKind!=JsonValueKind.Object)
                throw new InvalidOperationException("Native semantic dependency evidence is required for reference capture.");
            if(manifest.GetProperty("macroCandidates").ValueKind!=JsonValueKind.Object)
                throw new InvalidOperationException("Native macro candidate evidence is required for reference capture.");
            var shards=observed.GetProperty("capturedShards");
            var resolutionFingerprints=shards.EnumerateArray().Select(
                shard=>SemanticDependencyIndex.Fingerprint(shard)).ToArray();
            var payload=JsonSerializer.SerializeToElement(new {
                schema=Schema,root=Path.TrimEndingDirectorySeparator(workspace.Root),dme,createdUtc=DateTimeOffset.UtcNow,
                fingerprint=observed.GetProperty("fingerprint").GetString(),
                referenceEnvironmentFingerprint=observed.GetProperty("referenceEnvironmentFingerprint").GetString(),
                analyzerSha256=observed.GetProperty("analyzerSha256").GetString(),
                sourceFingerprint=observed.GetProperty("sourceFingerprint").GetString(),
                dependencyFingerprint=observed.GetProperty("dependencyFingerprint").GetString(),
                allObservedFilesHashed=observed.GetProperty("allObservedFilesHashed").GetBoolean(),
                externalObservedFiles=observed.GetProperty("externalObservedFiles").GetInt32(),
                untrackedObservedFiles=observed.GetProperty("untrackedObservedFiles").GetInt32(),
                unresolvedObservedFiles=observed.GetProperty("unresolvedObservedFiles").GetInt32(),
                shards,resolutionFingerprints,manifest,semanticReuseAllowed=false});
            var id=Hash(JsonSerializer.SerializeToUtf8Bytes(payload));
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {sha256=id,payload});
            if(bytes.Length>MaxBytes)throw new InvalidOperationException("Reference bundle exceeds 16 MiB.");
            var lockPath=path+".lock";
            RejectLink(lockPath);
            await using var handle=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if((await Load(path,dme,token))?.id!=previous?.id)throw new InvalidOperationException("Bundle changed during capture.");
            var quotaLock=Path.Combine(Path.GetDirectoryName(path)!,"dm-mcp-references.quota.lock");
            RejectLink(quotaLock);
            await using var quotaHandle=new FileStream(quotaLock,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            CheckQuota(path,bytes.Length,token);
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
            return JsonSerializer.Serialize(new {bundle=Identity(new(id,payload,bytes.Length)),revision,
                metrics=observed.GetProperty("captureMetrics"),hostMetrics=observed.GetProperty("hostMetrics"),editObservation=observed.GetProperty("editObservation"),
                editObservationStatus=observed.GetProperty("editObservationStatus").GetString(),semanticReuseAllowed=false});
        }
        finally{control.Release();}
    }
}
