using System;
using NUnit.Framework;
using Shouldly;
using Picollo.Profiler.IpResolution;

namespace Picollo.Profiler.Tests.IpResolution;

[TestFixture]
public class IpRangeLookupTests
{
    private sealed class Module(string name, ulong start, ulong end)
        : ResolvedModule(name, name, new IpRange(start, end - start), isKernel: false)
    {
        public override bool IsNative => true;
    }

    [Test]
    public void ReplacementSpanningTwoOwnersPreservesBothTails()
    {
        var cache = new IpRangeLookup<Module>();
        var first = new Module("first", 100, 200);
        var second = new Module("second", 200, 300);
        var replacement = new Module("replacement", 150, 250);
        cache.AddOrReplaceRanges(first);
        cache.AddOrReplaceRanges(second);
        cache.AddOrReplaceRanges(replacement);

        AssertOwner(cache, 149, first);
        AssertOwner(cache, 150, replacement);
        AssertOwner(cache, 200, replacement);
        AssertOwner(cache, 249, replacement);
        AssertOwner(cache, 250, second);
        AssertOwner(cache, 299, second);
        cache.TryFind(300, out _).ShouldBeFalse();

        cache.TryFindRange(149, out var left).ShouldBeTrue();
        left.ShouldBe((100UL, 50UL, first));
        cache.TryFindRange(250, out var right).ShouldBeTrue();
        right.ShouldBe((250UL, 50UL, second));
    }

    [Test]
    public void ReplacementStartingInAGapOverwritesTheCoveredPrefix()
    {
        var cache = new IpRangeLookup<Module>();
        var original = new Module("original", 200, 300);
        var replacement = new Module("replacement", 150, 250);
        cache.AddOrReplaceRanges(original);
        cache.AddOrReplaceRanges(replacement);

        cache.TryFind(149, out _).ShouldBeFalse();
        AssertOwner(cache, 150, replacement);
        AssertOwner(cache, 199, replacement);
        AssertOwner(cache, 200, replacement);
        AssertOwner(cache, 249, replacement);
        AssertOwner(cache, 250, original);
    }

    [Test]
    public void ReloadAtTheSameAddressUsesTheLatestInstance()
    {
        var cache = new IpRangeLookup<Module>();
        var original = new Module("libcoreclr.so", 100, 200);
        var reloaded = new Module("libcoreclr.so", 100, 200);
        cache.AddOrReplaceRanges(original);
        cache.AddOrReplaceRanges(reloaded);

        AssertOwner(cache, 100, reloaded);
        AssertOwner(cache, 199, reloaded);
    }

    [Test]
    public void StaleRangeFillsGapsOnBothSidesOfALiveRange()
    {
        var cache = new IpRangeLookup<Module>();
        var live = new Module("live", 150, 200);
        var stale = new Module("stale", 100, 250);
        stale.IpRangeSet.Update(); // Its original range is absent from the latest update.
        cache.AddOrReplaceRanges(live);
        cache.AddOrReplaceRanges(stale);

        AssertOwner(cache, 149, stale);
        AssertOwner(cache, 150, live);
        AssertOwner(cache, 199, live);
        AssertOwner(cache, 200, stale);
        AssertOwner(cache, 249, stale);
        cache.TryFind(250, out _).ShouldBeFalse();
    }

    private static void AssertOwner(IpRangeLookup<Module> cache, ulong ip, Module expected)
    {
        cache.TryFind(ip, out var owner).ShouldBeTrue($"No range contains IP {ip}");
        owner.ShouldBeSameAs(expected, $"Unexpected owner at IP {ip}");
    }

    [Test]
    public void RepeatedReplacementsMatchLastOwnerAtEveryAddress()
    {
        var cache = new IpRangeLookup<Module>();
        var expected = new Module?[32];
        (int Start, int End)[] updates = [(4, 24), (8, 20), (12, 16), (24, 28), (6, 26), (0, 10), (5, 30)];
        foreach (var (start, end) in updates)
        {
            var owner = new Module($"[{start},{end})", (ulong)start, (ulong)end);
            cache.AddOrReplaceRanges(owner);
            Array.Fill(expected, owner, start, end - start);

            for (int ip = 0; ip < expected.Length; ip++)
            {
                bool found = cache.TryFind((ulong)ip, out var actual);
                string context = $"IP {ip} after inserting {owner.ModuleName}";
                found.ShouldBe(expected[ip] is not null, context);
                actual.ShouldBeSameAs(expected[ip], context);
            }
        }
    }

    [Test]
    public void EvictionRemovesBothFragmentsAndPreservesTheReplacementAndNeighbor()
    {
        var cache = new IpRangeLookup<Module>();
        var original = new Module("original", 100, 200);
        var replacement = new Module("replacement", 125, 175);
        var neighbor = new Module("neighbor", 200, 201);
        cache.AddOrReplaceRanges(original);
        cache.AddOrReplaceRanges(replacement);
        cache.AddOrReplaceRanges(neighbor);

        cache.Evict(original);

        cache.Count.ShouldBe(2);
        cache.TryFind(100, out _).ShouldBeFalse();
        cache.TryFind(124, out _).ShouldBeFalse();
        AssertOwner(cache, 125, replacement);
        AssertOwner(cache, 174, replacement);
        cache.TryFind(175, out _).ShouldBeFalse();
        cache.TryFind(199, out _).ShouldBeFalse();
        AssertOwner(cache, 200, neighbor);
    }

    [Test]
    public void EvictionRemovesStaleAndLiveRangesAndCanBeRepeated()
    {
        var cache = new IpRangeLookup<Module>();
        var owner = new Module("owner", 0, 1);
        owner.IpRangeSet.Update(new IpRange(100, 10)); // The first range is now stale.
        cache.AddOrReplaceRanges(owner);
        AssertOwner(cache, 0, owner);
        AssertOwner(cache, 100, owner);

        cache.Evict(owner);
        cache.Count.ShouldBe(0);

        cache.Evict(owner);
        cache.Count.ShouldBe(0);
    }

    [Test]
    public void EvictingReplacedInstancePreservesEqualReloadedInstance()
    {
        var cache = new IpRangeLookup<Module>();
        var original = new Module("libcoreclr.so", 100, 200);
        var reloaded = new Module("libcoreclr.so", 100, 200);
        cache.AddOrReplaceRanges(original);
        cache.AddOrReplaceRanges(reloaded);

        cache.Evict(original);

        AssertOwner(cache, 100, reloaded);
        AssertOwner(cache, 199, reloaded);
    }

    [Test]
    public void FirstStaleRangeKeepsOverlap()
    {
        var cache = new IpRangeLookup<Module>();
        var first = new Module("first", 100, 200);
        var second = new Module("second", 150, 250);
        first.IpRangeSet.Update();
        second.IpRangeSet.Update();
        cache.AddOrReplaceRanges(first);
        cache.AddOrReplaceRanges(second);

        AssertOwner(cache, 150, first);
        AssertOwner(cache, 199, first);
        AssertOwner(cache, 200, second);
        AssertOwner(cache, 249, second);
        cache.TryFind(250, out _).ShouldBeFalse();
    }
}
