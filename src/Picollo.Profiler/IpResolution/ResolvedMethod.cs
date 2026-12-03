using System;
using System.Collections.Generic;

namespace Picollo.Profiler.IpResolution;

internal interface IResolvedMethod : IWithRanges, IWithHitCount, IMethodCounters
{
    ResolvedModule Module { get; }
    
    string? ClassName { get; }
    string MethodName { get; }
    int Index { get; }
    int ImpliedRangeCount { get; }
}

public abstract class ResolvedMethod : IResolvedMethod
{
    internal static readonly List<string> FrameTypes = ["unknown", "managed", "native", "kernel"];
    public static readonly List<ResolvedMethod> KnownMethods = new();

    public int Index { get; }

    public ResolvedModule Module { get; }
    public abstract string? ClassName { get; }
    public string MethodName { get; }

    private IpRangeSet _ipRangeSet;
    public ref IpRangeSet IpRangeSet => ref _ipRangeSet;
    public ReadOnlySpan<IpRange> Ranges => _ipRangeSet.Ranges;
    int IResolvedMethod.ImpliedRangeCount => _ipRangeSet.ImpliedCount;

    protected ResolvedMethod(ResolvedModule module, string methodName, ReadOnlySpan<IpRange> ipRanges)
    {
        lock (KnownMethods)
        {
            KnownMethods.Add(this);
            Index = KnownMethods.Count - 1;
        }

        Module = module;
        MethodName = methodName;
        _ipRangeSet.Update(ipRanges);
    }

    public long HitCount { get; set; }

    public long TotalCount { get; private set; }
    public long OwnCount { get; private set; }
    public long OwnPlusCount { get; private set; }
    public void IncrementTotal() => TotalCount++;
    public void IncrementOwn() => OwnCount++;
    public void IncrementOwnPlus() => OwnPlusCount++;

    public void ResetCounters()
    {
        OwnCount = 0;
        TotalCount = 0;
        OwnPlusCount = 0;
    }

    public int GetFrameType()
    {
        if (Module.IsUnknown)
            return 0;
        return Module.IsManaged ? 1 : Module.IsNative ? 2 : 3;
    }

    public override string ToString()
    {
        string moduleName = Module.ModuleName;

        if (Module.IsNative || Module.IsKernel)
            return $"{moduleName}!{MethodName}";

        return $"{moduleName}!{ClassName}.{MethodName}";
    }

    public string GetName()
    {
        if (string.IsNullOrEmpty(ClassName))
            return MethodName;

        return $"{ClassName}.{MethodName}";
    }
}
