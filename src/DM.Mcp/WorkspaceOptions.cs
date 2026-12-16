using System.Text.Json;
using System.Text.Json.Serialization;

// Explicit operator-selected configuration; never execute commands from it.
internal sealed class WorkspaceOptions
{
    internal sealed class Settings
    {
        public Settings() { }
        public string? Root { get; set; }
        public string? Dme { get; set; }
        public int? MaxIndexAgeSeconds { get; set; }
        public int? EditSettleMilliseconds { get; set; }
        public string? DefaultBuildProfile { get; set; }
        public string? NavigationBackend { get; set; }
        public string? SemanticResidency { get; set; }
        public int? SnapshotHashConcurrency { get; set; }
    }
    public string Root { get; }
    public string? Dme { get; }
    public int MaxIndexAgeSeconds { get; }
    public int EditSettleMilliseconds { get; }
    public string? DefaultBuildProfile { get; }
    public string? ConfigFile { get; }
    public string NavigationBackend { get; private init; } = "native";
    public string SemanticResidency { get; private init; } = "single";
    public int SnapshotHashConcurrency { get; private init; } = 4;
    private WorkspaceOptions(string root, string? dme, int age, int settle, string? profile, string? file)
    {
        Root=root; Dme=dme; MaxIndexAgeSeconds=age; EditSettleMilliseconds=settle;
        DefaultBuildProfile=profile; ConfigFile=file;
    }
    private static string? Env(string name)
    {
        var value=Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)?null:value;
    }
    private static int IntOption(string env, int? configured, int fallback, int min, int max)
    {
        var raw=Env(env);
        var value=raw is null?configured??fallback:int.TryParse(raw,out var parsed)?parsed:
            throw new ArgumentException(env+" must be an integer.");
        if(value<min||value>max)throw new ArgumentOutOfRangeException(env,$"Expected {min}..{max}.");
        return value;
    }
    public static WorkspaceOptions Load()
    {
        var file=Env("DM_MCP_CONFIG");
        var settings=new Settings();
        var baseDir=Directory.GetCurrentDirectory();
        if(file is not null)
        {
            file=Path.GetFullPath(file);
            var info=new FileInfo(file);
            if(info.Length>64*1024)throw new ArgumentException("DM_MCP_CONFIG exceeds 64 KiB.");
            settings=JsonSerializer.Deserialize<Settings>(File.ReadAllText(file),new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive=true,
                UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
                ReadCommentHandling=JsonCommentHandling.Skip
            })??throw new ArgumentException("Expected a JSON configuration object.");
            baseDir=Path.GetDirectoryName(file)!;
        }
        var envRoot=Env("DM_MCP_ROOT");
        var root=envRoot is not null?Path.GetFullPath(envRoot):
            Path.GetFullPath(string.IsNullOrWhiteSpace(settings.Root)?".":settings.Root,baseDir);
        if(!Directory.Exists(root))throw new DirectoryNotFoundException("DM-MCP workspace not found: "+root);
        var dme=Env("DM_MCP_DME")??settings.Dme;
        var age=IntOption("DM_MCP_INDEX_MAX_AGE_SECONDS",settings.MaxIndexAgeSeconds,300,30,3600);
        var settle=IntOption("DM_MCP_EDIT_SETTLE_MS",settings.EditSettleMilliseconds,120,0,1000);
        var profile=Env("DM_MCP_BUILD_PROFILE")??settings.DefaultBuildProfile;
        var navigation=(Env("DM_MCP_NAVIGATION_BACKEND")??settings.NavigationBackend??"native").ToLowerInvariant();
        var residency=(Env("DM_MCP_SEMANTIC_RESIDENCY")??settings.SemanticResidency??"single").ToLowerInvariant();
        if(navigation is not ("lsp" or "native"))throw new ArgumentException("Navigation backend must be lsp or native.");
        if(residency is not ("dual" or "single"))throw new ArgumentException("Semantic residency must be dual or single.");
        var hashConcurrency=IntOption("DM_MCP_SNAPSHOT_HASH_CONCURRENCY",settings.SnapshotHashConcurrency,Math.Min(4,Environment.ProcessorCount),1,8);
        return new(root,dme,age,settle,profile,file){NavigationBackend=navigation,SemanticResidency=residency,SnapshotHashConcurrency=hashConcurrency};
    }
}
