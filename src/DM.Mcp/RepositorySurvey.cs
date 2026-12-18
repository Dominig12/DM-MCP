using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.FileSystemGlobbing;

public sealed record RepositoryRange(
    [property:JsonPropertyName("file")] string File,
    [property:JsonPropertyName("startLine")] int StartLine=1,
    [property:JsonPropertyName("count")] int Count=80);

// Shared per-pipeline budget. Charge bytes actually returned by the stream,
 // including files subsequently rejected as binary/invalid UTF-8.
internal sealed class SurveyReadBudget
{
    private readonly long limit;
    internal SurveyReadBudget(long limit){this.limit=limit;Remaining=limit;}
    internal long Remaining {get;private set;}
    internal long Used=>limit-Remaining;
    internal void Charge(int bytes)=>Remaining-=bytes;
}

// Live repository reads, independent of the semantic worker/revision.
// All paths are workspace-relative. No symlink traversal, arbitrary commands,
// binary decoding, or persistent index. Limits are explicit.
internal static class RepositorySurvey
{
    private const int MaxEntries=200_000, MaxFiles=40_000, MaxFileBytes=4*1024*1024;
    private const long MaxScanBytes=256L*1024*1024;
    private const int MaxLines=200_000, MaxOutputChars=60_000;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private static readonly HashSet<string> ExcludedDirectories=new(StringComparer.OrdinalIgnoreCase)
    {".git",".hg",".svn","node_modules",".vs",".idea","bin","obj",".cache"};
    private sealed record Entry(string File,long Bytes);
    private sealed record Inventory(List<Entry> Entries,int Examined,int Skipped,int Inaccessible,bool Truncated);
    private sealed record TextFile(string[] Lines,int Bytes);
    private sealed record CountRow(string Path,int Pattern,long Count);
    private sealed record MatchRow(string File,int Pattern,int Line,string Text,string[] Before,string[] After,bool ContextTruncated);
    private sealed record MatchAnchor(int Line,int Pattern);
    private sealed record RangeRow(string File,int StartLine,int EndLine,string[] Lines,MatchAnchor[] Matches,bool LinesTruncated);

    private static string Serialize(object result)=>JsonSerializer.Serialize(result,Json);
    private static string Relative(Workspace ws,string full)=>Path.GetRelativePath(ws.Root,full).Replace('\\','/');
    private static string Resolve(Workspace ws,string path)
    {
        if(string.IsNullOrWhiteSpace(path)||Path.IsPathRooted(path)||path.Length>2048)
            throw new ArgumentException("Expected a workspace-relative file.");
        var normalized=path.Replace('\\','/');
        if(normalized.Split('/').Any(s=>s is "" or "." or ".."||ExcludedDirectories.Contains(s)))
            throw new ArgumentException("Noncanonical or excluded repository path.");
        var full=Path.GetFullPath(normalized,ws.Root);
        var relative=Relative(ws,full);
        if(!string.Equals(relative,normalized,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new ArgumentException("Path outside workspace or noncanonical.");
        RefactoringText.RejectLinkedPath(full);
        return full;
    }
    internal static Matcher Globs(string[]? include,string[]? exclude)
    {
        var matcher=new Matcher(OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
        var patterns=include is {Length:>0}?include:new[]{"**/*"};
        if(patterns.Length>32||(exclude?.Length??0)>32)throw new ArgumentException("At most 32 include and 32 exclude globs.");
        foreach(var pattern in patterns.Concat(exclude??[]))
            if(string.IsNullOrWhiteSpace(pattern)||pattern.Length>256||Path.IsPathRooted(pattern)||pattern.Replace('\\','/').Split('/').Contains(".."))
                throw new ArgumentException("Invalid repository-relative glob.");
        foreach(var pattern in patterns)matcher.AddInclude(pattern.Replace('\\','/'));
        foreach(var pattern in exclude??[])matcher.AddExclude(pattern.Replace('\\','/'));
        return matcher;
    }
    private static Inventory Walk(Workspace ws,string[]? include,string[]? exclude,CancellationToken token)
    {
        var matcher=Globs(include,exclude);
        // Prune only explicit literal subtree excludes, never arbitrary wildcard rules.
        // This avoids spending the walk budget on excluded generated data.
        var excludedSubtrees=new HashSet<string>((exclude??[]).Select(p=>p.Replace('\\','/'))
            .Where(p=>p.EndsWith("/**",StringComparison.Ordinal)&&p[..^3].IndexOfAny(new[]{'*','?','[',']'})<0)
            .Select(p=>p[..^3]),OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        var entries=new List<Entry>();
        var pending=new Stack<string>();
        RefactoringText.RejectLinkedPath(ws.Root);
        pending.Push(ws.Root);
        int examined=0,skipped=0,inaccessible=0;
        bool truncated=false;
        var clock=Stopwatch.StartNew();
        while(pending.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach(var full in Directory.EnumerateFileSystemEntries(dir))
                {
                    token.ThrowIfCancellationRequested();
                    if(++examined>MaxEntries||clock.Elapsed.TotalSeconds>15){truncated=true;break;}
                    try
                    {
                        var attributes=File.GetAttributes(full);
                        if((attributes&FileAttributes.ReparsePoint)!=0){skipped++;continue;}
                        if((attributes&FileAttributes.Directory)!=0)
                        {
                            if(ExcludedDirectories.Contains(Path.GetFileName(full))||excludedSubtrees.Contains(Relative(ws,full)))skipped++;
                            else pending.Push(full);
                            continue;
                        }
                        var relative=Relative(ws,full);
                        if(!OperatingSystem.IsWindows()&&full.Contains('\\')){inaccessible++;continue;}
                        if(!matcher.Match(relative).HasMatches)continue;
                        if(entries.Count>=MaxFiles){truncated=true;break;}
                        entries.Add(new(relative,new FileInfo(full).Length));
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){inaccessible++;}
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){inaccessible++;}
            if(truncated)break;
        }
        entries.Sort((a,b)=>StringComparer.Ordinal.Compare(a.File,b.File));
        return new(entries,examined,skipped,inaccessible,truncated);
    }
    private static Inventory ExplicitFiles(Workspace ws,string[] files,CancellationToken token)
    {
        if(files.Length>16)throw new ArgumentException("At most 16 explicit search files.");
        var entries=new List<Entry>();
        int inaccessible=0;
        foreach(var file in files.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var full=Resolve(ws,file);
                entries.Add(new(Relative(ws,full),new FileInfo(full).Length));
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){inaccessible++;}
        }
        entries.Sort((a,b)=>StringComparer.Ordinal.Compare(a.File,b.File));
        return new(entries,files.Length,0,inaccessible,false);
    }
    private static string Group(string file,string groupBy)=>groupBy switch
    {
        "file"=>file,
        "directory"=>file.Contains('/')?file[..file.LastIndexOf('/')]:".",
        "topDirectory"=>file.Contains('/')?file[..file.IndexOf('/')]:".",
        _=>throw new ArgumentException("groupBy must be file, directory or topDirectory.")
    };
    private static object Page<T>(IReadOnlyList<T> rows,int offset,int limit)
    {
        int start=Math.Clamp(offset,0,rows.Count),chars=0;
        var items=new List<T>();
        foreach(var row in rows.Skip(start).Take(Math.Clamp(limit,1,500)))
        {
            int cost=Serialize(row!).Length;
            if(chars+cost>MaxOutputChars)break;
            chars+=cost;items.Add(row);
        }
        int end=start+items.Count;
        return new{total=rows.Count,offset=start,nextOffset=end>start&&end<rows.Count?(int?)end:null,
            oversizedItem=end==start&&start<rows.Count,items};
    }
    internal static string List(Workspace ws,string[]? include,string[]? exclude,string groupBy,int offset,int limit,CancellationToken token)
    {
        _=Group("test",groupBy);
        var inventory=Walk(ws,include,exclude,token);
        var rows=inventory.Entries.GroupBy(e=>Group(e.File,groupBy),StringComparer.Ordinal)
            .Select(g=>new{path=g.Key,files=g.Count(),bytes=g.Sum(e=>e.Bytes)}).OrderBy(g=>g.path,StringComparer.Ordinal).ToArray();
        return Serialize(new{groupBy,filesMatched=inventory.Entries.Count,inventory.Examined,inventory.Skipped,inventory.Inaccessible,
            complete=!inventory.Truncated&&inventory.Inaccessible==0,truncated=inventory.Truncated,entries=Page(rows,offset,limit),
            warning=inventory.Truncated||inventory.Inaccessible>0?"Incomplete inventory: file counts and byte totals are lower bounds. Narrow include/exclude globs (literal directory/** excludes skip subtrees); .gitignore is not evaluated.":null,
            coverage="Live workspace file inventory, not DME membership. Common metadata/dependency/build directories and links skipped; .gitignore is not evaluated. Directory groups contain matched files, not empty directories. No filesystem snapshot guarantee."});
    }
    private static async Task<TextFile> ReadText(string full,long maxBytes,CancellationToken token,SurveyReadBudget? budget=null)
    {
        RefactoringText.RejectLinkedPath(full);
        await using var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.ReadWrite,65536,true);
        if(stream.Length>maxBytes||budget is not null&&stream.Length>budget.Remaining)
            throw new IOException("File exceeds read byte limit.");
        using var buffer=new MemoryStream();
        var chunk=new byte[65536];
        while(true)
        {
            token.ThrowIfCancellationRequested();
            int requested=(int)Math.Min(chunk.Length,budget?.Remaining??chunk.Length);
            if(requested==0)
            {
                if(stream.Position<stream.Length)throw new IOException("Pipeline read budget exhausted.");
                break;
            }
            int n=await stream.ReadAsync(chunk.AsMemory(0,requested),token);
            if(n==0)break;
            budget?.Charge(n);
            if(buffer.Length+n>maxBytes)throw new IOException("File exceeds read byte limit.");
            buffer.Write(chunk,0,n);
        }
        var bytes=buffer.ToArray();
        if(bytes.AsSpan().IndexOf((byte)0)>=0)throw new InvalidDataException("Binary/NUL content is not supported.");
        var start=bytes.Length>=3&&bytes[0]==0xef&&bytes[1]==0xbb&&bytes[2]==0xbf?3:0;
        var text=Utf8.GetString(bytes,start,bytes.Length-start);
        int lineCount=0;
        foreach(char ch in text)if(ch=='\n'&&++lineCount>MaxLines)throw new IOException("File exceeds line count limit.");
        var lines=text.Length==0?Array.Empty<string>():text.Split('\n');
        if(text.EndsWith('\n'))lines=lines[..^1];
        for(int i=0;i<lines.Length;i++)if(lines[i].EndsWith('\r'))lines[i]=lines[i][..^1];
        return new(lines,bytes.Length);
    }
    private static string Clip(string line,int max)=>line.Length<=max?line:line[..max]+" [line truncated]";
    internal static async Task<string> Read(Workspace ws,string? file,int startLine,int count,RepositoryRange[]? ranges,string format,CancellationToken token,SurveyReadBudget? budget=null)
    {
        if(format is not ("text" or "json"))throw new ArgumentException("format must be text or json.");
        if(ranges is {Length:>0}&&file is not null)throw new ArgumentException("Specify file or ranges, not both.");
        var requests=ranges is {Length:>0}?ranges:new[]{new RepositoryRange(file??throw new ArgumentException("Missing file or ranges."),startLine,count)};
        if(requests.Length>16)throw new ArgumentException("At most 16 ranges.");
        var loaded=new Dictionary<string,TextFile>(StringComparer.Ordinal);
        var sections=new List<object>();
        var text=new StringBuilder();
        int remaining=MaxOutputChars;
        long bytes=0;
        bool truncated=false;
        foreach(var req in requests)
        {
            token.ThrowIfCancellationRequested();
            if(req.StartLine<1||req.Count<1||req.Count>400)throw new ArgumentException("startLine must be positive; count 1..400.");
            var full=Resolve(ws,req.File);
            if(!loaded.TryGetValue(full,out var source))
            {
                source=await ReadText(full,Math.Min(MaxFileBytes,16L*1024*1024-bytes),token,budget);
                bytes+=source.Bytes;loaded.Add(full,source);
            }
            var lines=new List<object>();
            bool linesTruncated=false;
            var path=Relative(ws,full);
            int next=Math.Min(req.StartLine-1,source.Lines.Length);
            int end=(int)Math.Min(source.Lines.Length,(long)next+req.Count);
            var heading=$"--- {path}:{req.StartLine} ---\n";
            if(remaining<heading.Length+256){truncated=true;break;}
            text.Append(heading);remaining-=heading.Length;
            for(;next<end;next++)
            {
                var value=Clip(source.Lines[next],4000);
                bool lineTruncated=source.Lines[next].Length>4000;
                var row=new{line=next+1,text=value,truncated=lineTruncated};
                var line=$"{next+1}: {value}\n";
                int cost=format=="json"?Serialize(row).Length+1:line.Length;
                if(cost>remaining-256){truncated=true;break;}
                remaining-=cost;lines.Add(row);text.Append(line);linesTruncated|=lineTruncated;
            }
            int? nextLine=next<source.Lines.Length?next+1:null;
            sections.Add(new{file=path,startLine=req.StartLine,totalLines=source.Lines.Length,nextLine,linesTruncated,lines});
            text.Append($"[nextLine: {nextLine?.ToString()??"EOF"}]\n");
            remaining-=64;
            if(truncated)break;
        }
        if(format=="text")
        {
            if(truncated)text.Append("[output truncated; request the remaining ranges]\n");
            return text.ToString();
        }
        return Serialize(new{sections,truncated,requestedRanges=requests.Length,returnedRanges=sections.Count,
            coverage="Live UTF-8 reads; line endings normalized for display. Repeated ranges reuse a file within this call."});
    }
    // Expand selected matches against the exact per-file buffer used for regex matching.
    // Merge adjacent/overlapping ranges only while the result stays within both caps.
    private static bool AddRange(List<RangeRow> ranges,TextFile source,string file,int index,int pattern,int before,int after,ref int chars)
    {
        int start=Math.Max(0,index-before),end=Math.Min(source.Lines.Length-1,index+after);
        var previous=ranges.Count==0?null:ranges[^1];
        bool merge=previous is not null&&previous.File==file&&start<=previous.EndLine&&
            Math.Max(previous.EndLine-1,end)-(previous.StartLine-1)+1<=400;
        if(!merge&&ranges.Count>=16)return false;
        int previousCost=0;
        var anchor=new MatchAnchor(index+1,pattern);
        MatchAnchor[] anchors=[anchor];
        if(merge)
        {
            start=previous!.StartLine-1;
            end=Math.Max(end,previous.EndLine-1);
            previousCost=Serialize(previous).Length;
            anchors=[..previous.Matches,anchor];
        }
        var original=source.Lines.AsSpan(start,end-start+1);
        var lines=new string[original.Length];
        bool clipped=false;
        for(int i=0;i<original.Length;i++)
        {
            lines[i]=Clip(original[i],4000);
            clipped|=original[i].Length>4000;
        }
        var candidate=new RangeRow(file,start+1,end+1,lines,anchors,clipped);
        int cost=Serialize(candidate).Length;
        if(chars-previousCost+cost>MaxOutputChars)return false;
        chars=chars-previousCost+cost;
        if(merge)ranges[^1]=candidate;
        else ranges.Add(candidate);
        return true;
    }
    internal static async Task<string> Search(Workspace ws,string[] patterns,string[]? include,string[]? exclude,string mode,string groupBy,string sort,bool ignoreCase,int context,int offset,int limit,CancellationToken token,int rangeBefore=10,int rangeAfter=30,string[]? files=null,SurveyReadBudget? budget=null)
    {
        if(patterns is null||patterns.Length is <1 or >8||patterns.Any(p=>string.IsNullOrEmpty(p)||p.Length>512))
            throw new ArgumentException("Specify 1..8 nonempty regex patterns, max 512 characters each.");
        if(mode is not ("count" or "matches" or "ranges")||sort is not ("count" or "path"))throw new ArgumentException("Invalid mode or sort.");
        if(mode=="ranges"&&(rangeBefore<0||rangeBefore>100||rangeAfter<0||rangeAfter>100))
            throw new ArgumentException("rangeBefore and rangeAfter must be 0..100.");
        _=Group("test",groupBy);
        if(mode!="count"&&sort=="count")sort="path";
        context=Math.Clamp(context,0,5);
        var regex=new Regex[patterns.Length];
        for(int p=0;p<patterns.Length;p++)
        {
            try{regex[p]=new Regex(patterns[p],RegexOptions.CultureInvariant|(ignoreCase?RegexOptions.IgnoreCase:RegexOptions.None),TimeSpan.FromMilliseconds(50));}
            catch(RegexParseException e){throw new ArgumentException($"patterns[{p}]: invalid regex at offset {e.Offset} ({e.Error}): {e.Message}",e);}
        }
        if(files is not null&&(include is not null||exclude is not null))throw new ArgumentException("Explicit files cannot be combined with globs.");
        var inventory=files is null?Walk(ws,include,exclude,token):ExplicitFiles(ws,files,token);
        var counts=new Dictionary<(string,int),long>();
        var totals=new long[patterns.Length];
        var matches=new List<MatchRow>();
        var ranges=new List<RangeRow>();
        int representedMatches=0;
        var clock=Stopwatch.StartNew();
        int filesRead=0,skippedText=0,matchedFiles=0,timeouts=0,matchChars=0;
        long bytes=0,matchTotal=0;
        bool truncated=inventory.Truncated,stop=false,outputCapped=false;
        int skip=Math.Max(0,offset),take=Math.Clamp(limit,1,mode=="ranges"?100:500);
        foreach(var entry in inventory.Entries)
        {
            token.ThrowIfCancellationRequested();
            if(clock.Elapsed.TotalSeconds>25||bytes>=MaxScanBytes||budget?.Remaining==0){truncated=true;break;}
            if(entry.Bytes>MaxFileBytes){skippedText++;continue;}
            if(entry.Bytes>MaxScanBytes-bytes||budget is not null&&entry.Bytes>budget.Remaining){truncated=true;break;}
            TextFile source;
            // Charge attempted bytes even for invalid UTF-8 or binary files.
            bytes+=entry.Bytes;
            try{source=await ReadText(Resolve(ws,entry.File),Math.Min(MaxFileBytes,MaxScanBytes-bytes+entry.Bytes),token,budget);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException){skippedText++;continue;}
            bytes+=Math.Max(0,source.Bytes-entry.Bytes);
            filesRead++;
            bool fileMatched=false;
            var group=Group(entry.File,groupBy);
            for(int i=0;i<source.Lines.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                if(clock.Elapsed.TotalSeconds>25){truncated=stop=true;break;}
                for(int p=0;p<regex.Length;p++)
                {
                    bool hit;
                    try{hit=regex[p].IsMatch(source.Lines[i]);}
                    catch(RegexMatchTimeoutException){timeouts++;truncated=stop=true;break;}
                    if(!hit)continue;
                    fileMatched=true;totals[p]++;
                    var key=(group,p);
                    counts[key]=counts.GetValueOrDefault(key)+1;
                    long ordinal=matchTotal++;
                    if(mode=="ranges")
                    {
                        if(ordinal<skip||representedMatches>=take||outputCapped)continue;
                        if(AddRange(ranges,source,entry.File,i,p,rangeBefore,rangeAfter,ref matchChars))
                            representedMatches++;
                        else outputCapped=true;
                        continue;
                    }
                    if(mode!="matches"||ordinal<skip||matches.Count>=take||outputCapped)continue;
                    string[] before=source.Lines.Skip(Math.Max(0,i-context)).Take(Math.Min(i,context)).Select(s=>Clip(s,1000)).ToArray();
                    string[] after=source.Lines.Skip(i+1).Take(context).Select(s=>Clip(s,1000)).ToArray();
                    var row=new MatchRow(entry.File,p,i+1,Clip(source.Lines[i],2000),before,after,
                        source.Lines[i].Length>2000||source.Lines.Skip(Math.Max(0,i-context)).Take(Math.Min(i,context)).Concat(source.Lines.Skip(i+1).Take(context)).Any(s=>s.Length>1000));
                    int cost=Serialize(row).Length;
                    if(matchChars+cost>MaxOutputChars){outputCapped=true;continue;}
                    matchChars+=cost;matches.Add(row);
                }
                if(stop)break;
            }
            if(fileMatched)matchedFiles++;
            if(stop)break;
        }
        var rows=counts.Select(v=>new CountRow(v.Key.Item1,v.Key.Item2,v.Value));
        var ordered=sort=="count"?rows.OrderByDescending(v=>v.Count).ThenBy(v=>v.Path,StringComparer.Ordinal).ThenBy(v=>v.Pattern):
            rows.OrderBy(v=>v.Path,StringComparer.Ordinal).ThenBy(v=>v.Pattern);
        var end=(long)skip+matches.Count;
        var rangeEnd=(long)skip+representedMatches;
        object results=mode switch
        {
            "count"=>Page(ordered.ToArray(),offset,limit),
            "ranges"=>new{total=matchTotal,offset=Math.Min((long)skip,matchTotal),
                nextOffset=rangeEnd<matchTotal&&representedMatches>0?(long?)rangeEnd:null,
                oversizedItem=representedMatches==0&&skip<matchTotal,
                representedMatches,rangeBefore,rangeAfter,items=ranges},
            _=>new{total=matchTotal,offset=Math.Min((long)skip,matchTotal),nextOffset=end<matchTotal&&matches.Count>0?(long?)end:null,oversizedItem=matches.Count==0&&skip<matchTotal,items=matches}
        };
        bool incomplete=truncated||skippedText>0||inventory.Inaccessible>0;
        return Serialize(new{mode,groupBy,sort,patterns,
            scope=files is null?"globs":"explicit_files",effectiveInclude=files is null?(include is {Length:>0}?include:new[]{"**/*"}):null,
            effectiveExclude=files is null?exclude:null,
            warning=incomplete?"Incomplete search: counts are lower bounds, including zero matches. Narrow globs or exclude unsuitable files; do not conclude absence.":null,
            patternTotals=totals,matchedFiles,filesRead,filesMatchedByGlob=inventory.Entries.Count,
            skippedText,scanBytes=bytes,regexTimeouts=timeouts,inventory.Examined,inventory.Skipped,inventory.Inaccessible,
            truncated,complete=!incomplete,countsAreLowerBounds=incomplete,
            results,coverage="Counts matching lines per regex, not individual occurrences. Matches ordered by path, line and pattern index. Context before/after is adjacent source lines. Ranges mode expands selected matches from the same per-file read, merges adjacent/overlapping windows, and pages by represented match ordinal (not range count). UTF-8 only; common directories and links excluded, .gitignore not evaluated. Live reads, not a transactional snapshot."});
    }
    internal static async Task<string> Git(Workspace ws,string operation,bool staged,bool stat,string? file,CancellationToken token)
    {
        if(operation is not ("status" or "diff"))throw new ArgumentException("operation must be status or diff.");
        var executable=ws.Tool("git","DM_MCP_GIT");
        var common=new[]{"--no-pager","--no-optional-locks","--literal-pathspecs","-c","core.fsmonitor=false","-c","core.untrackedCache=false"};
        var rootResult=await ws.Run(executable,common.Concat(new[]{"rev-parse","--show-toplevel"}),15,token);
        using var doc=JsonDocument.Parse(rootResult);
        if(doc.RootElement.GetProperty("exitCode").GetInt32()!=0)return rootResult;
        var root=doc.RootElement.GetProperty("stdout").GetString()!.TrimEnd('\r','\n');
        if(!Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(ws.Root)),
            OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new ArgumentException("Workspace root must be the Git worktree root.");
        var args=common.ToList();
        if(operation=="status")args.AddRange(new[]{"status","--porcelain=v1","--untracked-files=normal","--ignore-submodules=all","--no-renames"});
        else
        {
            args.AddRange(new[]{"diff","--no-ext-diff","--no-textconv","--no-color","--no-renames","--ignore-submodules=all"});
            if(staged)args.Add("--cached");
            if(stat)args.Add("--stat");
        }
        args.Add("--");
        if(file is not null)args.Add(Relative(ws,Resolve(ws,file)));
        return await ws.Run(executable,args,30,token);
    }
}
