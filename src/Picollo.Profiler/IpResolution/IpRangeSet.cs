using System;

namespace Picollo.Profiler.IpResolution;

public struct IpRangeSet
{
    private IpRange[]? _ranges;
    private volatile int _count;

    public readonly int Count => _count;

    public readonly bool Contains(IpRange range) => Ranges.Contains(range);

    public readonly bool Contains(ulong ip)
    {
        foreach (IpRange ipRange in Ranges)
        {
            if (ipRange.Contains(ip))
                return true;
        }

        return false;
    }

    public readonly ReadOnlySpan<IpRange> Ranges
    {
        get
        {
            // Read the published count before the backing array, which may have just grown.
            int count = _count;
            return _ranges.AsSpan(0, count);
        }
    }

    public readonly IpRange FirstRange
    {
        get
        {
            var ranges = Ranges;
            return ranges.IsEmpty ? default : ranges[0];
        }
    }

    public readonly int ImpliedCount
    {
        get
        {
            var count = 0;
            foreach (IpRange range in Ranges)
            {
                count += range.IsImplied ? 1 : 0;
            }

            return count;
        }
    }

    /// <summary>
    /// Marks existing ranges not present in new ranges as stale, add new ranges that are not already present.
    /// </summary>
    /// <returns>Number of ranges added</returns>
    public int Update(params ReadOnlySpan<IpRange> newRanges)
    {
        int oldSize = _count;
        var ranges = _ranges.AsSpan(0, oldSize);

        var skipCount = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            var range = ranges[i];
            if (newRanges.Contains(range))
            {
                skipCount++;
                if (range.IsStale)
                    ranges[i] = range.WithFlags(range.Flags & ~IpRange.IpRangeFlags.Stale);
            }
            else if (!range.IsImplied)
            {
                ranges[i] = range.WithFlags(range.Flags | IpRange.IpRangeFlags.Stale);
            }
        }

        int candidateItems = newRanges.Length - skipCount;
        if (candidateItems <= 0)
            return 0;

        uint generation = oldSize > 0 ? ranges[oldSize - 1].Generation + 1 : 0u;
        int required = oldSize + candidateItems;
        int capacity = _ranges?.Length ?? 0;
        if (required > capacity)
        {
            capacity = Math.Max(1, capacity);
            while (capacity < required)
                capacity = checked(capacity * 2);
            Array.Resize(ref _ranges, capacity);
        }

        ranges = _ranges.AsSpan();
        int idx = oldSize;
        for (int i = 0; i < newRanges.Length; i++)
        {
            // Stale is per owner, clean just in case, it's a new range for this owner.
            IpRange newRange = newRanges[i].WithFlags(newRanges[i].Flags & ~IpRange.IpRangeFlags.Stale);
            if (ranges[..idx].Contains(newRange))
                continue;

            ranges[idx++] = newRange.IsImplied
                ? newRange.WithGeneration(0) // Many implied ranges can increase generation above max 15.
                : newRange.WithGeneration(generation);
        }

        _count = idx;
        return idx - oldSize;
    }
}