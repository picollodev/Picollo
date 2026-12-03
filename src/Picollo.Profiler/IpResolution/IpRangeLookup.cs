using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Picollo.Internal.Collections;

namespace Picollo.Profiler.IpResolution;

internal class IpRangeLookup<T> where T : class, IWithRanges, IWithHitCount
{
    private readonly Lock _lock = new();
    private volatile MapTree<ulong, (ulong Length, T Owner)> _root = MapTree<ulong, (ulong Length, T Owner)>.Empty;

    public int Count => _root.Size();

    public bool TryFind(ulong ip, [NotNullWhen(true)] out T? value)
    {
        ref var entry = ref _root.TryFindRefOrNullRef(ip, Lookup.LE, out ulong start);
        if (!Unsafe.IsNullRef(ref entry) && ip - start < entry.Length)
        {
            value = entry.Owner;
            return true;
        }

        value = null;
        return false;
    }

    public bool TryFindRange(ulong ip, out (ulong Start, ulong Length, T Owner) entry)
    {
        ref var found = ref _root.TryFindRefOrNullRef(ip, Lookup.LE, out ulong start);
        if (!Unsafe.IsNullRef(ref found) && ip - start < found.Length)
        {
            entry = (start, found.Length, found.Owner);
            return true;
        }

        entry = default;
        return false;
    }

    public void AddOrReplaceRange(IpRange range, T value)
    {
        lock (_lock)
            _root = ReplaceRange(_root, range, value);
    }

    public void AddOrReplaceRanges(T value)
    {
        lock (_lock)
        {
            var updated = _root;
            foreach (IpRange range in value.Ranges)
                updated = ReplaceRange(updated, range, value);

            _root = updated;
        }
    }

    private static MapTree<ulong, (ulong Length, T Owner)> ReplaceRange(
        MapTree<ulong, (ulong Length, T Owner)> previous, IpRange range, T value)
    {
        if (range.Size == 0)
            return previous;

        bool found = previous.TryFind(range.Start, Lookup.LE, out var entry);
        if (!found || entry.Key + entry.Value.Length <= range.Start)
            found = previous.TryFind(range.Start, Lookup.GE, out entry);

        var updated = previous;
        var pending = range;
        for (; found && entry.Key < range.EndExclusive; found = previous.TryFind(entry.Key, Lookup.GT, out entry))
        {
            var existing = new IpRange(entry.Key, entry.Value.Length);
            var owner = entry.Value.Owner;

            if (range.IsStale)
            {
                var (gap, remainder) = pending.SubtractRange(existing);
                if (gap.Size > 0)
                    updated = updated.Add(gap.Start, (gap.Size, value));
                if (remainder.Size == 0)
                    return updated;
                pending = remainder;
                continue;
            }

            if (existing == range && ReferenceEquals(owner, value))
                return previous;

            updated = updated.Remove(entry.Key);
            var (before, after) = existing.SubtractRange(range);
            if (before.Size > 0)
                updated = updated.Add(before.Start, (before.Size, owner));
            if (after.Size > 0)
                updated = updated.Add(after.Start, (after.Size, owner));
        }

        return updated.Add(pending.Start, (pending.Size, value));
    }

    public void Evict(T owner)
    {
        lock (_lock)
        {
            var updated = _root;
            foreach (IpRange range in owner.Ranges)
            {
                // Cached fragments start inside the original range, even after a split.
                ulong end = range.EndExclusive;
                while (end > range.Start && updated.TryFind(end, Lookup.LT, out var entry) && entry.Key >= range.Start)
                {
                    if (ReferenceEquals(entry.Value.Owner, owner))
                        updated = updated.Remove(entry.Key);
                    end = entry.Key;
                }
            }

            _root = updated;
        }
    }
}
