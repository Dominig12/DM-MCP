using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

// Separate, explicitly selected operator config. Never discover commands in
// the workspace or accept command-line arguments from an MCP caller.
internal sealed class ProjectTests
{
    internal sealed record Profile(string name,string executable,string[] arguments,int timeoutSeconds=300);
    private sealed record Configuration(Profile[] profiles);
    private readonly Workspace workspace;
    private readonly Lazy<Profile[]> profiles;
    private readonly bool configured;
    private static bool Enabled=>Environment.GetEnvironmentVariable("DM_MCP_ALLOW_TESTS")=="1";

    internal ProjectTests(Workspace workspace)
    {
        this.workspace=workspace;
        var path=Environment.GetEnvironmentVariable("DM_MCP_TEST_CONFIG");
        configured=!string.IsNullOrWhiteSpace(path);
        // Load once on first use; selecting a different file requires restart.
        var full=configured?Path.GetFullPath(path!):null;
        profiles=new(()=>full is null?[]:Read(full));
    }
    private Profile[] Read(string file)
    {
        var relative=Path.GetRelativePath(workspace.Root,file);
        if(relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!Path.IsPathRooted(relative))
            throw new ArgumentException("Test configuration must be outside the workspace.");
        for(FileSystemInfo? item=new FileInfo(file);item is not null;item=item is FileInfo fi?fi.Directory:((DirectoryInfo)item).Parent)
            if((item.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new ArgumentException("Linked test configuration paths are unsupported.");
        using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        const int max=64*1024;
        if(stream.Length>max)throw new ArgumentException("Test configuration exceeds 64 KiB.");
        var bytes=new byte[max+1];
        int length=0,n;
        while(length<bytes.Length&&(n=stream.Read(bytes,length,bytes.Length-length))>0)length+=n;
        if(length>max)throw new ArgumentException("Test configuration exceeds 64 KiB.");
        var config=JsonSerializer.Deserialize<Configuration>(bytes.AsSpan(0,length),new JsonSerializerOptions{
            UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,MaxDepth=8
        })??throw new ArgumentException("Invalid test configuration.");
        if(config.profiles is not {Length:>0 and <=16})throw new ArgumentException("Configure one to sixteen test profiles.");
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in config.profiles)
        {
            if(p is null||p.name is null||!Regex.IsMatch(p.name,@"\A[A-Za-z0-9_-]{1,64}\z")||!names.Add(p.name)||
                string.IsNullOrWhiteSpace(p.executable)||!Path.IsPathFullyQualified(p.executable)||
                !File.Exists(p.executable)||p.arguments is null||p.arguments.Length>64||
                p.arguments.Any(a=>a is null||a.Length>4096||a.Contains('\0'))||
                p.timeoutSeconds is <1 or >1800)
                throw new ArgumentException("Invalid or duplicate test profile; use an absolute executable and bounded literal arguments.");
        }
        return config.profiles;
    }
    internal string Info()
        =>JsonSerializer.Serialize(new {enabled=Enabled,configured,profiles=profiles.Value.Select(p=>new {p.name,p.timeoutSeconds}),
            coverage="Operator-defined trusted executables; exit-code convention only. No arbitrary MCP arguments, auto-discovery, runtime isolation or proof of test coverage."});

    internal Profile Select(string name)
    {
        if(!Enabled)throw new InvalidOperationException("Project tests disabled. Set DM_MCP_ALLOW_TESTS=1 explicitly.");
        return profiles.Value.FirstOrDefault(p=>p.name==name)
            ??throw new ArgumentException("Unknown configured test profile.");
    }

    internal async Task<string> Run(Profile profile,long revision,CancellationToken token)
    {
        if(!Enabled)throw new InvalidOperationException("Project tests disabled.");
        var started=Stopwatch.GetTimestamp();
        string Report(string status,string? reason,JsonElement? output=null)
            =>JsonSerializer.Serialize(new {profile=profile.name,status,reason,revision,currentRevision=workspace.CurrentRevision,
                elapsedMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds,output,
                coverage="Operator-configured process exit code and bounded stdout/stderr. No test discovery, assertions parsed, runtime isolation or complete source provenance."});
        if(workspace.CurrentRevision!=revision)return Report("stale","expected_revision_mismatch");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(profile.timeoutSeconds));
        try
        {
            using var doc=JsonDocument.Parse(await workspace.RunForRevision(profile.executable,profile.arguments,profile.timeoutSeconds,revision,timeout.Token));
            var output=doc.RootElement;
            if(output.TryGetProperty("error",out _))return Report("stale","workspace_changed_before_test",output);
            if(workspace.CurrentRevision!=revision)return Report("stale","workspace_changed_during_test",output);
            return output.GetProperty("exitCode").GetInt32()==0?Report("passed",null,output):Report("failed","nonzero_exit_code",output);
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        {
            return Report("timed_out","profile_timeout");
        }
    }
    internal Task<string> Run(string name,long? expectedRevision,CancellationToken token)
        =>Run(Select(name),expectedRevision??workspace.CurrentRevision,token);
}
