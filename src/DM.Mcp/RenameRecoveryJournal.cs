using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record RenameUndoFile(string file,string beforeSha256,string afterSha256,byte[] original);
internal sealed record RenameUndoReceipt(string id,string planId,RenameUndoFile[] files);
internal sealed record LegacyRenameUndoReceipt(string id,string planId,string file,string beforeSha256,string afterSha256,byte[] original);

// Opt-in write-ahead receipt in a trusted, operator-owned external directory.
// One slot per workspace; never silently replace an outstanding receipt.
internal sealed class RenameRecoveryJournal(Workspace workspace)
{
    internal const int MaxFiles=8, MaxOriginalBytes=16*1024*1024;
    private const int MaxBytes=24*1024*1024;
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private readonly string? configured=Environment.GetEnvironmentVariable("DM_MCP_REFACTOR_JOURNAL_DIR");
    internal bool Enabled=>!string.IsNullOrWhiteSpace(configured);
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool ValidHash(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit);
    private static void RejectLink(string file)
    {
        var info=new FileInfo(file);
        if(info.LinkTarget is not null||info.Exists&&(info.Attributes&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Linked recovery journal paths are unsupported.");
    }
    internal Lease? Open()
    {
        if(!Enabled)return null;
        var dir=Path.GetFullPath(configured!);
        var relative=Path.GetRelativePath(workspace.Root,dir);
        if(!Directory.Exists(dir)||(relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!Path.IsPathRooted(relative)))
            throw new ArgumentException("Recovery journal directory must exist and be outside the workspace.");
        for(var item=new DirectoryInfo(dir);item is not null;item=item.Parent)
            if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked recovery directory.");
        var root=Path.TrimEndingDirectorySeparator(workspace.Root);
        var key=OperatingSystem.IsWindows()?root.ToLowerInvariant():root;
        var path=Path.Combine(dir,"dm-mcp-rename-"+Hash(Encoding.UTF8.GetBytes(key))+".json");
        RejectLink(path+".lock");
        var mutex=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        return new Lease(workspace,root,path,mutex);
    }
    internal sealed class Lease(Workspace workspace,string root,string path,FileStream mutex):IDisposable
    {
        internal async Task<RenameUndoReceipt?> Load(CancellationToken token)
        {
            RejectLink(path);
            if(!File.Exists(path))return null;
            await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            if(stream.Length>MaxBytes)throw new IOException("Recovery journal exceeds size limit.");
            using var buffer=new MemoryStream();var chunk=new byte[65536];int n;
            while((n=await stream.ReadAsync(chunk.AsMemory(),token))>0)
            {
                if(buffer.Length+n>MaxBytes)throw new IOException("Recovery journal exceeds size limit.");
                buffer.Write(chunk,0,n);
            }
            try
            {
                using var doc=JsonDocument.Parse(buffer.ToArray(),new JsonDocumentOptions{MaxDepth=8});
                var envelope=doc.RootElement;
                var payload=envelope.GetProperty("payload");
                if(envelope.GetProperty("sha256").GetString()!=Hash(JsonSerializer.SerializeToUtf8Bytes(payload))||
                    payload.GetProperty("schema").GetInt32() is not (1 or 2)||!Paths.Equals(root,payload.GetProperty("root").GetString()))
                    throw new InvalidOperationException("Recovery journal checksum, schema or workspace mismatch.");
                RenameUndoReceipt? receipt;
                if(payload.GetProperty("schema").GetInt32()==1)
                {
                    var legacy=payload.GetProperty("receipt").Deserialize<LegacyRenameUndoReceipt>();
                    receipt=legacy is null?null:new(legacy.id,legacy.planId,[new(legacy.file,legacy.beforeSha256,legacy.afterSha256,legacy.original)]);
                }
                else receipt=payload.GetProperty("receipt").Deserialize<RenameUndoReceipt>();
                if(receipt is null||!Guid.TryParseExact(receipt.id,"N",out _)||!Guid.TryParseExact(receipt.planId,"N",out _)||
                    receipt.files is not {Length:>0 and <=MaxFiles})
                    throw new InvalidOperationException("Invalid recovery receipt.");
                var seen=new HashSet<string>(Paths);long total=0;
                foreach(var entry in receipt.files)
                {
                    if(entry is null||string.IsNullOrWhiteSpace(entry.file)||Path.IsPathRooted(entry.file)||!seen.Add(entry.file)||
                        entry.original is null||entry.original.Length>4*1024*1024||
                        !ValidHash(entry.beforeSha256)||!ValidHash(entry.afterSha256)||
                        entry.beforeSha256!=Hash(entry.original)||entry.beforeSha256==entry.afterSha256)
                        throw new InvalidOperationException("Invalid recovery file entry.");
                    total+=entry.original.Length;
                    if(total>MaxOriginalBytes)throw new InvalidOperationException("Recovery originals exceed limit.");
                    var full=RefactoringText.TransactionFile(workspace,entry.file,false);
                    if(!Paths.Equals(Path.GetRelativePath(workspace.Root,full).Replace('\\','/'),entry.file))
                        throw new InvalidOperationException("Invalid recovery source path.");
                }
                return receipt;
            }
            catch(Exception e) when(e is JsonException or KeyNotFoundException or FormatException or ArgumentException)
            {throw new InvalidOperationException("Invalid recovery journal.",e);}
        }

        internal async Task Save(RenameUndoReceipt receipt,CancellationToken token)
        {
            RejectLink(path);
            if(File.Exists(path))throw new InvalidOperationException("Outstanding recovery journal; inspect and explicitly discard or roll back first.");
            var payload=JsonSerializer.SerializeToElement(new {schema=2,root,receipt});
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {sha256=Hash(JsonSerializer.SerializeToUtf8Bytes(payload)),payload});
            if(bytes.Length>MaxBytes)throw new IOException("Recovery journal exceeds size limit.");
            var temp=path+".tmp";
            RejectLink(temp);
            // Only our fixed staging name under the exclusive workspace lock.
            File.Delete(temp);
            try
            {
                var options=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,Options=FileOptions.Asynchronous};
                if(!OperatingSystem.IsWindows())options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
                await using(var stream=new FileStream(temp,options))
                {
                    await stream.WriteAsync(bytes.AsMemory(),token);
                    await stream.FlushAsync(token);
                    stream.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp,path,false);
            }
            finally{try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
        }
        internal void Discard(){RejectLink(path);File.Delete(path);}
        public void Dispose()=>mutex.Dispose();
    }
}
