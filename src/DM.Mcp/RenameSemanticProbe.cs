using System.Security.Cryptography;
using System.Text.Json;

// Optional, bounded experiment. Only selected tokens are compared; this
// is not a compiler sandbox or a proof of whole-program equivalence.
internal static class RenameSemanticProbe
{
    internal sealed record Edit(int id,string file,int line,int column,int endColumnExclusive,int replacementLength);
    private sealed record Source(string file,string sha256,long bytes);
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
    private static async Task<Observation> Parse(Workspace workspace,string executable,string copy,string dme,Edit[] edits,bool after,CancellationToken token)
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
        foreach(var edit in edits)
        {
            token.ThrowIfCancellationRequested();
            // Rename changes token width, but never introduces newlines.
            var column=edit.column+(after?edits.Where(e=>Paths.Equals(e.file,edit.file)&&e.line==edit.line&&e.column<edit.column)
                .Sum(e=>e.replacementLength-(e.endColumnExclusive-e.column)):0);
            var answer=await graph.Query(new {method="native_definition",path=Path.Combine(copy,edit.file),
                name=JsonSerializer.Serialize(new {line=edit.line,column}),offset=0,limit=1},token);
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
        Dictionary<string,string> expected,Dictionary<string,byte[]> proposed,Edit[] edits,CancellationToken token)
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
                var sources=await Scan(workspace.Root,copy,ct);
                var manifest=sources.ToDictionary(s=>s.file,Paths);
                if(expected.Any(e=>!manifest.TryGetValue(e.Key,out var source)||source.sha256!=e.Value))
                {report=Report("stale","Copied source does not match the reviewed plan.");return true;}
                var baseline=await Parse(workspace,executable,copy,dme,edits,false,ct);
                foreach(var e in proposed)
                    await File.WriteAllBytesAsync(Path.Combine(copy,e.Key),e.Value,ct);
                var modified=await Parse(workspace,executable,copy,dme,edits,true,ct);
                var final=await Scan(workspace.Root,null,ct);
                if(workspace.CurrentRevision!=revision||!sources.SequenceEqual(final))
                {report=Report("stale","Workspace sources changed during isolated validation.");return true;}
                var baselineById=baseline.bindings.ToDictionary(b=>b.id);
                var modifiedById=modified.bindings.ToDictionary(b=>b.id);
                var comparisons=edits.Select(e=>{
                    baselineById.TryGetValue(e.id,out var before);
                    modifiedById.TryGetValue(e.id,out var after);
                    var beforeMatches=before?.symbolId==expectedId;
                    var afterMatches=after?.symbolId is not null&&after.name==newName&&after.kind==before?.kind;
                    return new {editId=e.id,e.file,e.line,e.column,before,after,beforeMatchesPlan=beforeMatches,afterMatchesNameAndKind=afterMatches};
                }).ToArray();
                var groups=modified.bindings.Where(b=>b.symbolId is not null).Select(b=>b.symbolId).Distinct(StringComparer.Ordinal).Count();
                var mismatches=comparisons.Count(c=>!c.beforeMatchesPlan||!c.afterMatchesNameAndKind);
                var inputsMatch=new HashSet<string>(baseline.inputs,Paths).SetEquals(modified.inputs);
                var inputsCovered=baseline.external==0&&modified.external==0&&baseline.unresolved==0&&modified.unresolved==0
                    &&baseline.inputs.All(manifest.ContainsKey)&&modified.inputs.All(manifest.ContainsKey)
                    &&baseline.inputs.Length>0&&inputsMatch;
                var status=!inputsCovered||baseline.fatal||baseline.errors>0||baseline.annotationErrors>0?"incomplete":
                    modified.fatal||modified.errors>0?"modified_parse_errors":
                    mismatches>0||groups>1?"binding_mismatch_observed":
                    modified.annotationErrors>0?"incomplete":"selected_bindings_consistent";
                report=new {status,complete=false,workspaceWritesPerformed=false,sourceFiles=sources.Length,
                    sourceBytes=sources.Sum(s=>s.bytes),baseline=new {baseline.fatal,baseline.errors,baseline.annotationErrors,observedInputs=baseline.inputs.Length,baseline.external,baseline.unresolved},
                    modified=new {modified.fatal,modified.errors,modified.annotationErrors,observedInputs=modified.inputs.Length,modified.external,modified.unresolved},
                    inputsMatch,inputsCovered,bindingMismatches=mismatches,afterBindingGroups=groups,items=comparisons,
                    coverage="Two native parses in a temporary source copy; no OS sandbox, compiler or execution. Only selected token identities, name/kind and after-group consistency are checked, not declaration correspondence, unchanged references, all resources or runtime equivalence. Does not authorize writes."};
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
