using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Shouldly;
using Picollo.Profiler.IpResolution;
using Picollo.Profiling;
using Picollo.Profiling.Messages;

namespace Picollo.Profiler.Tests;

[TestFixture]
public class SampleCollectorTests
{
    private sealed class Vdso() : ResolvedModule("[vdso]", "[vdso]", new IpRange(100, 20), false)
    {
        public override bool IsNative => true;
    }

    [Test]
    public void NativeLeafResolvedBetweenChunks()
    {
        var module = new Vdso();
        var leaf = new ResolvedNativeMethod(module);
        var metadata = new MethodMetadata(new TypeMetadata("", "Worker"), "Run", null, []);
        var caller = new ManagedResolvedMethod(ManagedResolvedModule.Dynamic, metadata, [new IpRange(200, 1)], null);
        var frames = new List<FrameInfo>();
        var stacks = new List<int[]>();
        var counters = new CallCounters();
        var collector = new SampleCollector(ip => ip == 200 ? caller : leaf, chunk =>
        {
            frames.AddRange(chunk.Metadata.Frames);
            var profile = (SampledProfile)chunk.Profiles.Single();
            stacks.Add(profile.FlatSamples!.Stacks.ToArray());
        }, message => counters = message);
        collector.OnThreadSubmitted(new ThreadInfo { OsThreadId = 1 });

        var fallbackIndex = leaf.Index;
        collector.OnSample(new IpSampleHeader(1, 1, 1, 0, IpSampleFlags.None), [101, 200]);
        collector.PublishChunk();
        stacks.Single().ShouldBe(new[] { caller.Index, fallbackIndex });
        frames[fallbackIndex].Name.ShouldBe("Unknown");
        frames[fallbackIndex].File.ShouldBe("[vdso]");

        leaf = new ResolvedNativeMethod(module, "__vdso_clock_gettime", new IpRange(100, 8));
        collector.OnSample(new IpSampleHeader(2, 1, 1, 0, IpSampleFlags.None), [101, 200]);
        collector.PublishChunk();
        collector.PublishCallCounters();

        stacks[1].ShouldBe(new[] { caller.Index, leaf.Index });
        frames[leaf.Index].Name.ShouldBe("__vdso_clock_gettime");
        counters.Metadata.Frames[fallbackIndex].ShouldBe(frames[fallbackIndex]);
        counters.Metadata.Frames[leaf.Index].ShouldBe(frames[leaf.Index]);
        var totals = counters.ThreadMethodCounters[0].FrameCounters.ToDictionary(row => row.FrameIndex);
        totals[fallbackIndex].Own.ShouldBe(1);
        totals[leaf.Index].Own.ShouldBe(1);
        totals[caller.Index].OwnPlus.ShouldBe(2);
    }
}
