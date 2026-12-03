using System;

namespace Picollo.Profiler.IpResolution;

// A symbol owns its reported runtime range. Only sampled native symbols become published frames.
internal class MethodSymbol : IWithRanges, IWithHitCount
{
    public string Name { get; }
    private IpRangeSet _ipRangeSet;
    public ReadOnlySpan<IpRange> Ranges => _ipRangeSet.Ranges;
    public IpRange Range => _ipRangeSet.FirstRange;
    public long HitCount { get; set; }

    public ResolvedNativeMethod? NativeFrame { get; private set; }

    public MethodSymbol(string name, IpRange range)
    {
        Name = name;
        _ipRangeSet.Update(range);
    }

    public ResolvedNativeMethod GetNativeFrame(ResolvedModule module)
    {
        if (NativeFrame is null || !ReferenceEquals(NativeFrame.Module, module))
            NativeFrame = new ResolvedNativeMethod(module, Name, Range);
        return NativeFrame;
    }
}
