using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Picollo.Profiler.IpResolution;

public readonly record struct ResolvedNativeSymbol(string Name, ulong Start, uint Offset, uint Size)
{
    public bool IsValid(ulong ip)
    {
        if (Start == 0 || string.IsNullOrWhiteSpace(Name) || Name.StartsWith("??", StringComparison.Ordinal))
            return false;
        var knownSize = Size > 0 ? Size : Offset + 1;
        return (ip - Start) < knownSize;
    }

    public IpRange IpRange => new(Start, Size > 0 ? Size : Offset + 1);
}

public partial class ResolvedNativeMethod : ResolvedMethod, IEquatable<ResolvedNativeMethod>
{
    public override string? ClassName => null;
    public string OriginalName { get; }

    public ResolvedNativeMethod(ResolvedModule module) : base(module, PicolloConstants.UnknownMethodName, [])
    {
        OriginalName = PicolloConstants.UnknownMethodName;
    }

    public ResolvedNativeMethod(ResolvedModule module, string methodName, IpRange ipRange) : base(module, GetDisplayName(methodName), [ipRange])
    {
        OriginalName = methodName;
    }

    public bool Equals(ResolvedNativeMethod? other)
    {
        if (other is null)
            return false;

        if (ReferenceEquals(this, other))
            return true;

        return Module == other.Module && OriginalName == other.OriginalName;
    }

    public override bool Equals(object? obj) => obj is ResolvedNativeMethod other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Module, OriginalName);

    private static string GetDisplayName(string name)
    {
        // The demangler is linked into the Linux NativeAOT profiler.
        if (OperatingSystem.IsLinux() && !RuntimeFeature.IsDynamicCodeSupported && name.StartsWith("_Z", StringComparison.Ordinal))
            return __cxa_demangle(name, 0, 0, out _) ?? name;

        return name;
    }

    [LibraryImport("cpp_demangler", StringMarshalling = StringMarshalling.Utf8)]
    private static partial string? __cxa_demangle(string name, nint buffer, nint length, out int status);
}