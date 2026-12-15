using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class ReferenceShardStore(Workspace workspace)
{
    private const int Schema=1, MaxBytes=16*1024*1024, MaxFiles=8;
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
        return(Path.Combine(dir,"dm-mcp-references-"+Hash(Encoding.UTF8.GetBytes(key))+".json"),dme);
    }
    private static void RejectLink(string path)
    {
        if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new ArgumentException("Linked cache files are unsupported.");
    }
    private async Task<Stored?> Load(string path,string dme,CancellationToken token)
    {
        if(!File.Exists(path))return null;
        RejectLink(path);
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
    private static object Identity(Stored stored)=>new {
        id=stored.id,bytes=stored.bytes,
        fingerprint=stored.payload.GetProperty("fingerprint").GetString(),
        createdUtc=stored.payload.GetProperty("createdUtc").GetString(),
        allObservedFilesHashed=stored.payload.GetProperty("allObservedFilesHashed").GetBoolean(),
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
    private string[] SelectFiles(string[] files)
    {
        if(files is null||files.Length==0||files.Length>MaxFiles)throw new ArgumentException("Select one to eight DM files.");
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Reference cache requires native navigation.");
        var selected=files.Select(f=>workspace.FileInRoot(f,".dm")).Distinct(Paths).OrderBy(f=>f,StringComparer.Ordinal).ToArray();
        foreach(var file in selected)
            for(FileSystemInfo? item=new FileInfo(file);item is not null;item=item is FileInfo fi?fi.Directory:((DirectoryInfo)item).Parent)
                if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new ArgumentException("Linked capture inputs are unsupported.");
        return selected;
    }
    internal async Task<string> ValidateAndWarm(string expectedBundleId,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(expectedBundleId))throw new ArgumentException("Supply the saved bundle ID.");
        await control.WaitAsync(token);
        try
        {
            var (path,dme)=Location();
            var stored=await Load(path,dme,token)??throw new InvalidOperationException("No saved reference bundle.");
            if(stored.id!=expectedBundleId)throw new InvalidOperationException("Bundle differs; inspect its current ID.");
            var expected=stored.payload.GetProperty("shards");
            var selected=SelectFiles(expected.EnumerateArray().Select(s=>s.GetProperty("file").GetString()!).ToArray());
            if(selected.Length!=expected.GetArrayLength())throw new InvalidOperationException("Duplicate saved shard paths.");
            if(!stored.payload.GetProperty("allObservedFilesHashed").GetBoolean())
                return JsonSerializer.Serialize(new {status="incomplete_saved_inputs",bundleId=stored.id,workerAdopted=false,semanticReuseAllowed=false});
            using var observation=JsonDocument.Parse(await workspace.Snapshots.SemanticFingerprint(
                stored.payload.GetProperty("fingerprint").GetString(),0,1,token,selected,expected));
            var observed=observation.RootElement;
            if(observed.TryGetProperty("error",out var error))
                return JsonSerializer.Serialize(new {status="fingerprint_mismatch",bundleId=stored.id,
                    fingerprint=observed.GetProperty("fingerprint").GetString(),revision=observed.GetProperty("revision").GetInt64(),
                    workerAdopted=false,semanticReuseAllowed=false,error=error.GetString()});
            var adopted=observed.GetProperty("canAdoptVerifiedWorker").GetBoolean();
            var rowsMatch=observed.GetProperty("bundleRowsMatch").GetBoolean();
            return JsonSerializer.Serialize(new {status=adopted?"verified_and_warmed":!rowsMatch?"shard_mismatch":"coverage_or_residency_limit",
                bundleId=stored.id,fingerprint=observed.GetProperty("fingerprint").GetString(),
                revision=observed.GetProperty("revision").GetInt64(),rowsMatch,
                retainedShards=observed.GetProperty("retainedShards").GetInt32(),workerAdopted=adopted,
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
            var payload=JsonSerializer.SerializeToElement(new {
                schema=Schema,root=Path.TrimEndingDirectorySeparator(workspace.Root),dme,createdUtc=DateTimeOffset.UtcNow,
                fingerprint=observed.GetProperty("fingerprint").GetString(),
                analyzerSha256=observed.GetProperty("analyzerSha256").GetString(),
                sourceFingerprint=observed.GetProperty("sourceFingerprint").GetString(),
                dependencyFingerprint=observed.GetProperty("dependencyFingerprint").GetString(),
                allObservedFilesHashed=observed.GetProperty("allObservedFilesHashed").GetBoolean(),
                externalObservedFiles=observed.GetProperty("externalObservedFiles").GetInt32(),
                untrackedObservedFiles=observed.GetProperty("untrackedObservedFiles").GetInt32(),
                unresolvedObservedFiles=observed.GetProperty("unresolvedObservedFiles").GetInt32(),
                shards=observed.GetProperty("capturedShards"),semanticReuseAllowed=false});
            var id=Hash(JsonSerializer.SerializeToUtf8Bytes(payload));
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {sha256=id,payload});
            if(bytes.Length>MaxBytes)throw new InvalidOperationException("Reference bundle exceeds 16 MiB.");
            var lockPath=path+".lock";
            RejectLink(lockPath);
            await using var handle=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if((await Load(path,dme,token))?.id!=previous?.id)throw new InvalidOperationException("Bundle changed during capture.");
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
            return JsonSerializer.Serialize(new {bundle=Identity(new(id,payload,bytes.Length)),revision,semanticReuseAllowed=false});
        }
        finally{control.Release();}
    }
}
