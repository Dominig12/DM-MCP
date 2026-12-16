using System.Security.Cryptography;
using System.Text;

// Shared byte-preserving text staging for host-generated refactoring
// plans. This layer knows nothing about semantic safety or write permission.
internal static class RefactoringText
{
    internal const int MaxBytes=4*1024*1024,MaxEdits=100;
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal sealed record TextEdit(int line,int startColumn,int endColumnExclusive,
        string expectedText,string newText,bool identifierOnly=false);
    // Transaction paths are deliberately restricted to source and map files.
    // Other refactoring callers retain their DM-only Read entry point.
    internal static string TransactionFile(Workspace workspace,string file,bool requireExisting=true)
    {
        var extension=Path.GetExtension(file).ToLowerInvariant();
        if(extension is not (".dm" or ".dmm"))throw new ArgumentException("Expected a DM or DMM transaction file.");
        if(Path.IsPathRooted(file))throw new ArgumentException("Expected a workspace-relative transaction file.");
        var full=workspace.FileInRoot(file,extension,requireExisting);
        var relative=Path.GetRelativePath(workspace.Root,full).Replace('\\','/');
        var comparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        if(!comparer.Equals(relative,file))throw new ArgumentException("Noncanonical transaction path.");
        RejectLinkedPath(full);
        return full;
    }
    internal static Task<byte[]> Read(Workspace workspace,string file,CancellationToken token)
        =>ReadFile(workspace.FileInRoot(file,".dm"),token);
    internal static Task<byte[]> ReadTransaction(Workspace workspace,string file,CancellationToken token)
        =>ReadFile(TransactionFile(workspace,file),token);
    internal static void RejectLinkedPath(string full)
    {
        for(FileSystemInfo? item=new FileInfo(full);item is not null;item=item is FileInfo fi?fi.Directory:((DirectoryInfo)item).Parent)
        {
            var exists=item is FileInfo file?file.Exists:((DirectoryInfo)item).Exists;
            if(item.LinkTarget is not null||(exists&&(item.Attributes&FileAttributes.ReparsePoint)!=0))
                throw new IOException("Linked source paths are unsupported.");
        }
    }
    private static async Task<byte[]> ReadFile(string full,CancellationToken token)
    {
        RejectLinkedPath(full);
        await using var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        if(stream.Length>MaxBytes)throw new IOException("Source exceeds 4 MiB limit.");
        using var buffer=new MemoryStream();
        var chunk=new byte[65536];int n;
        while((n=await stream.ReadAsync(chunk.AsMemory(),token))>0)
        {
            if(buffer.Length+n>MaxBytes)throw new IOException("Source exceeds 4 MiB limit.");
            buffer.Write(chunk,0,n);
        }
        return buffer.ToArray();
    }
    internal static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Identifier(char c)=>char.IsAsciiLetterOrDigit(c)||c=='_';

    private static (int start,int end) Range(string text,int[] starts,TextEdit edit)
    {
        if(edit.line<1||edit.line>starts.Length)throw new InvalidOperationException("Planned line is outside the file.");
        int start=starts[edit.line-1];
        // Preview strips a UTF-8 BOM and normalizes CRLF only for coordinates.
        // Keep the original text, BOM and all newline bytes in the dry run.
        if(edit.line==1&&text.StartsWith('\uFEFF'))start++;
        int end=edit.line<starts.Length?starts[edit.line]-1:text.Length;
        if(end>start&&text[end-1]=='\r'&&edit.line<starts.Length)end--;
        var line=text.AsSpan(start,end-start);
        foreach(var ch in line)if(!char.IsAscii(ch))throw new InvalidOperationException("Non-ASCII planned line.");
        int a=edit.startColumn-1,b=edit.endColumnExclusive-1;
        if(a<0||b<a||b>line.Length||b-a!=edit.expectedText.Length||
            !line[a..b].SequenceEqual(edit.expectedText.AsSpan())||
            (edit.identifierOnly&&((a>0&&Identifier(line[a-1]))||(b<line.Length&&Identifier(line[b])))))
            throw new InvalidOperationException("Planned source range no longer matches.");
        return(start+a,start+b);
    }
    internal static byte[] Apply(byte[] bytes,IEnumerable<TextEdit> edits)
    {
        if(bytes.Length>MaxBytes)throw new IOException("Source exceeds 4 MiB limit.");
        var selected=edits.Take(MaxEdits+1).ToArray();
        if(selected.Length is <1 or >MaxEdits)throw new ArgumentException("Expected 1..100 text edits.");
        foreach(var edit in selected)
        {
            if(edit.expectedText.Length>2048||edit.newText.Length>2048||
                !edit.expectedText.All(char.IsAscii)||!edit.newText.All(char.IsAscii)||
                edit.expectedText.IndexOfAny(['\r','\n','\0'])>=0||edit.newText.IndexOfAny(['\r','\n','\0'])>=0)
                throw new ArgumentException("Only bounded single-line ASCII replacement text is supported.");
            if(edit.identifierOnly&&(edit.expectedText.Length==0||edit.newText.Length==0||
                !edit.expectedText.All(Identifier)||!edit.newText.All(Identifier)))
                throw new ArgumentException("Identifier edit requires identifier text.");
        }
        var text=Utf8.GetString(bytes);
        var starts=new List<int>{0};
        for(int i=0;i<text.Length;i++)if(text[i]=='\n')starts.Add(i+1);
        var lines=starts.ToArray();
        var ranges=selected.Select(e=>(edit:e,range:Range(text,lines,e))).OrderByDescending(e=>e.range.start).ToArray();
        int boundary=text.Length;int? previousStart=null;
        var edited=new StringBuilder(text);
        foreach(var item in ranges)
        {
            // Equal starts are ambiguous even when one edit is an insertion.
            if(item.range.end>boundary||previousStart==item.range.start)throw new InvalidOperationException("Overlapping planned edits.");
            previousStart=item.range.start;boundary=item.range.start;
            edited.Remove(item.range.start,item.range.end-item.range.start).Insert(item.range.start,item.edit.newText);
        }
        var result=Utf8.GetBytes(edited.ToString());
        if(result.Length>MaxBytes+MaxEdits*2048)throw new IOException("Dry-run output exceeds limit.");
        return result;
    }
}
