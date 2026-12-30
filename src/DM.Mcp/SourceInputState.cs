using System.Text.Json;

// A bounded metadata witness over the parser's actual input registry. This is
// independent of asynchronous watcher delivery and also covers external inputs.
// It is not a byte snapshot: preserved size/timestamps require explicit refresh.
internal sealed class SourceInputState
{
    internal const int MaxFiles=50_000, MaxPathChars=2_000_000;
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private sealed record Stamp(bool Exists,bool Directory,long Length,long Modified,long Created);
    private readonly Dictionary<string,Stamp> inputs;
    internal int Count=>inputs.Count;
    internal int ExternalCount {get;}
    private SourceInputState(Dictionary<string,Stamp> inputs,string root)
    {
        this.inputs=inputs;
        ExternalCount=inputs.Keys.Count(path=>!SemanticSourceSnapshot.Inside(root,path));
    }
    private static Stamp Read(string path)
    {
        var info=new FileInfo(path);
        info.Refresh();
        var attributes=info.Attributes;
        if(attributes==(FileAttributes)(-1))return new(false,false,0,0,0);
        var directory=(attributes&FileAttributes.Directory)!=0;
        return new(true,directory,directory?0:info.Length,info.LastWriteTimeUtc.Ticks,info.CreationTimeUtc.Ticks);
    }
    internal static SourceInputState Capture(JsonElement initialization,string root,CancellationToken token)
    {
        if(!initialization.TryGetProperty("inputManifestVersion",out var version)||version.GetInt32()!=1||
            !initialization.TryGetProperty("inputFilesComplete",out var complete)||complete.ValueKind!=JsonValueKind.True||
            !initialization.TryGetProperty("inputFiles",out var files)||files.ValueKind!=JsonValueKind.Array||
            files.GetArrayLength() is <1 or >MaxFiles)
            throw new InvalidDataException("Native semantic worker input manifest is missing, incomplete or obsolete; rebuild host and worker together.");
        var result=new Dictionary<string,Stamp>(Paths);int chars=0;
        foreach(var value in files.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if(value.ValueKind!=JsonValueKind.String||value.GetString() is not {Length:>0} path||
                path.Length>32768||(chars+=path.Length)>MaxPathChars)
                throw new InvalidDataException("Native semantic worker input paths exceed bounds or are invalid.");
            var full=Path.GetFullPath(path,root);
            result.TryAdd(full,Read(full));
        }
        // Host DME selection reads this file even for a nested environment;
        // the native parser only knows the selected DME's sibling config.
        var selectionConfig=Path.Combine(root,"SpacemanDMM.toml");
        if(result.TryAdd(selectionConfig,Read(selectionConfig)))chars+=selectionConfig.Length;
        if(result.Count>MaxFiles||chars>MaxPathChars)
            throw new InvalidDataException("Observed source inputs exceed the host file/path limit.");
        return new(result,root);
    }
    internal SourceInputState Recapture(string root,CancellationToken token)
    {
        var result=new Dictionary<string,Stamp>(Paths);
        foreach(var path in inputs.Keys){token.ThrowIfCancellationRequested();result.Add(path,Read(path));}
        return new(result,root);
    }
    internal string[] Changed(CancellationToken token)
    {
        var changed=new List<string>();
        foreach(var (path,stamp) in inputs)
        {
            token.ThrowIfCancellationRequested();
            if(stamp!=Read(path))changed.Add(path);
        }
        changed.Sort(StringComparer.Ordinal);return changed.ToArray();
    }
    // Compare only previously known inputs when a new parse discovers more.
    // First discovery cannot attest what bytes were read during that parse.
    internal string[] ChangedSince(SourceInputState before)
        =>inputs.Where(pair=>before.inputs.TryGetValue(pair.Key,out var prior)&&prior!=pair.Value)
            .Select(pair=>pair.Key).OrderBy(path=>path,StringComparer.Ordinal).ToArray();
    internal bool Contains(string path)=>inputs.ContainsKey(path);
}
