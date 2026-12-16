using System.Security.Cryptography;
using System.Text.Json;

// Shared bounded isolated semantic input capture. Not an OS sandbox.
internal static class SemanticSourceSnapshot
{
    internal sealed record Source(string file,string sha256,long bytes);
    private const int MaxFiles=4096,MaxFileBytes=8*1024*1024,MaxEntries=50_000;
    private const long MaxTotalBytes=64L*1024*1024;
    internal static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    internal static readonly HashSet<string> Extensions=new(StringComparer.OrdinalIgnoreCase)
        {".dm",".dme",".dmm",".dmf",".dms",".dmp",".toml"};
    internal static readonly HashSet<string> Vcs=new(StringComparer.OrdinalIgnoreCase){".git",".hg",".svn"};
    internal static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static bool Inside(string root,string full)
    {
        var relative=Path.GetRelativePath(root,full);
        return relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!Path.IsPathRooted(relative);
    }
    internal static string Relative(string root,string full)
        =>Path.GetRelativePath(root,full).Replace('\\','/');
    internal static async Task<Source[]> Scan(string root,string? copy,CancellationToken token)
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
    internal static async Task<string> WorkerHash(string executable,CancellationToken token)
    {
        await using var stream=new FileStream(executable,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,token));
    }
    internal static string Fingerprint(Source[] sources,string dme,string executable,string workerHash)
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
}
