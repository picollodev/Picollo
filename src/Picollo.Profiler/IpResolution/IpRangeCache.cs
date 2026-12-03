using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Picollo.Profiler.IpResolution;

internal class IpRangeCache<T> where T : class, IWithRanges, IWithHitCount
{
    // The big problem is not lookup time but copying of array-based sorted collections on startup
    // So there is a tree that accommodates inserts well and a front cache for hottest methods 

    // TODO Do optimizations later, at least measure. Or just clean up the hot cache comments.
    
    private volatile ImmutableSortedSet<IpRange<T>> _coldCache = ImmutableSortedSet<IpRange<T>>.Empty;
    // private PriorityQueue<T, long>? _hotQueue;
    // private List<IpRange<T>>? _hotCache;
    // private List<IpRange<T>>? _hotCacheStandby0;
    // private List<IpRange<T>>? _hotCacheStandby1; // Used only when the hot cache is dropped
    // private long _hotHit;
    // private long _hotMiss;


    public int Count => _coldCache.Count;
    
    private readonly Lock _lock = new();

    // public IpRangeCache(int hotCacheSize = 0)
    // {
    //     
    //     // if (hotCacheSize > 0)
    //     // {
    //     //     hotCacheSize = Math.Min(hotCacheSize, 4096);
    //     //     _hotQueue = new PriorityQueue<T, long>(hotCacheSize);
    //     //     _hotCache = new List<IpRange<T>>(hotCacheSize);
    //     //     _hotCacheStandby0 = new List<IpRange<T>>(hotCacheSize);
    //     // }
    // }

    // private void DropHotCache()
    // {
    //     if (_hotQueue is null)
    //         return;
    //
    //     while (true)
    //     {
    //         var hotCache = _hotCache;
    //         var existing = Interlocked.CompareExchange(ref _hotCache, null, hotCache);
    //         if (ReferenceEquals(hotCache, existing))
    //             break;
    //     }
    // }

    public bool TryFind(ulong ip, [NotNullWhen(true)] out T? value)
    {
        // List<IpRange<T>>? hotCache = _hotCache;

        // if (hotCache is not null)
        // {
        //     int index = hotCache.BinarySearch(IpRange<T>.Needle(ip));
        //     if (index >= 0)
        //     {
        //         _hotHit++;
        //         value = hotCache[index].Value;
        //         return true;
        //     }
        // }

        if (TryFindRange(ip, out var actualValue))
        {
            // _hotMiss++;
            value = actualValue.Owner;
            return true;
        }

        value = null;
        return false;
    }

    public bool TryFindRange(ulong ip, out (ulong Start, ulong Length, T Owner) entry)
    {
        if (_coldCache.TryGetValue(IpRange<T>.Needle(ip), out var found))
        {
            entry = (found.Start, found.Size, found.Value);
            return true;
        }

        entry = default;
        return false;
    }

    public void AddOrReplaceRange(IpRange range, T value)
    {
        lock (_lock)
            _coldCache = ReplaceRange(_coldCache, range, value);
    }

    /// <summary>
    /// Replace the covered addresses with the incoming ranges. Stale ranges cannot displace live ones.
    /// </summary>
    public void AddOrReplaceRanges(T value)
    {
        lock (_lock)
        {
            // DropHotCache();
            var updated = _coldCache;
            foreach (IpRange range in value.Ranges)
                updated = ReplaceRange(updated, range, value);

            _coldCache = updated;
        }
    }

    private static ImmutableSortedSet<IpRange<T>> ReplaceRange(ImmutableSortedSet<IpRange<T>> previous, IpRange range, T value)
    {
        if (range.Size == 0)
            return previous;

        int index = previous.IndexOf(IpRange<T>.Needle(range.Start));
        // A miss gives the insertion point. A range starting in a gap can still cover later entries.
        if (index < 0)
            index = ~index;

        var updated = previous;
        var pending = range;
        for (; index < previous.Count; index++)
        {
            var existing = previous[index];
            if (existing.Start >= range.EndExclusive)
                break;

            if (existing.Range == range && ReferenceEquals(existing.Value, value) &&
                existing.Range.Flags == range.Flags && existing.Range.Generation == range.Generation)
                return previous;

            // Do not replace non-stale range with a stale one.
            if (range.IsStale && !existing.Range.IsStale)
            {
                var (beforeLiveRange, afterLiveRange) = pending.SubtractRange(existing.Range);
                if (beforeLiveRange.Size > 0)
                    updated = updated.Add(new IpRange<T>(beforeLiveRange, value));
                pending = afterLiveRange;
                continue;
            }

            // Console.WriteLine($"Replaced a range {existing.Range}/{existing.Value} with {range}/{value}");
            updated = updated.Remove(existing);
            var (before, after) = existing.SubtractRange(range);
            if (before.Size > 0)
                updated = updated.Add(before);
            if (after.Size > 0)
                updated = updated.Add(after);
        }

        if (pending.Size > 0)
            updated = updated.Add(new IpRange<T>(pending, value));
        return updated;
    }
}