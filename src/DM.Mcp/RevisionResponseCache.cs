using Microsoft.Extensions.Caching.Memory;

// Worker-lifetime cache; Workspace still owns revision checks, gate and
// invalidation. Size is a conservative character charge, not measured RAM.
internal sealed class RevisionResponseCache<T> : IDisposable
{
    internal const int Budget = 2_000_000;
    internal const int MaxEntries = 128;
    private const int MinimumCharge = Budget / MaxEntries;
    private readonly MemoryCache cache = new(new MemoryCacheOptions
    {
        SizeLimit = Budget,
        TrackStatistics = true,
        CompactionPercentage = 0.25
    });

    internal int Count => cache.Count;
    internal long ChargedChars => cache.GetCurrentStatistics()?.CurrentEstimatedSize ?? 0;
    internal bool TryGetValue(string key,out T value)
    {
        if(cache.TryGetValue(key,out object? item)&&item is T typed)
        {
            value=typed;
            return true;
        }
        value=default!;
        return false;
    }

    internal void Store(string key,T value,int valueChars)
    {
        long chars=(long)key.Length+valueChars;
        if(chars>Budget/2)return;
        // A minimum charge gives both the character budget and count limit
        // without maintaining a second dictionary or custom eviction policy.
        cache.Set(key,value,new MemoryCacheEntryOptions
        {
            Size=Math.Max(MinimumCharge,chars)
        });
    }

    internal void Clear()=>cache.Clear();
    public void Dispose()=>cache.Dispose();
}
