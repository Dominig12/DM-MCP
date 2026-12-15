using System.Text.Json;

internal sealed class ChangeJournal
{
    internal sealed record Entry(long revision,DateTimeOffset observedUtc,string kind,string? file,string? oldFile);
    private readonly Queue<Entry> entries=new();
    private const int Capacity=2048;
    private const int CharCapacity=512_000;
    private int chars;
    private long evictedThrough;
    internal void Add(long revision,string kind,string? file,string? oldFile)
    {
        entries.Enqueue(new(revision,DateTimeOffset.UtcNow,kind,file,oldFile));
        chars+=(file?.Length??0)+(oldFile?.Length??0)+kind.Length;
        while(entries.Count>Capacity||chars>CharCapacity)
        {
            var removed=entries.Dequeue();
            chars-=(removed.file?.Length??0)+(removed.oldFile?.Length??0)+removed.kind.Length;
            evictedThrough=removed.revision;
        }
    }
    internal (Entry[] Events,bool HistoryLost) Snapshot(long after,long through)
        =>(entries.Where(e=>e.revision>after&&e.revision<=through).ToArray(),after<evictedThrough);
    internal object Page(long after,long through,int limit)
    {
        var (matches,lost)=Snapshot(after,through);
        var page=new List<Entry>();
        int size=0;
        foreach(var entry in matches.Take(Math.Clamp(limit,1,100)))
        {
            size+=JsonSerializer.Serialize(entry).Length;
            if(size>80_000)break;
            page.Add(entry);
        }
        var cursor=page.Count==0?after:page[^1].revision;
        return new {after,through,nextAfter=cursor,hasMore=page.Count<matches.Length,
            oversizedItem=page.Count==0&&matches.Length>0,historyLost=lost,evictedThrough,retainedEvents=entries.Count,
            events=page,coverage="Bounded filesystem notifications, not a content diff. Duplicate events, missed notifications and manual invalidations are possible. Revision cursors are local to this host process."};
    }
}
