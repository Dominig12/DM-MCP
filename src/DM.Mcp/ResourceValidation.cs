using System.Text.Json;

internal static class ResourceValidation
{
    private static object Probe(Workspace workspace, string root, string resource)
    {
        try
        {
            // DM literal paths are not OS-absolute paths. Do not follow links
            // or probe parent paths outside the explicitly selected roots.
            var normalized = resource.Replace('\\','/');
            if (normalized.Length == 0 || normalized.StartsWith('/') || normalized.Contains(':') ||
                normalized.Split('/').Any(s=>s==".." || s=="."))
                return new { root, status="unsupported_path", file=(string?)null };
            var full = Path.GetFullPath(normalized,root);
            var rel = Path.GetRelativePath(workspace.Root,full);
            if (Path.IsPathRooted(rel) || rel==".." || rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                return new { root, status="outside_workspace", file=(string?)null };
            var current=workspace.Root;
            foreach(var component in rel.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))
            {
                current=Path.Combine(current,component);
                if (!File.Exists(current) && !Directory.Exists(current))
                    return new { root,status="not_found",file=(string?)null };
                if ((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                    return new { root,status="linked_path",file=(string?)null };
            }
            return new { root,status=File.Exists(full)?"found":"not_file",file=File.Exists(full)?rel.Replace('\\','/') : null };
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new {root,status="unavailable",file=(string?)null}; }
    }
    internal static async Task<string> Paths(Workspace workspace,string query,int offset,int limit,long? expectedRevision,CancellationToken token)
    {
        using var analysis=JsonDocument.Parse(await workspace.Graph("resource_names","",query,false,offset,limit,token,expectedRevision:expectedRevision));
        var result=analysis.RootElement;
        if(result.TryGetProperty("error",out _)) return result.GetRawText();
        var comparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var roots=new[]{workspace.Root,Path.GetDirectoryName(workspace.Dme())!}.Distinct(comparer).ToArray();
        var page=result.GetProperty("resources");
        var items=page.GetProperty("items").EnumerateArray().Select(v=>{
            token.ThrowIfCancellationRequested();
            var path=v.GetProperty("resource").GetString()!;
            var probes=roots.Select(root=>Probe(workspace,root,path)).ToArray();
            return new {resource=path,referenceCount=v.GetProperty("referenceCount"),probes};
        }).ToArray();
        return JsonSerializer.Serialize(new {query,revision=result.GetProperty("revision"),partial=result.GetProperty("partial"),
            parseErrors=result.GetProperty("parseErrors"),roots,index=result.GetProperty("index"),
            resources=new {total=page.GetProperty("total"),offset=page.GetProperty("offset"),nextOffset=page.GetProperty("nextOffset"),oversizedItem=page.GetProperty("oversizedItem"),items},
            coverage="Filesystem probes only, relative to workspace root and active DME directory. FILE_DIR, compiler search paths, case folding on case-sensitive systems and runtime paths are not resolved. Not found is not proof of a compiler error."});
    }
    internal static async Task<string> IconState(Workspace workspace,string file,string state,CancellationToken token)
    {
        using var answer=JsonDocument.Parse(await ResourceQueries.Run(workspace,file,".dmi",new {method="icon_states",query=state,exact=true,offset=0,limit=20},token));
        var result=answer.RootElement;
        if(result.TryGetProperty("error",out _)) return result.GetRawText();
        var states=result.GetProperty("states");
        var matches=states.GetProperty("total").GetInt32();
        return JsonSerializer.Serialize(new {file,state,sha256=result.GetProperty("sha256"),
            status=result.GetProperty("stateCount").GetInt32()==0?"no_state_metadata":matches==0?"not_found":matches>1?"ambiguous":"found",
            matches,layoutValid=result.GetProperty("layoutValid"),states,
            coverage="Exact case-sensitive DMI metadata match, including empty state names and duplicates. No runtime fallback or icon inheritance evaluation."});
    }
}
