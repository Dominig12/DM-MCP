using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

internal sealed record DmeSelection(string? SelectedDme,string Source,string[] Candidates,string? Error,
    bool CandidatesTruncated=false,bool DiscoveryTruncated=false)
{
    internal const string Recovery = "Set DM_MCP_DME (or dme in DM_MCP_CONFIG), or set the root environment string in SpacemanDMM.toml to an existing workspace-relative .dme file.";

    internal static DmeSelection Inspect(Workspace workspace)
    {
        const int maxRootFiles=10_000,maxCandidates=100;
        var rootFiles=Directory.EnumerateFiles(workspace.Root,"*",SearchOption.TopDirectoryOnly).Take(maxRootFiles+1).ToArray();
        var discoveryTruncated=rootFiles.Length>maxRootFiles;
        var discovered=rootFiles.Take(maxRootFiles)
            .Where(p=>Path.GetExtension(p).Equals(".dme",StringComparison.OrdinalIgnoreCase))
            .Select(p=>Path.GetFileName(p)).OrderBy(p=>p,StringComparer.Ordinal).ToArray();
        var candidates=discovered.Take(maxCandidates).ToArray();
        DmeSelection Result(string? path,string source,string? error)=>
            new(path,source,candidates,error,discovered.Length>maxCandidates||discoveryTruncated,discoveryTruncated);
        DmeSelection Select(string path,string source)
        {
            try
            {
                var full=workspace.FileInRoot(path,".dme");
                return Result(Path.GetRelativePath(workspace.Root,full).Replace('\\','/'),source,null);
            }
            catch(Exception e) when(e is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return Result(null,source,"Cannot select DME from "+source+": "+e.Message);
            }
        }
        if(!string.IsNullOrWhiteSpace(workspace.Options.Dme))return Select(workspace.Options.Dme,"explicit");
        var config=Path.Combine(workspace.Root,"SpacemanDMM.toml");
        if(File.Exists(config))
        {
            try
            {
                if((File.GetAttributes(config)&FileAttributes.ReparsePoint)!=0)
                    throw new InvalidDataException("SpacemanDMM.toml must not be a link.");
                const int maxBytes=64*1024;
                using var stream=new FileStream(config,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                var bytes=new byte[maxBytes+1];
                var length=0;
                while(length<bytes.Length)
                {
                    var read=stream.Read(bytes,length,bytes.Length-length);
                    if(read==0)break;
                    length+=read;
                }
                if(length>maxBytes)throw new InvalidDataException("SpacemanDMM.toml exceeds 64 KiB.");
                var text=new UTF8Encoding(false,true).GetString(bytes,0,length);
                if(text.StartsWith('\uFEFF'))text=text[1..];
                var table=TomlSerializer.Deserialize<TomlTable>(text,new TomlSerializerOptions{MaxDepth=64});
                if(table is not null&&table.TryGetValue("environment",out var environment))
                {
                    if(environment is not string path||string.IsNullOrWhiteSpace(path))
                        throw new InvalidDataException("SpacemanDMM.toml environment must be a nonempty string.");
                    return Select(path,"spacemandmm_config");
                }
            }
            catch(Exception e) when(e is TomlException or InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                return Result(null,"spacemandmm_config","Cannot read DME selection from SpacemanDMM.toml: "+e.Message);
            }
        }
        if(discoveryTruncated)return Result(null,"discovery_limited","Root DME discovery exceeded 10,000 files; automatic selection cannot establish uniqueness.");
        return candidates.Length switch
        {
            1=>Select(candidates[0],"automatic_root_discovery"),
            0=>Result(null,"not_found","No root .dme file and no configured environment."),
            _=>Result(null,"ambiguous","Multiple root .dme files require an explicit selection: "+string.Join(", ",candidates.Take(20))+(candidates.Length>20?", …":""))
        };
    }
}

internal sealed class DmeSelectionException(DmeSelection selection) : InvalidOperationException(selection.Error+" "+DmeSelection.Recovery)
{
    internal DmeSelection Selection { get; } = selection;
    internal string ToJson()=>JsonSerializer.Serialize(new {error=Message,code="dme_selection_failed",
        candidates=Selection.Candidates,candidatesTruncated=Selection.CandidatesTruncated,discoveryTruncated=Selection.DiscoveryTruncated,
        selection=Selection.Source,recovery=DmeSelection.Recovery});
}
