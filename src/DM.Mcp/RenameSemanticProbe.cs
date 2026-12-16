using System.Security.Cryptography;
using System.Text.Json;

// Optional, bounded experiment. Selected and explicitly watched tokens
// are compared; this is not a sandbox or proof of program equivalence.
internal static class RenameSemanticProbe
{
    internal sealed record Edit(int id,string file,int line,int column,int endColumnExclusive,int replacementLength);
    private sealed record Source(string file,string sha256,long bytes);
    private sealed record Watch(int id,string file,int line,int column,string expectedId,string reason);
    private const int MaxWatches=100;
    private sealed record Binding(int id,string? symbolId,string? kind,string? name,string status);
    private sealed record Observation(bool fatal,int errors,string[] inputs,int external,int unresolved,int annotationErrors,Binding[] bindings);
    private const int MaxFiles=4096,MaxFileBytes=8*1024*1024,MaxEntries=50_000;
    private const long MaxTotalBytes=64L*1024*1024;
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private static readonly HashSet<string> Extensions=new(StringComparer.OrdinalIgnoreCase)
        {".dm",".dme",".dmm",".dmf",".dms",".dmp",".toml"};
    private static readonly HashSet<string> Vcs=new(StringComparer.OrdinalIgnoreCase){".git",".hg",".svn"};
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Inside(string root,string full)
    {
        var relative=Path.GetRelativePath(root,full);
        return relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!Path.IsPathRooted(relative);
    }
    private static string Relative(string root,string full)
        =>Path.GetRelativePath(root,full).Replace('\\','/');
    private static string? NormalizeId(string? id,string root)
    {
        if(id is null)return null;
        try
        {
            using var doc=JsonDocument.Parse(id);
            var parts=doc.RootElement.EnumerateArray().ToArray();
            if(parts.Length<3||parts[0].GetInt32()!=1)return null;
            var kind=parts[1].GetString();
            int pathIndex=kind switch{"var_effective"=>4,"var" or "local" or "parameter" or "macro"=>3,_=>-1};
            if(pathIndex<0)return kind is "type" or "proc"?JsonSerializer.Serialize(parts):null;
            if(parts.Length!=pathIndex+3)return null;
            var full=Path.GetFullPath(parts[pathIndex].GetString()!,root);
            if(!Inside(root,full))return null;
            var relative=Relative(root,full);
            if(OperatingSystem.IsWindows())relative=relative.ToLowerInvariant();
            parts[pathIndex]=JsonSerializer.SerializeToElement(relative);
            return JsonSerializer.Serialize(parts);
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or ArgumentException or IOException){return null;}
    }
    private static int? ProjectColumn(string file,int line,int column,Edit[] edits)
    {
        int delta=0;
        foreach(var e in edits.Where(e=>Paths.Equals(e.file,file)&&e.line==line).OrderBy(e=>e.column))
        {
            if(column<=e.column)break;
            if(column<e.endColumnExclusive)return null; // ambiguous interior of replaced token
            delta+=e.replacementLength-(e.endColumnExclusive-e.column);
        }
        return column+delta;
    }
    // Project the known v1 identity into the edited coordinate space.
    // Procedure indices are stable candidates, not an AST correspondence proof.
    private static string? ProjectIdentity(string? normalized,Edit[] edits,string? replacement)
    {
        if(normalized is null)return null;
        using var doc=JsonDocument.Parse(normalized);
        var parts=doc.RootElement.EnumerateArray().ToArray();
        var kind=parts[1].GetString();
        int pathIndex=kind switch{"var_effective"=>4,"var" or "local" or "parameter" or "macro"=>3,_=>-1};
        if(kind=="proc")
        {
            if(parts.Length!=5)return null;
            if(replacement is not null)parts[3]=JsonSerializer.SerializeToElement(replacement);
        }
        else if(kind=="type")
        {
            if(parts.Length!=3)return null;
            if(replacement is not null)
            {
                var path=parts[2].GetString()!;
                int slash=path.LastIndexOf('/');
                if(slash<0||slash==path.Length-1)return null;
                parts[2]=JsonSerializer.SerializeToElement(path[..(slash+1)]+replacement);
            }
        }
        else if(pathIndex>=0)
        {
            if(parts.Length!=pathIndex+3)return null;
            var projected=ProjectColumn(parts[pathIndex].GetString()!,parts[pathIndex+1].GetInt32(),parts[pathIndex+2].GetInt32(),edits);
            if(projected is null)return null;
            parts[pathIndex+2]=JsonSerializer.SerializeToElement(projected.Value);
            if(replacement is not null)parts[pathIndex-1]=JsonSerializer.SerializeToElement(replacement);
        }
        else return null;
        return JsonSerializer.Serialize(parts);
    }
    private static async Task<Source[]> Scan(string root,string? copy,CancellationToken token)
    {
        var pending=new Stack<string>();pending.Push(root);
        var sources=new List<Source>();long total=0;int examined=0;
        while(pending.TryPop(out var dir))
        {
            if((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Linked source directory is unsupported.");
            foreach(var path in Directory.EnumerateFileSystemEntries(dir))
            {
                token.ThrowIfCancellationRequested();
                if(++examined>MaxEntries)throw new IOException("Semantic probe traversal limit exceeded.");
                var attrs=File.GetAttributes(path);
                if((attrs&FileAttributes.Directory)!=0&&Vcs.Contains(Path.GetFileName(path)))continue;
                if((attrs&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked workspace entries are unsupported by the semantic probe.");
                if((attrs&FileAttributes.Directory)!=0){pending.Push(path);continue;}
                if(!Extensions.Contains(Path.GetExtension(path)))continue;
                await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
                var length=stream.Length;
                if(sources.Count>=MaxFiles||length>MaxFileBytes||total+length>MaxTotalBytes)
                    throw new IOException("Semantic probe source copy limit exceeded.");
                var data=new byte[(int)length];await stream.ReadExactlyAsync(data.AsMemory(),token);
                if(stream.ReadByte()!=-1)throw new IOException("Source grew during copy.");
                var relative=Relative(root,path);
                sources.Add(new(relative,Hash(data),length));total+=length;
                if(copy is not null)
                {
                    var dest=Path.Combine(copy,relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await File.WriteAllBytesAsync(dest,data,token);
                }
            }
        }
        return sources.OrderBy(s=>s.file,StringComparer.Ordinal).ToArray();
    }
    private static async Task<string> WorkerHash(string executable,CancellationToken token)
    {
        await using var stream=new FileStream(executable,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,token));
    }
    private static string Fingerprint(Source[] sources,string dme,string executable,string workerHash)
        =>Hash(JsonSerializer.SerializeToUtf8Bytes(new {schema=1,sources,dme,executable,workerHash}));
    // Called inside the cooperating workspace write gate, without acquiring it again.
    internal static async Task<bool> MatchesFingerprint(Workspace workspace,string fingerprint,CancellationToken token)
    {
        var executable=workspace.Tool("dm-mcp-tree","DM_MCP_TREE");
        if(!Path.IsPathFullyQualified(executable)||!File.Exists(executable))return false;
        var dme=Relative(workspace.Root,workspace.Dme());
        var sources=await Scan(workspace.Root,null,token);
        return Fingerprint(sources,dme,executable,await WorkerHash(executable,token))==fingerprint;
    }
    private static async Task<Observation> Parse(Workspace workspace,string executable,string copy,string dme,Edit[] edits,Watch[] watches,bool after,CancellationToken token)
    {
        var psi=workspace.StartInfo(executable,[Path.Combine(copy,dme)]);
        psi.WorkingDirectory=copy;
        using var graph=new GraphSession(psi);
        await graph.Initialize(token);
        var fatal=graph.Initialization.GetProperty("fatalParse").GetBoolean();
        var errors=graph.Initialization.GetProperty("parseErrors").GetInt32();
        var inputs=new HashSet<string>(Paths);int external=0,unresolved=0,annotationErrors=0;
        var env=await graph.Query(new {method="semantic_environment",compact=true},token);
        if(env.TryGetProperty("result",out var info))
        {
            unresolved=info.GetProperty("unresolvedObservedFiles").GetInt32();
            foreach(var row in info.GetProperty("observedFiles").EnumerateArray())
            {
                var full=row.GetString()!;
                if(!Path.IsPathFullyQualified(full)||!Inside(copy,full)){external++;continue;}
                inputs.Add(Relative(copy,full));
            }
        }
        else unresolved++;
        var bindings=new List<Binding>();
        if(!fatal)
        foreach(var edit in edits.Select(e=>(e.id,e.file,e.line,e.column)).Concat(watches.Select(e=>(e.id,e.file,e.line,e.column))))
        {
            token.ThrowIfCancellationRequested();
            var column=after?ProjectColumn(edit.file,edit.line,edit.column,edits):edit.column;
            if(column is null){bindings.Add(new(edit.id,null,null,null,"ambiguous_projected_column"));continue;}
            var answer=await graph.Query(new {method="native_definition",path=Path.Combine(copy,edit.file),
                name=JsonSerializer.Serialize(new {line=edit.line,column=column.Value}),offset=0,limit=1},token);
            if(!answer.TryGetProperty("result",out var result))
            {bindings.Add(new(edit.id,null,null,null,"query_failed"));continue;}
            annotationErrors=Math.Max(annotationErrors,result.GetProperty("annotationDiagnostics").GetInt32());
            var items=result.GetProperty("items");
            if(items.GetArrayLength()!=1)
            {bindings.Add(new(edit.id,null,null,null,result.GetProperty("status").GetString()??"unresolved"));continue;}
            var item=items[0];
            var identity=item.TryGetProperty("symbolId",out var symbol)&&symbol.ValueKind==JsonValueKind.String
                ?NormalizeId(symbol.GetString(),copy):null;
            bindings.Add(new(edit.id,identity,item.GetProperty("kind").GetString(),item.GetProperty("name").GetString(),
                identity is null?"unverified_identity":"resolved_candidate"));
        }
        return new(fatal,errors,inputs.OrderBy(v=>v,StringComparer.Ordinal).ToArray(),external,unresolved,annotationErrors,bindings.ToArray());
    }
    internal static async Task<object> Check(Workspace workspace,long revision,string originalSymbolId,string newName,
        Dictionary<string,string> expected,Dictionary<string,byte[]> proposed,Edit[] edits,Edit[] unselected,JsonElement scope,CancellationToken token)
    {
        object Report(string status,string detail)=>new {status,detail,complete=false,workspaceWritesPerformed=false};
        object? report=null;
        DirectoryInfo? temporary=null;
        try
        {
            var accepted=await workspace.WithRefactorWriteGate(revision,async ct=>{
                var executable=workspace.Tool("dm-mcp-tree","DM_MCP_TREE");
                if(!Path.IsPathFullyQualified(executable)||!File.Exists(executable))
                {report=Report("unsupported","Semantic probe requires an absolute native worker path.");return true;}
                var expectedId=NormalizeId(originalSymbolId,workspace.Root);
                if(expectedId is null){report=Report("unsupported","Unsupported original symbol identity.");return true;}
                var dme=Relative(workspace.Root,workspace.Dme());
                temporary=Directory.CreateTempSubdirectory("dm-mcp-rename-");
                var copy=temporary.FullName;
                if(Inside(workspace.Root,copy)){report=Report("unsupported","Temporary directory is inside the workspace.");return true;}
                var analyzerHash=await WorkerHash(executable,ct);
                var sources=await Scan(workspace.Root,copy,ct);
                var manifest=sources.ToDictionary(s=>s.file,Paths);
                if(expected.Any(e=>!manifest.TryGetValue(e.Key,out var source)||source.sha256!=e.Value))
                {report=Report("stale","Copied source does not match the reviewed plan.");return true;}
                var watches=new List<Watch>();int omittedWatches=0;
                void WatchSite(string file,int line,int column,string identity,string reason)
                {
                    if(!manifest.ContainsKey(file)||line<1||column<1){omittedWatches++;return;}
                    if(edits.Any(e=>Paths.Equals(e.file,file)&&e.line==line&&column>=e.column&&column<e.endColumnExclusive))return;
                    if(watches.Any(w=>Paths.Equals(w.file,file)&&w.line==line&&w.column==column))return;
                    if(watches.Count>=MaxWatches){omittedWatches++;return;}
                    watches.Add(new(-watches.Count-1,file,line,column,identity,reason));
                }
                // Omitted planned locations should still refer to the intended
                // renamed declaration, not a different same-name symbol.
                foreach(var e in unselected)WatchSite(e.file,e.line,e.column,expectedId,"unselected_plan_location");
                if(scope.TryGetProperty("captureEvidence",out var capture)&&capture.ValueKind==JsonValueKind.Object&&
                    capture.TryGetProperty("items",out var captureItems)&&captureItems.ValueKind==JsonValueKind.Array)
                {
                    if(capture.TryGetProperty("omitted",out var omitted)&&omitted.TryGetInt32(out var count))omittedWatches+=count;
                    foreach(var row in captureItems.EnumerateArray())
                    {
                        if(row.GetProperty("reason").GetString()!="existing_reference_may_be_captured")continue;
                        var point=row.GetProperty("location");
                        var full=Path.GetFullPath(point.GetProperty("file").GetString()!,workspace.Root);
                        var id=NormalizeId(row.GetProperty("currentSymbol").GetProperty("symbolId").GetString(),workspace.Root);
                        if(id is null||!Inside(workspace.Root,full)){omittedWatches++;continue;}
                        WatchSite(Relative(workspace.Root,full),point.GetProperty("line").GetInt32(),
                            point.GetProperty("column").GetInt32(),id,"existing_capture_candidate");
                    }
                }
                var watchArray=watches.ToArray();
                var projectedTarget=ProjectIdentity(expectedId,edits,newName);
                var baseline=await Parse(workspace,executable,copy,dme,edits,watchArray,false,ct);
                foreach(var e in proposed)
                    await File.WriteAllBytesAsync(Path.Combine(copy,e.Key),e.Value,ct);
                var modified=await Parse(workspace,executable,copy,dme,edits,watchArray,true,ct);
                var final=await Scan(workspace.Root,null,ct);
                if(workspace.CurrentRevision!=revision||!sources.SequenceEqual(final)||
                    !Paths.Equals(dme,Relative(workspace.Root,workspace.Dme()))||analyzerHash!=await WorkerHash(executable,ct))
                {report=Report("stale","Workspace sources changed during isolated validation.");return true;}
                var baselineById=baseline.bindings.ToDictionary(b=>b.id);
                var modifiedById=modified.bindings.ToDictionary(b=>b.id);
                var comparisons=edits.Select(e=>{
                    baselineById.TryGetValue(e.id,out var before);
                    modifiedById.TryGetValue(e.id,out var after);
                    var beforeMatches=before?.symbolId==expectedId;
                    var afterMatches=after?.symbolId is not null&&after.name==newName&&after.kind==before?.kind;
                    bool? declarationMatches=projectedTarget is null?null:after?.symbolId==projectedTarget;
                    return new {editId=e.id,e.file,e.line,e.column,before,after,beforeMatchesPlan=beforeMatches,
                        afterMatchesNameAndKind=afterMatches,afterMatchesProjectedDeclaration=declarationMatches};
                }).ToArray();
                var watchComparisons=watchArray.Select(w=>{
                    baselineById.TryGetValue(w.id,out var before);
                    modifiedById.TryGetValue(w.id,out var after);
                    var projected=ProjectIdentity(w.expectedId,edits,w.expectedId==expectedId?newName:null);
                    bool? preserved=projected is null||before?.symbolId!=w.expectedId?null:after?.symbolId==projected;
                    return new {w.file,w.line,w.column,w.reason,before,after,expectedAfterSymbolId=projected,
                        beforeMatchesExpected=before?.symbolId==w.expectedId,bindingPreserved=preserved};
                }).ToArray();
                var groups=modified.bindings.Where(b=>b.id>0&&b.symbolId is not null).Select(b=>b.symbolId).Distinct(StringComparer.Ordinal).Count();
                var mismatches=comparisons.Count(c=>!c.beforeMatchesPlan||!c.afterMatchesNameAndKind);
                var declarationMismatches=comparisons.Count(c=>c.afterMatchesProjectedDeclaration==false);
                var watchMismatches=watchComparisons.Count(c=>c.bindingPreserved==false);
                var unknownWatches=watchComparisons.Count(c=>c.bindingPreserved is null);
                var inputsMatch=new HashSet<string>(baseline.inputs,Paths).SetEquals(modified.inputs);
                var inputsCovered=baseline.external==0&&modified.external==0&&baseline.unresolved==0&&modified.unresolved==0
                    &&baseline.inputs.All(manifest.ContainsKey)&&modified.inputs.All(manifest.ContainsKey)
                    &&baseline.inputs.Length>0&&inputsMatch;
                var status=!inputsCovered||baseline.fatal||baseline.errors>0||baseline.annotationErrors>0?"incomplete":
                    modified.fatal||modified.errors>0?"modified_parse_errors":
                    mismatches>0||groups>1||declarationMismatches>0||watchMismatches>0?"binding_mismatch_observed":
                    modified.annotationErrors>0||projectedTarget is null||unknownWatches>0||omittedWatches>0?"incomplete":"selected_bindings_consistent";
                report=new {status,complete=false,workspaceWritesPerformed=false,sourceFiles=sources.Length,
                    sourceBytes=sources.Sum(s=>s.bytes),inputFingerprint=Fingerprint(sources,dme,executable,analyzerHash),baseline=new {baseline.fatal,baseline.errors,baseline.annotationErrors,observedInputs=baseline.inputs.Length,baseline.external,baseline.unresolved},
                    modified=new {modified.fatal,modified.errors,modified.annotationErrors,observedInputs=modified.inputs.Length,modified.external,modified.unresolved},
                    inputsMatch,inputsCovered,bindingMismatches=mismatches,afterBindingGroups=groups,items=comparisons,
                    projectedTargetSymbolId=projectedTarget,declarationMismatches,
                    watchedReferences=new {total=watchArray.Length,omitted=omittedWatches,mismatches=watchMismatches,unknown=unknownWatches,items=watchComparisons},
                    coverage="Two native parses in a temporary source copy; no OS sandbox, compiler or execution. Compare selected tokens to projected v1 symbol identity and bounded omitted-plan/capture watches. Coordinate and procedure-index projection is not a full AST declaration correspondence proof. Other unchanged references, all resources and runtime equivalence are not checked. Does not authorize writes."};
                return true;
            },token);
            return accepted?report??Report("incomplete","No semantic report."):Report("stale","Workspace revision changed.");
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or JsonException)
        {return Report("incomplete",e.Message);}
        finally
        {
            if(temporary is not null)
                try{temporary.Delete(true);}catch(IOException e){Console.Error.WriteLine("Semantic probe cleanup failed: "+e.Message);}
                catch(UnauthorizedAccessException e){Console.Error.WriteLine("Semantic probe cleanup failed: "+e.Message);}
        }
    }
}
