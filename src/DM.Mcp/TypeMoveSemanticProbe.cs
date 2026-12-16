using System.Text.Json;
using static SemanticSourceSnapshot;

// Diagnostic-only trial of the partial text candidate set. Even identical
// structural projections never authorize a source write.
internal static class TypeMoveSemanticProbe
{
    private sealed record Edit(string file,string sha256,int line,int startColumn,int endColumnExclusive,string expectedText,string newText);
    private sealed record Shape(string path,string? parent,string fields,string procedures);
    private sealed record Observation(string[] inputs,Shape[] types,int parseErrors);
    private static async Task<Observation> Observe(Workspace workspace,string executable,string copy,string dme,CancellationToken ct)
    {
        var psi=workspace.StartInfo(executable,[Path.Combine(copy,dme)]);
        psi.WorkingDirectory=copy;
        using var graph=new GraphSession(psi);
        await graph.Initialize(ct);
        var errors=graph.Initialization.GetProperty("parseErrors").GetInt32();
        if(graph.Initialization.GetProperty("fatalParse").GetBoolean()||errors!=0)
            return new([],[],Math.Max(1,errors));
        async Task<JsonElement> Query(object args)
        {
            var answer=await graph.Query(args,ct);
            if(!answer.TryGetProperty("result",out var result))
                throw new InvalidOperationException(answer.TryGetProperty("error",out var e)?e.GetString():"Native type shape query failed.");
            return result;
        }
        var env=await Query(new {method="semantic_environment",compact=true});
        if(env.GetProperty("unresolvedObservedFiles").GetInt32()!=0)
            throw new InvalidOperationException("Unresolved parser inputs.");
        var inputs=env.GetProperty("observedFiles").EnumerateArray().Select(e=>{
            var path=e.GetString()!;
            if(!Path.IsPathFullyQualified(path)||!Inside(copy,path))
                throw new InvalidOperationException("External parser input.");
            return Relative(copy,path);
        }).Distinct(Paths).OrderBy(p=>p,StringComparer.Ordinal).ToArray();
        if(inputs.Length==0)throw new InvalidOperationException("No observed parser inputs.");
        var inventory=await Query(new {method="type_move_shape"});
        var types=inventory.GetProperty("types").EnumerateArray().Select(t=>new Shape(
            t.GetProperty("path").GetString()!,t.GetProperty("parent").GetString(),
            t.GetProperty("fields").GetRawText(),t.GetProperty("procedures").GetRawText())).ToArray();
        if(types.Length==0||types.Length>8192||types.Select(t=>t.path).Distinct(StringComparer.Ordinal).Count()!=types.Length)
            throw new InvalidOperationException("Invalid bounded type shape inventory.");
        return new(inputs,types,inventory.GetProperty("parseErrors").GetInt32());
    }

    internal static async Task<string> Enrich(Workspace workspace,string preview,CancellationToken token)
    {
        using var doc=JsonDocument.Parse(preview);
        var root=doc.RootElement;
        if(root.GetProperty("status").GetString()!="partial_text_candidates")return preview;
        var revision=root.GetProperty("revision").GetInt64();
        var source=root.GetProperty("sourcePath").GetString()!;
        var destination=root.GetProperty("destinationPath").GetString()!;
        bool InSubtree(string path)=>path==source||path.StartsWith(source+"/",StringComparison.Ordinal);
        string Project(string path)=>InSubtree(path)?destination+path[source.Length..]:path;
        object Report(string status,string reason)=>new {status,reason,complete=false,safeToApply=false,workspaceWritesPerformed=false};
        object? report=null;
        DirectoryInfo? temporary=null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var edits=root.GetProperty("edits").Deserialize<Edit[]>()!;
            var accepted=await workspace.WithRefactorWriteGate(revision,async ct=>{
                var executable=workspace.Tool("dm-mcp-tree","DM_MCP_TREE");
                if(!Path.IsPathFullyQualified(executable)||!File.Exists(executable))
                {report=Report("incomplete","Absolute native worker path required.");return true;}
                var dme=Relative(workspace.Root,workspace.Dme());
                temporary=Directory.CreateTempSubdirectory("dm-mcp-type-move-");
                var copy=temporary.FullName;
                if(Inside(workspace.Root,copy)){report=Report("incomplete","Temporary directory inside workspace.");return true;}
                var workerHash=await WorkerHash(executable,ct);
                var sources=await Scan(workspace.Root,copy,ct);
                var manifest=sources.ToDictionary(s=>s.file,Paths);
                if(edits.Any(e=>!manifest.TryGetValue(e.file,out var s)||s.sha256!=e.sha256))
                {report=Report("stale","Candidate source hashes changed.");return true;}
                var baseline=await Observe(workspace,executable,copy,dme,ct);
                if(baseline.parseErrors!=0){report=Report("incomplete","Baseline parse diagnostics prevent comparison.");return true;}
                if(!baseline.types.Any(t=>t.path==source)||baseline.types.Any(t=>t.path==destination))
                {report=Report("stale","Baseline source or destination identity differs.");return true;}
                foreach(var group in edits.GroupBy(e=>e.file,Paths))
                {
                    var path=Path.Combine(copy,group.Key);
                    var bytes=await File.ReadAllBytesAsync(path,ct);
                    if(Hash(bytes)!=group.First().sha256)throw new InvalidOperationException("Copied source hash mismatch.");
                    var result=RefactoringText.Apply(bytes,group.Select(e=>new RefactoringText.TextEdit(
                        e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText)));
                    var expected=root.GetProperty("files").EnumerateArray().Single(e=>Paths.Equals(e.GetProperty("file").GetString(),group.Key));
                    if(Hash(result)!=expected.GetProperty("afterSha256").GetString())
                        throw new InvalidOperationException("Staged output hash mismatch.");
                    await File.WriteAllBytesAsync(path,result,ct);
                }
                var modified=await Observe(workspace,executable,copy,dme,ct);
                var finalSources=await Scan(workspace.Root,null,ct);
                if(workspace.CurrentRevision!=revision||!sources.SequenceEqual(finalSources)||
                    !Paths.Equals(dme,Relative(workspace.Root,workspace.Dme()))||workerHash!=await WorkerHash(executable,ct))
                {report=Report("stale","Semantic inputs changed during trial.");return true;}
                if(modified.parseErrors!=0)
                {report=new {status="modified_parse_errors",parseErrors=modified.parseErrors,complete=false,safeToApply=false,workspaceWritesPerformed=false};return true;}
                var covered=baseline.inputs.All(manifest.ContainsKey)&&modified.inputs.All(manifest.ContainsKey)&&
                    new HashSet<string>(baseline.inputs,Paths).SetEquals(modified.inputs);
                var expectedTypes=baseline.types.Select(t=>t with {path=Project(t.path),parent=t.parent is null?null:Project(t.parent)})
                    .ToDictionary(t=>t.path,StringComparer.Ordinal);
                var actualTypes=modified.types.ToDictionary(t=>t.path,StringComparer.Ordinal);
                var missing=expectedTypes.Keys.Except(actualTypes.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var unexpected=actualTypes.Keys.Except(expectedTypes.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var parents=new List<object>();var memberChanges=new List<object>();int parentCount=0,memberCount=0;
                foreach(var pair in expectedTypes.OrderBy(p=>p.Key,StringComparer.Ordinal))
                {
                    if(!actualTypes.TryGetValue(pair.Key,out var actual))continue;
                    var expected=pair.Value;
                    if(expected.parent!=actual.parent)
                    {parentCount++;if(parents.Count<50)parents.Add(new {path=pair.Key,expectedParent=expected.parent,actualParent=actual.parent});}
                    if(expected.fields!=actual.fields||expected.procedures!=actual.procedures)
                    {memberCount++;if(memberChanges.Count<50)memberChanges.Add(new {path=pair.Key,fieldsChanged=expected.fields!=actual.fields,proceduresChanged=expected.procedures!=actual.procedures});}
                }
                var remainingOld=actualTypes.Keys.Where(InSubtree).Order(StringComparer.Ordinal).ToArray();
                bool consistent=covered&&missing.Length==0&&unexpected.Length==0&&parentCount==0&&memberCount==0&&remainingOld.Length==0;
                report=new {status=consistent?"observed_type_shape_consistent":"type_shape_mismatch_observed",
                    inputsCovered=covered,baselineTypes=baseline.types.Length,modifiedTypes=modified.types.Length,
                    movedBaselineTypes=baseline.types.Count(t=>InSubtree(t.path)),
                    missingTypes=missing.Length,missingTypePaths=missing.Take(50),unexpectedTypes=unexpected.Length,unexpectedTypePaths=unexpected.Take(50),
                    remainingOldTypes=remainingOld.Length,remainingOldTypePaths=remainingOld.Take(50),
                    parentMismatches=parentCount,parentChanges=parents,memberInventoryMismatches=memberCount,memberChanges,
                    complete=false,safeToApply=false,workspaceWritesPerformed=false,
                    coverage="Bounded isolated whole-object-tree path projection, actual direct parent edges, own field declaration flags and procedure name/definition counts. Does not compare effective bindings, types of members, bodies, maps, macros or runtime semantics. Partial text candidates are never authorized by this report."};
                return true;
            },timeout.Token);
            if(!accepted)report=Report("stale","Workspace revision changed.");
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(OperationCanceledException){report=Report("incomplete","Isolated type move trial timed out.");}
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {report=Report("incomplete",e.Message);}
        finally
        {
            if(temporary is not null)
                try{temporary.Delete(true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
        var output=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(preview)!;
        output["semantic"]=JsonSerializer.SerializeToElement(report??Report("incomplete","No report."));
        return JsonSerializer.Serialize(output);
    }
}
