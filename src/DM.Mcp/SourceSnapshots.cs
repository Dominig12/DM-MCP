using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class SourceSnapshots(Workspace workspace)
{
    private const int Schema=2, MaxBytes=32*1024*1024, MaxFiles=50_000;
    private static readonly HashSet<string> Extensions=new(StringComparer.OrdinalIgnoreCase)
        {".dm",".dme",".dmm",".dmf",".dms",".dmp",".toml"};
    private static readonly HashSet<string> Skip=new(StringComparer.OrdinalIgnoreCase){".git",".hg",".svn"};
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private readonly SemaphoreSlim control=new(1,1);
    public sealed record Entry(string file,long bytes,string sha256);
    private sealed record Scan(Entry[] files,long bytes,int skippedLinks,int skippedVcs);
    public sealed record Edge(string from,string to,int sites);
    private sealed record Snapshot(int schema,string root,string dme,string analyzerSha256,string hostVersion,DateTimeOffset createdUtc,
        string contentFingerprint,Entry[] files,Edge[] includes,Edge[] macroUses,int externalEdges,int unknownMacroLocations,int skippedLinks,int skippedVcs,MacroCandidateSnapshot.Evidence replacementCandidates,string replacementCandidateFingerprint);
    private sealed record Loaded(Snapshot snapshot,string id);
    // One bounded, read-only observation for explicitly pinned pagination.
    // Never used by reference capture, validation or restoration.
    private sealed record FingerprintObservation(string fingerprint,string sourceFingerprint,long revision,
        string analyzer,string analyzerHash,string dme,int skippedLinks,int skippedVcs,long timestamp,SnapshotExport projection);
    private FingerprintObservation? fingerprintObservation;
    private static readonly TimeSpan ObservationAge=TimeSpan.FromSeconds(30);
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static async Task<string> HashFile(string path,CancellationToken token)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,token)).ToLowerInvariant();
    }
    private static string Fingerprint(Entry[] entries)=>Hash(JsonSerializer.SerializeToUtf8Bytes(entries));
    private static bool Inside(string root,string full)
    {
        var relative=Path.GetRelativePath(root,full);
        return relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!Path.IsPathRooted(relative);
    }
    private string Relative(string full)=>Path.GetRelativePath(workspace.Root,full).Replace('\\','/');
    private string? DirectoryPath()=>Environment.GetEnvironmentVariable("DM_MCP_SNAPSHOT_DIR");
    private (string path,string dme) Location()
    {
        var raw=DirectoryPath();
        if(string.IsNullOrWhiteSpace(raw))throw new InvalidOperationException("Set DM_MCP_SNAPSHOT_DIR to an existing directory outside the workspace.");
        var dir=Path.GetFullPath(raw);
        if(!Directory.Exists(dir)||Inside(workspace.Root,dir))
            throw new ArgumentException("Snapshot directory must exist and be outside the workspace.");
        for(var item=new DirectoryInfo(dir);item is not null;item=item.Parent)
            if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new ArgumentException("Linked snapshot directories are unsupported.");
        var dme=Relative(workspace.Dme());
        var root=Path.TrimEndingDirectorySeparator(workspace.Root);
        var key=root+"\n"+dme;
        if(OperatingSystem.IsWindows())key=key.ToLowerInvariant();
        return(Path.Combine(dir,"dm-mcp-"+Hash(Encoding.UTF8.GetBytes(key))+".json"),dme);
    }
    private async Task<Scan> ScanFiles(CancellationToken token)
    {
        var pending=new Stack<string>();pending.Push(workspace.Root);
        var candidates=new List<(string path,string relative,long length,DateTime modified)>();
        long total=0;int examined=0,links=0,vcs=0;
        while(pending.TryPop(out var folder))
        {
            foreach(var path in Directory.EnumerateFileSystemEntries(folder))
            {
                token.ThrowIfCancellationRequested();
                if(++examined>200_000)throw new InvalidOperationException("Snapshot traversal exceeds 200,000 filesystem entries.");
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0){links++;continue;}
                if((attributes&FileAttributes.Directory)!=0)
                {
                    if(Skip.Contains(Path.GetFileName(path)))vcs++;else pending.Push(path);
                    continue;
                }
                if(!Extensions.Contains(Path.GetExtension(path)))continue;
                var before=new FileInfo(path);
                var length=before.Length;var modified=before.LastWriteTimeUtc;
                if(candidates.Count>=MaxFiles||length>64L*1024*1024||total+length>2L*1024*1024*1024)
                    throw new InvalidOperationException("Snapshot source file/count/total byte limit exceeded.");
                candidates.Add((path,Relative(path),length,modified));total+=length;
            }
        }
        // Establish deterministic ordering and enforce all inventory limits
        // before opening any parallel streams. Both independent hash scans
        // remain mandatory; timestamps are not used as cached fingerprints.
        candidates.Sort((a,b)=>StringComparer.Ordinal.Compare(a.relative,b.relative));
        var entries=new Entry[candidates.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0,candidates.Count),new ParallelOptions {
            CancellationToken=token,MaxDegreeOfParallelism=workspace.Options.SnapshotHashConcurrency
        },async (i,ct)=>{
            var item=candidates[i];
            void Check()
            {
                var info=new FileInfo(item.path);
                if((info.Attributes&FileAttributes.ReparsePoint)!=0||info.Length!=item.length||info.LastWriteTimeUtc!=item.modified)
                    throw new InvalidOperationException("Source changed during fingerprint scan: "+item.relative);
            }
            Check();
            var hash=await HashFile(item.path,ct);
            Check();
            entries[i]=new(item.relative,item.length,hash);
        });
        return new(entries,total,links,vcs);
    }
    internal async Task<(string fingerprint,int skippedLinks,long revision)> ObserveBuildSources(CancellationToken token)
    {
        await control.WaitAsync(token);
        try
        {
            var revision=workspace.CurrentRevision;
            var scan=await ScanFiles(token);
            if(revision!=workspace.CurrentRevision)
                throw new InvalidOperationException("Workspace changed during build source observation.");
            return(Fingerprint(scan.files),scan.skippedLinks,revision);
        }
        finally{control.Release();}
    }
    private async Task<Loaded?> Load(string path,string dme,CancellationToken token)
    {
        if(!File.Exists(path))return null;
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new ArgumentException("Linked snapshot file is unsupported.");
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        if(stream.Length>MaxBytes)throw new InvalidOperationException("Snapshot exceeds size limit.");
        using var buffer=new MemoryStream();var chunk=new byte[65536];int n;
        while((n=await stream.ReadAsync(chunk.AsMemory(),token))>0)
        {
            if(buffer.Length+n>MaxBytes)throw new InvalidOperationException("Snapshot exceeds size limit.");
            buffer.Write(chunk,0,n);
        }
        var bytes=buffer.ToArray();
        var value=JsonSerializer.Deserialize<Snapshot>(bytes)??throw new InvalidOperationException("Invalid snapshot.");
        if(value.schema!=Schema||!Paths.Equals(value.root,Path.TrimEndingDirectorySeparator(workspace.Root))||
            !Paths.Equals(value.dme,dme)||value.files.Length>MaxFiles||value.includes.Length>100_000||
            value.macroUses.Length>100_000||value.contentFingerprint!=Fingerprint(value.files))
            throw new InvalidOperationException("Snapshot schema, workspace or fingerprint mismatch.");
        if(value.replacementCandidates is null||!MacroCandidateSnapshot.Valid(value.replacementCandidates,value.files)||
            value.replacementCandidateFingerprint!=SemanticDependencyIndex.Fingerprint(value.replacementCandidates))
            throw new InvalidOperationException("Macro candidate snapshot fingerprint or projection mismatch.");
        return new(value,Hash(bytes));
    }
    private string Analyzer()
    {
        var exe=workspace.Tool("dm-mcp-tree","DM_MCP_TREE");
        if(!Path.IsPathFullyQualified(exe)||!File.Exists(exe))
            throw new InvalidOperationException("Snapshots require an absolute path to the native semantic worker.");
        return exe;
    }
    private static object Identity(Loaded v)=>new {id=v.id,v.snapshot.createdUtc,v.snapshot.contentFingerprint,
        v.snapshot.analyzerSha256,v.snapshot.hostVersion,files=v.snapshot.files.Length,
        includeEdges=v.snapshot.includes.Length,macroEdges=v.snapshot.macroUses.Length,
        v.snapshot.externalEdges,v.snapshot.unknownMacroLocations,v.snapshot.skippedLinks,v.snapshot.skippedVcs,
        schema=v.snapshot.schema,replacementCandidates=new {
            v.snapshot.replacementCandidates.version,v.snapshot.replacementCandidates.scanLimited,
            definitions=v.snapshot.replacementCandidates.definitions.Length,uses=v.snapshot.replacementCandidates.uses.Length,
            edges=v.snapshot.replacementCandidates.edges.Length,fingerprint=v.snapshot.replacementCandidateFingerprint}};
    internal async Task<string> Info(CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(DirectoryPath()))return JsonSerializer.Serialize(new {enabled=false});
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();var v=await Load(path,dme,token);
            return JsonSerializer.Serialize(new {enabled=true,dme,exists=v is not null,snapshot=v is null?null:Identity(v)});
        }
        finally{control.Release();}
    }
    private (Edge[] includes,Edge[] macros,int external) ReadEdges(SnapshotExport data,CancellationToken token)
    {
        string? Local(string? path)=>path is not null&&Path.IsPathFullyQualified(path)&&Inside(workspace.Root,path)?Relative(path):null;
        string?[]? paths=null;
        if(data.TryGetProperty("dependencyPaths",out var pathTable))
        {
            int pathCount=pathTable.GetArrayLength();
            if(pathCount>200_000)throw new InvalidOperationException("Dependency export exceeds path limit.");
            paths=new string?[pathCount];
            for(int i=0;i<paths.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                paths[i]=Local(pathTable[i].GetString());
            }
        }
        int external=0;
        Edge[] Read(string key)
        {
            var rows=data.GetProperty(key);
            if(rows.GetArrayLength()>100_000)throw new InvalidOperationException("Dependency export exceeds edge limit.");
            var list=new List<Edge>(rows.GetArrayLength());
            foreach(var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string? from,to;
                int sites;
                if(paths is null)
                {
                    from=Local(row.GetProperty("from").GetString());
                    to=Local(row.GetProperty("to").GetString());
                    sites=row.GetProperty("sites").GetInt32();
                }
                else
                {
                    if(row.GetArrayLength()!=3)throw new InvalidOperationException("Invalid compact dependency row.");
                    int source=row[0].GetInt32(),target=row[1].GetInt32();
                    if((uint)source>=(uint)paths.Length||(uint)target>=(uint)paths.Length)
                        throw new InvalidOperationException("Invalid dependency path index.");
                    from=paths[source];
                    to=paths[target];
                    sites=row[2].GetInt32();
                }
                if(sites<=0)throw new InvalidOperationException("Invalid dependency site count.");
                if(from is null||to is null)external++;
                else list.Add(new(from,to,sites));
            }
            return list.ToArray();
        }
        return(Read("includes"),Read("macroUses"),external);
    }
    internal async Task<string> Capture(string? expectedSnapshot,CancellationToken token)
    {
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();var previous=await Load(path,dme,token);
            if(previous?.id!=expectedSnapshot)throw new InvalidOperationException("Baseline differs; supply its exact ID for replacement.");
            var started=Stopwatch.GetTimestamp();var revision=workspace.CurrentRevision;
            var analyzer=Analyzer();var analyzerHash=await HashFile(analyzer,token);
            var before=await ScanFiles(token);
            var result=await workspace.ExportSnapshotDependencies(analyzer,revision,token);
            var after=await ScanFiles(token);
            var fingerprint=Fingerprint(after.files);
            if(Fingerprint(before.files)!=fingerprint||workspace.CurrentRevision!=revision||
                analyzerHash!=await HashFile(analyzer,token))
                throw new InvalidOperationException("Sources or analyzer changed during capture; retry.");
            var (includes,macros,external)=ReadEdges(result,token);
            var candidates=MacroCandidateSnapshot.Capture(result,workspace.Root,after.files,token);
            var snapshot=new Snapshot(Schema,Path.TrimEndingDirectorySeparator(workspace.Root),dme,analyzerHash,
                typeof(Workspace).Assembly.GetName().Version?.ToString()??"unknown",DateTimeOffset.UtcNow,
                fingerprint,after.files,includes,macros,external,result.GetProperty("unknownMacroLocations").GetInt32(),after.skippedLinks,after.skippedVcs,candidates,SemanticDependencyIndex.Fingerprint(candidates));
            var bytes=JsonSerializer.SerializeToUtf8Bytes(snapshot);
            if(bytes.Length>MaxBytes)throw new InvalidOperationException("Snapshot exceeds size limit.");
            var lockPath=path+".lock";
            if(File.Exists(lockPath)&&(File.GetAttributes(lockPath)&FileAttributes.ReparsePoint)!=0)
                throw new ArgumentException("Linked snapshot lock is unsupported.");
            await using var handle=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            var current=await Load(path,dme,token);
            if(current?.id!=previous?.id)throw new InvalidOperationException("Baseline changed during capture.");
            var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                {
                    await output.WriteAsync(bytes.AsMemory(),token);
                    await output.FlushAsync(token);output.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                if(workspace.CurrentRevision!=revision)throw new InvalidOperationException("Workspace changed before save.");
                File.Move(temp,path,true);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
            return JsonSerializer.Serialize(new {snapshot=Identity(new(snapshot,Hash(bytes))),revision,
                elapsedMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds,sourceBytes=after.bytes,
                coverage="Historical fingerprints and active in-workspace preprocessor relationships from a fresh parse. Selected extensions only; external inputs, skipped links, inactive branches and unobserved edits are not verified. No AST reuse."});
        }
        finally{control.Release();}
    }
    // A conservative, read-only environment observation. Fresh parse
    // between two byte-hash scans; never authorizes semantic cache reuse.
    internal async Task<string> SemanticFingerprint(string? expectedFingerprint,int offset,int limit,CancellationToken token,
        string[]? shardFiles=null,JsonElement? expectedShards=null,JsonElement? restoreShards=null,
        string? expectedReferenceFingerprint=null,SemanticEditFingerprints.Baseline? editBaseline=null,bool retainWorker=false)
    {
        await control.WaitAsync(token);
        try
        {
            var started=Stopwatch.GetTimestamp();
            await workspace.WaitForEditSettle(token);
            var revision=workspace.CurrentRevision;
            var analyzer=Analyzer();
            var dme=Relative(workspace.Dme());
            var analyzerHash=await HashFile(analyzer,token);
            var scanStarted=Stopwatch.GetTimestamp();
            var before=await ScanFiles(token);
            var beforeFingerprint=Fingerprint(before.files);
            var beforeScanMs=Stopwatch.GetElapsedTime(scanStarted).TotalMilliseconds;
            bool capture=shardFiles is not null&&!expectedShards.HasValue&&!restoreShards.HasValue;
            var saved=fingerprintObservation;
            bool reuseObservation=!retainWorker&&shardFiles is null&&expectedFingerprint is not null&&saved is not null&&
                saved.fingerprint==expectedFingerprint&&saved.sourceFingerprint==beforeFingerprint&&saved.revision==revision&&
                Paths.Equals(saved.analyzer,analyzer)&&saved.analyzerHash==analyzerHash&&Paths.Equals(saved.dme,dme)&&
                saved.skippedLinks==before.skippedLinks&&saved.skippedVcs==before.skippedVcs&&
                Stopwatch.GetElapsedTime(saved.timestamp)<ObservationAge;
            double? observationAgeMs=reuseObservation?Stopwatch.GetElapsedTime(saved!.timestamp).TotalMilliseconds:null;
            if(!reuseObservation)fingerprintObservation=null;
            static bool IsDm(Entry file)=>Path.GetExtension(file.file).Equals(".dm",StringComparison.OrdinalIgnoreCase);
            bool compareEdit=editBaseline is not null&&!editBaseline.sources.Where(IsDm).SequenceEqual(before.files.Where(IsDm));
            string[]? editBodyFiles=null;
            if(compareEdit&&editBaseline is not null&&before.files.Length==editBaseline.sources.Length&&
                before.files.Zip(editBaseline.sources).All(pair=>Paths.Equals(pair.First.file,pair.Second.file)&&
                    (IsDm(pair.First)||pair.First==pair.Second)))
            {
                var changed=before.files.Zip(editBaseline.sources)
                    .Where(pair=>pair.First!=pair.Second).Select(pair=>pair.First.file).Take(65).ToArray();
                if(changed.Length<=64)
                    editBodyFiles=shardFiles!.Concat(changed.Select(file=>Path.Combine(workspace.Root,file))).Distinct(Paths).ToArray();
            }
            SemanticEditFingerprints.Selection? selection=null;
            bool rebuildAfterEdit=false;
            // Finish is also used by verified warm-up, inside the workspace
            // gate and before the fresh worker can be installed as resident.
            async Task<JsonElement> Finish(SnapshotExport graph,CancellationToken checkToken)
            {
            var afterScanStarted=Stopwatch.GetTimestamp();
            var after=await ScanFiles(checkToken);
            var sourceFingerprint=Fingerprint(after.files);
            var afterScanMs=Stopwatch.GetElapsedTime(afterScanStarted).TotalMilliseconds;
            var verificationStarted=Stopwatch.GetTimestamp();
            if(beforeFingerprint!=sourceFingerprint||before.skippedLinks!=after.skippedLinks||
                before.skippedVcs!=after.skippedVcs||workspace.CurrentRevision!=revision||
                analyzerHash!=await HashFile(analyzer,checkToken)||!Paths.Equals(dme,Relative(workspace.Dme())))
                throw new InvalidOperationException("Sources or analyzer changed during semantic fingerprint; retry.");
            var inventory=after.files.ToDictionary(e=>e.file,Paths);
            var observed=new List<object>();
            var observedPaths=new HashSet<string>(Paths);
            int untracked=0,external=0,tracked=0;
            foreach(var row in graph.GetProperty("observedFiles").EnumerateArray())
            {
                var full=row.GetString()!;
                if(!Path.IsPathFullyQualified(full)||!Inside(workspace.Root,full))
                {
                    external++;
                    observed.Add(new {file=full,status="external",sha256=(string?)null});
                    continue;
                }
                var relative=Relative(full);
                if(!inventory.TryGetValue(relative,out var entry))
                {
                    untracked++;
                    observed.Add(new {file=relative,status="untracked",sha256=(string?)null});
                    continue;
                }
                tracked++;
                observedPaths.Add(entry.file);
                observed.Add(new {file=entry.file,status="hashed",sha256=(string?)entry.sha256});
            }
            var (includes,macros,externalEdges)=ReadEdges(graph,checkToken);
            var unresolved=graph.GetProperty("unresolvedObservedFiles").GetInt32();
            var unknownMacros=graph.GetProperty("unknownMacroLocations").GetInt32();
            var directoryEntries=graph.GetProperty("observedDirectoryEntries").GetInt32();
            // The whole workspace manifest deliberately includes inactive
            // candidate files and configuration. Do not equate equal file
            // hashes or observed edges with a verified semantic snapshot.
            var dependencyInput=new {
                includes=graph.GetProperty("includes"),macroUses=graph.GetProperty("macroUses"),
                unknownMacros,observedFiles=graph.GetProperty("observedFiles"),unresolved,directoryEntries};
            var dependencyFingerprint=graph.TryGetProperty("dependencyPaths",out var dependencyPaths)?
                SemanticDependencyIndex.Fingerprint(new {version=2,dependencyPaths,dependencyInput}):
                SemanticDependencyIndex.Fingerprint(dependencyInput);
            var platform=System.Runtime.InteropServices.RuntimeInformation.OSDescription;
            var architecture=System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString();
            var fingerprint=Hash(JsonSerializer.SerializeToUtf8Bytes(new {
                schema=1,root=Path.TrimEndingDirectorySeparator(workspace.Root),dme,analyzerHash,
                platform,architecture,
                sourceFingerprint,dependencyFingerprint,after.skippedLinks,after.skippedVcs}));
            bool allObservedHashed=external==0&&untracked==0&&unresolved==0;
            bool closedInputs=allObservedHashed&&after.skippedLinks==0&&externalEdges==0;
            string? referenceEnvironmentFingerprint=null;
            string? editEnvironmentFingerprint=null;
            SemanticEditFingerprints.Observation? edit=null;
            object? editSummary=null;
            string? editObservationStatus=null;
            if(capture||compareEdit)
                editObservationStatus=graph.TryGetProperty("editFingerprints",out var projectionStatus)?
                    projectionStatus.GetProperty("status").GetString():compareEdit&&editBodyFiles is null?"source_set_or_config_changed":"worker_unsupported";
            var dmeDirectory=Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(workspace.Dme())!);
            // Pinned configure_from_dme may register its parent during DME
            // discovery. The selected DME always overrides that discovery.
            if(closedInputs&&unknownMacros==0&&graph.TryGetProperty("observedDirectories",out var directories)&&
                directoryEntries<=1&&directories.EnumerateArray().All(
                    dir=>Paths.Equals(dir.GetString()?.Replace('/',Path.DirectorySeparatorChar),dmeDirectory)))
            {
                var activeDm=observedPaths.Where(file=>Path.GetExtension(file).Equals(".dm",StringComparison.OrdinalIgnoreCase)).ToHashSet(Paths);
                foreach(var edge in includes.Concat(macros))
                {
                    observedPaths.Add(edge.from);
                    observedPaths.Add(edge.to);
                }
                // Map bytes outside both the input inventory and active
                // directive edges cannot affect Spaceman's DM reference
                // analysis. Keep their paths so additions/removals are stale.
                var referenceFiles=after.files.Select(entry=>
                    Path.GetExtension(entry.file).Equals(".dmm",StringComparison.OrdinalIgnoreCase)&&!observedPaths.Contains(entry.file)?
                        new Entry(entry.file,0,""):entry).ToArray();
                referenceEnvironmentFingerprint=Hash(JsonSerializer.SerializeToUtf8Bytes(new {
                    schema=1,root=Path.TrimEndingDirectorySeparator(workspace.Root),dme,analyzerHash,platform,architecture,
                    sources=Fingerprint(referenceFiles),dependencyFingerprint,directories,after.skippedVcs}));
                if(graph.TryGetProperty("editFingerprints",out var editProjection))
                {
                    edit=SemanticEditFingerprints.Normalize(editProjection,workspace.Root,inventory,checkToken);
                    if(edit is null&&editObservationStatus=="observed")editObservationStatus="projection_incomplete";
                    if(edit is not null)
                        editSummary=new {edit.version,edit.declarations,edit.implementations,edit.implementationScope,edit.preprocessor,edit.hashedBytes};
                    else if(editProjection.TryGetProperty("declarations",out var freshDeclarations))
                        editSummary=new {version=1,declarations=freshDeclarations.GetString(),
                            preprocessor=editProjection.GetProperty("preprocessor").GetString()};
                    var settings=SemanticDependencyIndex.Fingerprint(new {
                        root=Path.TrimEndingDirectorySeparator(workspace.Root),dme,analyzerHash,platform,architecture,directories,after.skippedVcs});
                    editEnvironmentFingerprint=SemanticEditFingerprints.Environment(settings,edit,referenceFiles,activeDm,includes);
                }
            }
            else if(editObservationStatus=="observed")editObservationStatus="coverage_limit";
            bool restorable=restoreShards.HasValue&&referenceEnvironmentFingerprint is not null&&
                referenceEnvironmentFingerprint==expectedReferenceFingerprint;
            bool fingerprintMismatch=expectedFingerprint is not null&&expectedFingerprint!=fingerprint;
            if(fingerprintMismatch&&!restorable&&restoreShards.HasValue&&shardFiles is not null)
                selection=SemanticEditFingerprints.Compare(editBaseline,editEnvironmentFingerprint,edit,inventory,includes,shardFiles,workspace.Root,checkToken);
            rebuildAfterEdit=fingerprintMismatch&&!restorable&&selection is null&&compareEdit;
            if(fingerprintMismatch&&!restorable&&selection is null&&!rebuildAfterEdit)
                return JsonSerializer.SerializeToElement(new {error="Semantic fingerprint changed; restart pagination.",fingerprint,revision,
                    observationReused=reuseObservation,observationAgeMs,
                    hostMetrics=new {beforeScanMs,afterScanMs,verificationMs=Stopwatch.GetElapsedTime(verificationStarted).TotalMilliseconds,
                        hashConcurrency=workspace.Options.SnapshotHashConcurrency,sourceFiles=after.files.Length,sourceBytes=after.bytes},
                    editObservationStatus,
                    editObservation=editSummary});
            if(workspace.CurrentRevision!=revision)throw new InvalidOperationException("Workspace changed during fingerprint.");
            bool? rowsMatch=expectedShards.HasValue?JsonElement.DeepEquals(expectedShards.Value,graph.GetProperty("capturedShards")):null;
            int retained=shardFiles is null?0:graph.GetProperty("retainedShards").GetInt32();
            bool canAdopt=shardFiles is null?retainWorker&&referenceEnvironmentFingerprint is not null:
                restoreShards.HasValue?restorable||selection is not null||rebuildAfterEdit:
                closedInputs&&rowsMatch==true&&retained==shardFiles.Length;
            var semantic=graph.TryGetProperty("semanticDependencyParts",out var parts)?
                SemanticDependencyIndex.Capture(parts,workspace.Root,inventory,checkToken):null;
            var semanticDependencyFingerprint=semantic is null?null:SemanticDependencyIndex.Fingerprint(semantic);
            // Only reuse observations with the same conservative closed-input
            // checks as reference environment fingerprints. The native
            // semantic_environment export is bounded to 12 MiB; keep at most
            // one projection and do not extend its lifetime on cache hits.
            if(shardFiles is null&&!reuseObservation&&referenceEnvironmentFingerprint is not null)
                fingerprintObservation=new(fingerprint,sourceFingerprint,revision,analyzer,analyzerHash,dme,
                    after.skippedLinks,after.skippedVcs,Stopwatch.GetTimestamp(),graph);
            var macroCandidates=capture?MacroCandidateSnapshot.Capture(graph,workspace.Root,after.files,checkToken):null;
            // Bound additional reference bundle storage independently of the
            // diagnostic snapshot format; never claim coverage after omission.
            if(macroCandidates is not null&&JsonSerializer.SerializeToUtf8Bytes(macroCandidates).Length>1024*1024)
                macroCandidates=new(1,true,[],[],[]);
            var macroCandidateFingerprint=macroCandidates is null?null:SemanticDependencyIndex.Fingerprint(macroCandidates);
            return JsonSerializer.SerializeToElement(new {schema=1,fingerprint,revision,dme,analyzerSha256=analyzerHash,
                sourceFingerprint,dependencyFingerprint,sourceFiles=after.files.Length,sourceBytes=after.bytes,
                observedFiles=Page(observed.ToArray(),offset,limit),trackedObservedFiles=tracked,externalObservedFiles=external,
                untrackedObservedFiles=untracked,unresolvedObservedFiles=unresolved,externalEdges,unknownMacroLocations=unknownMacros,
                includeEdges=includes.Length,macroEdges=macros.Length,after.skippedLinks,after.skippedVcs,
                allObservedFilesHashed=allObservedHashed,
                referenceEnvironmentFingerprint,referenceInputsMatch=restorable,wholeWorkspaceFingerprintMatches=!fingerprintMismatch,
                selectiveInvalidation=selection,rebuildAfterEdit,editObservationStatus,
                editObservation=editSummary,
                bundleRowsMatch=rowsMatch,retainedShards=retained,canAdoptVerifiedWorker=canAdopt,
                observedDirectoryEntries=directoryEntries,
                capturedShards=capture?graph.GetProperty("capturedShards"):(JsonElement?)null,
                captureMetrics=shardFiles is null?(JsonElement?)null:graph.GetProperty("captureMetrics"),
                captureManifest=!capture?null:new {files=after.files,includes,macroUses=macros,
                    externalEdges,unknownMacroLocations=unknownMacros,after.skippedLinks,after.skippedVcs,
                    semantic,semanticDependencyFingerprint,macroCandidates,macroCandidateFingerprint,edit=capture?edit:null,editEnvironmentFingerprint,
                    includeFreeShards=capture?graph.GetProperty("includeFreeShards"):(JsonElement?)null},
                hostMetrics=new {beforeScanMs,afterScanMs,verificationMs=Stopwatch.GetElapsedTime(verificationStarted).TotalMilliseconds,
                    hashConcurrency=workspace.Options.SnapshotHashConcurrency,sourceFiles=after.files.Length,sourceBytes=after.bytes},
                observationReused=reuseObservation,observationAgeMs,observationWorkerAdopted=shardFiles is null&&canAdopt,
                semanticReuseAllowed=false,elapsedMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                coverage="Fresh parse or explicitly pinned read-only observation between two bounded workspace source/config SHA-256 scans. Observed file inventory and include/macro edges participate in the fingerprint. External/untracked files are not hashed; parser observations may omit other inputs. This is not a transactional snapshot or permission to reuse resolved semantic shards. Cached pagination is limited to 30 seconds; unpinned observations, explicit worker retention, reference capture and restoration always parse fresh. An explicitly retained fresh worker requires closed-input verification."});
            }
            if(reuseObservation)
            {
                try{return (await Finish(saved!.projection,token)).GetRawText();}
                catch{fingerprintObservation=null;throw;}
            }
            JsonElement? verifiedObservation=null;
            async Task<(bool accepted,int[]? restoreIndices)> Accept(SnapshotExport graph,CancellationToken checkToken)
            {
                var observed=await Finish(graph,checkToken);
                verifiedObservation=observed;
                bool accepted=observed.TryGetProperty("canAdoptVerifiedWorker",out var allowed)&&allowed.GetBoolean();
                return (accepted,selection?.restore??(rebuildAfterEdit?Array.Empty<int>():null));
            }
            var graph=await workspace.ExportSnapshotDependencies(analyzer,revision,token,environment:true,shardFiles:shardFiles,
                collectSemanticDependencies:capture,restoreShards:restoreShards,collectEditFingerprints:capture||editBodyFiles is not null,
                expectedEdits:editBaseline?.edit,editBodyFiles:editBodyFiles,
                acceptWorker:retainWorker||expectedShards.HasValue||restoreShards.HasValue?Accept:null);
            if(restoreShards.HasValue&&verifiedObservation is not null)
            {
                var result=verifiedObservation.Value.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value,StringComparer.Ordinal);
                result["retainedShards"]=graph.GetProperty("retainedShards");
                result["captureMetrics"]=graph.GetProperty("captureMetrics");
                return JsonSerializer.Serialize(result);
            }
            return (verifiedObservation??await Finish(graph,token)).GetRawText();
        }
        finally{control.Release();}
    }
    internal async Task<(Entry[] files,string fingerprint,long revision,string analyzerSha256,int skippedLinks,int skippedVcs)> ObserveManifest(CancellationToken token)
    {
        await control.WaitAsync(token);
        try
        {
            var revision=workspace.CurrentRevision;
            var analyzer=Analyzer();
            var hash=await HashFile(analyzer,token);
            var scan=await ScanFiles(token);
            if(revision!=workspace.CurrentRevision||hash!=await HashFile(analyzer,token))
                throw new InvalidOperationException("Workspace or analyzer changed during manifest scan; retry.");
            return(scan.files,Fingerprint(scan.files),revision,hash,scan.skippedLinks,scan.skippedVcs);
        }
        finally{control.Release();}
    }
    private static object Page<T>(T[] all,int offset,int limit)
    {
        int start=Math.Clamp(offset,0,all.Length);var page=new List<T>();int chars=0;
        foreach(var item in all.Skip(start).Take(Math.Clamp(limit,1,100)))
        {
            chars+=JsonSerializer.Serialize(item).Length;if(chars>80_000)break;page.Add(item);
        }
        var end=start+page.Count;
        return new {total=all.Length,offset=start,returned=page.Count,nextOffset=end<all.Length&&end>start?(int?)end:null,
            oversizedItem=end==start&&start<all.Length,items=page};
    }
    internal async Task<string> Compare(string? expectedSnapshot,string? expectedFingerprint,int offset,int limit,CancellationToken token,
        bool compareFresh=false,string? expectedFreshProjectionFingerprint=null)
    {
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();var loaded=await Load(path,dme,token)??throw new InvalidOperationException("No saved source snapshot.");
            if(expectedSnapshot is not null&&expectedSnapshot!=loaded.id)throw new InvalidOperationException("Baseline changed; restart comparison.");
            var revision=workspace.CurrentRevision;var now=await ScanFiles(token);var fingerprint=Fingerprint(now.files);
            if(revision!=workspace.CurrentRevision)throw new InvalidOperationException("Workspace changed during comparison; retry.");
            if(expectedFingerprint is not null&&expectedFingerprint!=fingerprint)throw new InvalidOperationException("Current fingerprint changed; restart comparison.");
            var previous=loaded.snapshot;var old=previous.files.ToDictionary(v=>v.file,Paths);var current=now.files.ToDictionary(v=>v.file,Paths);
            var changed=old.Keys.Union(current.Keys,Paths).Where(file=>!old.TryGetValue(file,out var a)||!current.TryGetValue(file,out var b)||a.sha256!=b.sha256)
                .ToHashSet(Paths);
            var reverse=previous.includes.GroupBy(e=>e.to,Paths).ToDictionary(g=>g.Key,g=>g.Select(e=>e.from).Distinct(Paths).ToArray(),Paths);
            var affected=new Dictionary<string,int>(Paths);var seen=new HashSet<string>(changed,Paths);
            var pending=new Queue<(string file,int distance)>(changed.Select(f=>(f,0)));
            int edges=0;bool capped=false;
            while(pending.TryDequeue(out var item)&&!capped)
            {
                if(!reverse.TryGetValue(item.file,out var parents))continue;
                foreach(var parent in parents)
                {
                    if(++edges>100_000||seen.Count>=100_000){capped=true;break;}
                    if(seen.Add(parent)){affected[parent]=item.distance+1;pending.Enqueue((parent,item.distance+1));}
                }
            }
            var macroSites=previous.macroUses.Where(e=>changed.Contains(e.from)).GroupBy(e=>e.to,Paths)
                .ToDictionary(g=>g.Key,g=>g.Sum(e=>(long)e.sites),Paths);
            var rows=changed.Union(affected.Keys,Paths).Union(macroSites.Keys,Paths).OrderBy(f=>f,StringComparer.Ordinal)
                .Select(file=>{
                    old.TryGetValue(file,out var a);current.TryGetValue(file,out var b);
                    return new {file,status=changed.Contains(file)?a is null?"added":b is null?"removed":"modified":"historical_dependent",
                        previousSha256=a?.sha256,currentSha256=b?.sha256,includeDistance=affected.TryGetValue(file,out var d)?(int?)d:null,
                        macroUseSites=macroSites.GetValueOrDefault(file)};
                }).ToArray();
            var candidateImpact=MacroCandidateSnapshot.Compare(previous.replacementCandidates,changed,token);
            // Candidate impacts remain advisory. Combine both projections
            // when a fresh comparison is requested; absence of evidence
            // must never authorize selective semantic reuse.
            var candidateFiles=candidateImpact.files.ToDictionary(file=>file.file,Paths);
            string? analyzerHash=null;
            object? freshComparison=null;
            if(expectedFreshProjectionFingerprint is not null&&!compareFresh)
                throw new ArgumentException("Fresh projection fingerprint requires compareFresh.");
            if(compareFresh)
            {
                var analyzer=Analyzer();
                analyzerHash=await HashFile(analyzer,token);
                var graph=await workspace.ExportSnapshotDependencies(analyzer,revision,token);
                var verified=await ScanFiles(token);
                if(Fingerprint(verified.files)!=fingerprint||verified.skippedLinks!=now.skippedLinks||
                    verified.skippedVcs!=now.skippedVcs||workspace.CurrentRevision!=revision||
                    analyzerHash!=await HashFile(analyzer,token))
                    throw new InvalidOperationException("Sources or analyzer changed during fresh comparison; retry.");
                var fresh=MacroCandidateSnapshot.Capture(graph,workspace.Root,verified.files,token);
                {
                    var projectionFingerprint=SemanticDependencyIndex.Fingerprint(fresh);
                    if(expectedFreshProjectionFingerprint is not null&&expectedFreshProjectionFingerprint!=projectionFingerprint)
                        throw new InvalidOperationException("Fresh macro projection changed; restart comparison.");
                    var delta=MacroCandidateSnapshot.Difference(previous.replacementCandidates,fresh,token);
                    var currentImpact=MacroCandidateSnapshot.Compare(fresh,changed,token);
                    var freshFiles=currentImpact.files.ToDictionary(file=>file.file,Paths);
                    var union=candidateFiles.Keys.Union(freshFiles.Keys,Paths).Order(StringComparer.Ordinal)
                        .Select(file=>new {file,previousCandidate=candidateFiles.GetValueOrDefault(file),
                            currentCandidate=freshFiles.GetValueOrDefault(file)}).ToArray();
                    freshComparison=new {status="compared",baselineProjectionFingerprint=previous.replacementCandidateFingerprint,
                        freshProjectionFingerprint=projectionFingerprint,delta.scanLimited,
                        analyzerMatches=analyzerHash==previous.analyzerSha256,
                        observedProjectionEqual=delta.definitions.Length==0&&delta.edges.Length==0&&delta.uses.Length==0,
                        definitions=Page(delta.definitions,offset,limit),edges=Page(delta.edges,offset,limit),uses=Page(delta.uses,offset,limit),
                        currentCandidateImpact=new {currentImpact.rootMacroNames,currentImpact.candidateDependentNames,
                            currentImpact.examinedEdges,currentImpact.walkLimited,currentImpact.depthBoundary,currentImpact.scanLimited,
                            files=Page(currentImpact.files,offset,limit)},
                        combinedCandidateImpact=Page(union,offset,limit),
                        complete=false,expansionVerified=false,semanticReuseAllowed=false};
                }
            }
            else
            {
                try{analyzerHash=await HashFile(Analyzer(),token);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException){}
            }
            if(workspace.CurrentRevision!=revision)
                throw new InvalidOperationException("Workspace changed during comparison; retry.");
            return JsonSerializer.Serialize(new {snapshot=Identity(loaded),currentFingerprint=fingerprint,revision,
                analyzerMatches=analyzerHash is null?(bool?)null:analyzerHash==previous.analyzerSha256,
                summary=new {added=rows.Count(r=>r.status=="added"),removed=rows.Count(r=>r.status=="removed"),modified=rows.Count(r=>r.status=="modified"),
                    historicalIncludeDependents=affected.Count,macroUseFiles=macroSites.Count},
                files=Page(rows,offset,limit),scanTruncated=capped,sourceChangesObserved=changed.Count>0,
                replacementCandidateImpact=new {
                    candidateImpact.rootMacroNames,candidateImpact.candidateDependentNames,candidateImpact.examinedEdges,
                    candidateImpact.walkLimited,candidateImpact.depthBoundary,candidateImpact.scanLimited,
                    files=Page(candidateImpact.files,offset,limit),complete=false,expansionVerified=false,semanticReuseAllowed=false},
                freshReplacementComparison=freshComparison,semanticReuseAllowed=false,currentSkippedLinks=now.skippedLinks,
                coverage="Content diff and historical dependency candidates only. Separate macro replacement candidate impact is diagnostic. Optional fresh comparison parses current sources and compares observed projections only; equality is not proof of semantic equivalence. Selected source extensions are hashed; new directives, external files, skipped links, inactive branches, unrecognized macro locations and runtime dependencies are not resolved. Matching fingerprints do not prove AST validity."});
        }
        finally{control.Release();}
    }
}
