using System.Text.RegularExpressions;

// Parse common BYOND runtime log conventions, without treating text as an
// authoritative stack trace. All retained source text stays untrusted data.
internal static class RuntimeIncidents
{
    internal sealed record Line(long sequence,DateTimeOffset observedUtc,string stream,string text,bool truncated);
    internal sealed record Frame(long sequence,string procedure,string? file,int? line,string evidence);
    internal sealed record Incident(long sequence,DateTimeOffset observedUtc,string stream,string message,
        string? sourceFile,int? sourceLine,Frame[] frames,Line[] context,bool contextTruncated);
    private static readonly Regex Header=new(
        @"(?:^|\]\s*)(?:runtime error|runtime error in [^:]+):\s*(?<message>.+)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.Compiled);
    private static readonly Regex Source=new(
        @"(?:^|\s)source file:\s*(?<file>[^,\r\n]+?)(?:,|:)\s*(?<line>\d+)\s*$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.Compiled);
    private static readonly Regex ProcPath=new(
        @"(?<![A-Za-z0-9_/])(?<path>/(?:[A-Za-z_][A-Za-z0-9_]*/)*[A-Za-z_][A-Za-z0-9_]*)(?=\s*(?:\(|\)|:|$))",RegexOptions.CultureInvariant|RegexOptions.Compiled);
    private static readonly Regex FileLine=new(
        @"\((?<file>[^()\r\n]+?\.dm):(?<line>\d+)\)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.Compiled);
    private static readonly Regex ProcLabel=new(@"^\s*proc name:\s*(?<name>[^(\r\n]+)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.Compiled);
    private static int? Number(Group g)=>int.TryParse(g.Value,out int n)&&n>0?n:null;
    internal static Incident[] Parse(Line[] lines)
    {
        var incidents=new List<Incident>();
        // Associate context with the next error in the SAME stream only.
        // A separate stdout/stderr reader cannot establish global emission order.
        foreach(var stream in lines.GroupBy(l=>l.stream))
        {
            var ordered=stream.ToArray();
            for(int i=0;i<ordered.Length;i++)
            {
                var h=Header.Match(ordered[i].text);
                if(!h.Success)continue;
                var context=new List<Line>();
                var frames=new List<Frame>();
                string? sourceFile=null;
                int? sourceLine=null;
                bool truncated=ordered[i].truncated;
                int j=i+1;
                for(;j<ordered.Length&&j<=i+32;j++)
                {
                    var item=ordered[j];
                    if(Header.IsMatch(item.text))break;
                    context.Add(item);
                    truncated|=item.truncated;
                    var source=Source.Match(item.text);
                    if(source.Success){sourceFile=source.Groups["file"].Value.Trim();sourceLine=Number(source.Groups["line"]);continue;}
                    var label=ProcLabel.Match(item.text);
                    var path=ProcPath.Match(item.text);
                    // Ignore arbitrary slash strings on object/source metadata.
                    if(!label.Success && !item.text.Contains('('))continue;
                    var proc=path.Success?path.Groups["path"].Value:label.Success?label.Groups["name"].Value.Trim():null;
                    if(string.IsNullOrEmpty(proc))continue;
                    if(frames.Count>=16){truncated=true;continue;}
                    var file=FileLine.Match(item.text);
                    frames.Add(new Frame(item.sequence,proc,file.Success?file.Groups["file"].Value.Trim():null,
                        file.Success?Number(file.Groups["line"]):null,label.Success?"proc_label":"stack_candidate"));
                }
                truncated|=j<ordered.Length&&!Header.IsMatch(ordered[j].text);
                // The separate source file line is a hint for the reported proc.
                if(frames.Count>0&&frames[0].evidence=="proc_label"&&frames[0].file is null&&sourceFile is not null)
                    frames[0]=frames[0] with {file=sourceFile,line=sourceLine};
                var head=ordered[i];
                incidents.Add(new(head.sequence,head.observedUtc,head.stream,h.Groups["message"].Value,
                    sourceFile,sourceLine,frames.ToArray(),context.ToArray(),truncated));
            }
        }
        return incidents.OrderBy(i=>i.sequence).ToArray();
    }
    internal static object Summary(Incident incident)=>new {incident.sequence,incident.observedUtc,incident.stream,
        incident.message,incident.sourceFile,incident.sourceLine,incident.frames,incident.contextTruncated,
        contextLines=incident.context.Length};
    internal const string Coverage="Heuristic same-stream context (up to 32 following lines, 16 frame candidates). Adjacent unrelated output may be included; interleaved or delayed stack output and unrecognized formats may be missed. Not a complete runtime stack.";
}
