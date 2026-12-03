using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Picollo.Internal.Collections;
using Picollo.Profiling.Messages;

namespace Picollo.Profiler.IpResolution;

internal sealed class PerfMapResolver
{
    public sealed class PerfMapSymbol(string name, Range assemblyNameRange)
    {
        public string Name { get; } = name;
        public bool IsStub => assemblyNameRange.Equals(default(Range));
        public ManagedResolvedMethod? Method { get; set; }

        public ManagedResolvedMethod CreateManagedMethod(ManagedResolvedModule? module = null)
        {
            var moduleToken = Name.AsSpan()[assemblyNameRange];
            bool isStub = IsStub;
            if (module is null)
            {
                var name = isStub ? ReadOnlySpan<char>.Empty : moduleToken[1..^1].Trim();
                module = name switch
                {
                    "" => ManagedResolvedModule.Jit,
                    "Anonymously Hosted DynamicMethods Assembly" => ManagedResolvedModule.Dynamic,
                    _ => new ManagedResolvedModule(name.ToString(), assemblySimpleName: "", isDynamic: false)
                };
            }

            if (isStub || !TryGetMetadata(out var metadata))
                metadata = new MethodMetadata(new TypeMetadata("", isStub ? module.ModuleName : ""), Name, null, []);

            return new ManagedResolvedMethod(module, metadata, [], methodToken: null);
        }

        private bool TryGetMetadata([NotNullWhen(true)] out MethodMetadata? metadata)
        {
            var name = Name.AsSpan();
            metadata = null;
            try
            {
                if (name[^1] != ')')
                    return false;

                var returnType = name[..assemblyNameRange.Start].Trim();
                if (returnType.StartsWith("instance ", StringComparison.Ordinal))
                    returnType = returnType["instance ".Length..];

                var signature = name[assemblyNameRange.End..].TrimStart();
                int separator = signature.IndexOf("::", StringComparison.Ordinal);
                if (separator <= 0)
                    return false;

                var declaringType = signature[..separator];
                signature = signature[(separator + 2)..];
                int parametersStart = signature.IndexOf('(');
                if (parametersStart <= 0)
                    return false;

                var methodName = signature[..parametersStart].Trim();
                var parameterList = signature[(parametersStart + 1)..^1].Trim();
                var parameters = ImmutableArray.CreateBuilder<ParameterMetadata>();
                int depth = 0;
                int start = 0;
                for (int i = 0; i < parameterList.Length; i++)
                {
                    switch (parameterList[i])
                    {
                        case '[' or '<' or '(':
                            depth++;
                            break;
                        case ']' or '>' or ')':
                            depth--;
                            break;
                        case ',' when depth == 0:
                            parameters.Add(ParseParameter(parameterList[start..i]));
                            start = i + 1;
                            break;
                    }
                }

                if (depth != 0 || methodName.IsEmpty || returnType.IsEmpty)
                    return false;

                if (!parameterList.IsEmpty)
                    parameters.Add(ParseParameter(parameterList[start..]));

                metadata = new MethodMetadata(ParseType(declaringType), methodName.ToString(), ParseType(returnType), parameters.ToImmutable());
                return true;
            }
            catch(Exception ex)
            {
                Log.LogWarning(ex, "Cannot parse metadata from: {Name}", Name);
                return false;
            }

            static TypeMetadata ParseType(ReadOnlySpan<char> type)
            {
                type = type.Trim();
                if (type.StartsWith("class ", StringComparison.Ordinal))
                    type = type["class ".Length..].TrimStart();
                else if (type.StartsWith("valuetype ", StringComparison.Ordinal))
                    type = type["valuetype ".Length..].TrimStart();

                if (!type.IsEmpty && type[0] == '[')
                {
                    int qualifierEnd = type.IndexOf(']');
                    if (qualifierEnd >= 0)
                        type = type[(qualifierEnd + 1)..].TrimStart();
                }

                int argumentsStart = type.IndexOfAny('[', '<');
                int separator = (argumentsStart < 0 ? type : type[..argumentsStart]).LastIndexOf('.');
                return separator < 0
                    ? new TypeMetadata("", type.ToString())
                    : new TypeMetadata(type[..separator].ToString(), type[(separator + 1)..].ToString());
            }

            static ParameterMetadata ParseParameter(ReadOnlySpan<char> parameter)
            {
                parameter = parameter.Trim();
                bool byRef = !parameter.IsEmpty && parameter[^1] == '&';
                var type = ParseType(byRef ? parameter[..^1] : parameter);
                return new ParameterMetadata(type, byRef ? ParameterModifier.Ref : ParameterModifier.None);
            }
        }
    }

    private static readonly ILogger Log = Logger.ForType<PerfMapResolver>();
    private static PerfMapResolver? s_processResolver;

    private readonly string _path;
    private readonly Action<PerfMapSymbol>? _onSymbolReplaced;
    private readonly HashSet<PerfMapSymbol> _replacedSymbols = [];
    private readonly Dictionary<string, PerfMapSymbol> _methodsByName = new(StringComparer.Ordinal);
    private volatile MapTree<ulong, (ulong Length, PerfMapSymbol Symbol)> _methodsByIp =
        MapTree<ulong, (ulong Length, PerfMapSymbol Symbol)>.Empty;

    public int MethodCount => _methodsByName.Count;
    public int RangeCount => _methodsByIp.Size();
    public int TotalRangeCount { get; private set; }
    public int DroppedLineCount { get; private set; }
    public int LeftMergeCount { get; private set; }
    public int RightMergeCount { get; private set; }
    public int HoleFillCount { get; private set; }
    
    public PerfMapResolver(string path, Action<PerfMapSymbol>? onSymbolReplaced = null)
    {
        _path = path;
        _onSymbolReplaced = onSymbolReplaced;
    }

    public async Task TailAsync(CancellationToken cancellationToken, bool waitForMoreLines = true)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, useAsync: true);

        byte[] bytes = new byte[16 * 1024];
        char[] chars = new char[bytes.Length];
        int buffered = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (buffered == bytes.Length)
                {
                    Array.Resize(ref bytes, checked(bytes.Length * 2));
                    Array.Resize(ref chars, bytes.Length);
                }

                int read = await stream.ReadAsync(bytes.AsMemory(buffered), cancellationToken);
                if (read == 0)
                {
                    if (!waitForMoreLines)
                    {
                        if (buffered > 0)
                            DroppedLineCount++;
                        return;
                    }

                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                int end = buffered + read;
                int start = 0;
                // The buffered prefix was already scanned for newlines.
                for (int i = buffered; i < end; i++)
                {
                    if (bytes[i] != (byte)'\n')
                        continue;

                    int length = i - start;
                    if (length > 0 && bytes[i - 1] == (byte)'\r')
                        length--;

                    int written = Encoding.UTF8.GetChars(bytes.AsSpan(start, length), chars);
                    OnNewLine(chars.AsSpan(0, written));
                    start = i + 1;
                }

                buffered = end - start;
                if (start != 0)
                    bytes.AsSpan(start, buffered).CopyTo(bytes);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    public void OnNewLine(ReadOnlySpan<char> line)
    {
        if (!TryAddLine(line))
            DroppedLineCount++;
    }

    private bool TryAddLine(ReadOnlySpan<char> line)
    {
        int separator = line.IndexOf(' ');
        if (separator <= 0)
            return false;

        var address = line[..separator];
        if (address.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            address = address[2..];

        var lengthAndName = line[(separator + 1)..].TrimStart();
        separator = lengthAndName.IndexOf(' ');
        if (separator <= 0 ||
            !ulong.TryParse(address, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong start) ||
            !uint.TryParse(lengthAndName[..separator], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint length))
            return false;

        ulong endExclusive = start + length;
        if (endExclusive <= start)
            return false;

        line = lengthAndName[(separator + 1)..].Trim();

        const bool ignoreStubs = false;
        bool numberedStub = line.StartsWith("stub<", StringComparison.Ordinal);
        bool isStub = numberedStub || line.StartsWith("stub ", StringComparison.Ordinal);
        if (ignoreStubs && isStub)
            return false;

        if (numberedStub)
        {
            int stubEnd = line.IndexOf('>');
            if (stubEnd < 0)
                return false;

            line = line[(stubEnd + 1)..];
        }
        else if (isStub)
        {
            line = line["stub ".Length..];
        }
        else if (!line.IsEmpty && line[^1] == ']')
        {
            int suffixStart = line.LastIndexOf('[');
            if (suffixStart > 0 && line[suffixStart - 1] == ')')
                line = line[..suffixStart];
        }

        var name = line.Trim();
        var methods = _methodsByName.GetAlternateLookup<ReadOnlySpan<char>>();
        if (!methods.TryGetValue(name, out var symbol))
        {
            Range assemblyNameRange = default;
            if (!isStub && !TryFindAssemblyName(name, out assemblyNameRange))
                return false;

            symbol = new PerfMapSymbol(name.ToString(), assemblyNameRange);
            _methodsByName.Add(symbol.Name, symbol);
        }

        AddRange(start, endExclusive, symbol);
        return true;
    }

    public PerfMapSymbol? ResolveSymbol(ulong ip, out IpRange range)
    {
        ref var entry = ref _methodsByIp.TryFindRefOrNullRef(ip, Lookup.LE, out ulong start);
        if (!Unsafe.IsNullRef(ref entry))
        {
            ulong length = Volatile.Read(ref entry.Length);
            if (ip - start < length)
            {
                range = new IpRange(start, length);
                return entry.Symbol;
            }
        }

        range = default;
        return null;
    }

    public ManagedResolvedMethod? ResolveManagedMethod(ulong ip)
    {
        var symbol = ResolveSymbol(ip, out var range);
        if (symbol is not { IsStub: true })
            return null;

        var existing = symbol.Method;
        var method = existing ?? (symbol.Method = symbol.CreateManagedMethod());
        method.IpRangeSet.Update(range);
        if (Log.IsEnabled(LogLevel.Debug))
            Log.LogDebug("PerfMap {Action} managed method {Method} (frame {FrameId}) for IP 0x{IP:x} in [0x{Start:x}, 0x{EndExclusive:x})",
                existing is null ? "created" : "reused", symbol.Name, method.Index, ip, range.Start, range.EndExclusive);
        return method;
    }

    private void AddRange(ulong start, ulong endExclusive, PerfMapSymbol symbol)
    {
        var root = _methodsByIp;
        ulong rightStart = endExclusive;
        bool mergeRight = false;
        ref var predecessor = ref root.TryFindRefOrNullRef(endExclusive, Lookup.LE, out ulong predecessorStart);
        if (!Unsafe.IsNullRef(ref predecessor) && predecessorStart == rightStart)
        {
            mergeRight = ReferenceEquals(predecessor.Symbol, symbol);
            if (mergeRight)
                endExclusive += predecessor.Length;

            predecessor = ref root.TryFindRefOrNullRef(rightStart, Lookup.LT, out predecessorStart);
        }

        if (!Unsafe.IsNullRef(ref predecessor) &&
            predecessorStart <= start && predecessorStart + predecessor.Length >= start &&
            ReferenceEquals(predecessor.Symbol, symbol))
        {
            bool adjacentLeft = predecessorStart + predecessor.Length == start;
            // Readers holding the old root can also see the right entry, which has the same owner.
            if (endExclusive - predecessorStart > predecessor.Length)
                Volatile.Write(ref predecessor.Length, endExclusive - predecessorStart);

            if (mergeRight)
                _methodsByIp = root.Remove(rightStart);
            CountRangeUpdate(adjacentLeft, mergeRight);
            return;
        }

        var updated = mergeRight ? root.Remove(rightStart) : root;
        bool mergedLeft = false;
        while (!Unsafe.IsNullRef(ref predecessor))
        {
            ulong predecessorEndExclusive = predecessorStart + predecessor.Length;
            if (predecessorEndExclusive < start)
                break;

            var previousSymbol = predecessor.Symbol;
            if (ReferenceEquals(previousSymbol, symbol))
            {
                mergedLeft |= predecessorEndExclusive == start;
                start = Math.Min(start, predecessorStart);
                endExclusive = Math.Max(endExclusive, predecessorEndExclusive);
                updated = updated.Remove(predecessorStart);
            }
            else
            {
                if (predecessorEndExclusive == start)
                    break;

                if (_onSymbolReplaced is not null)
                    _replacedSymbols.Add(previousSymbol);

                if (predecessorEndExclusive > endExclusive)
                    updated = updated.Add(endExclusive, (predecessorEndExclusive - endExclusive, previousSymbol));

                if (predecessorStart < start)
                {
                    updated = updated.Add(predecessorStart, (start - predecessorStart, previousSymbol));
                    break;
                }

                updated = updated.Remove(predecessorStart);
            }

            predecessor = ref root.TryFindRefOrNullRef(predecessorStart, Lookup.LT, out predecessorStart);
        }

        _methodsByIp = updated.Add(start, (endExclusive - start, symbol));
        CountRangeUpdate(mergedLeft, mergeRight);
        if (_replacedSymbols.Count > 0)
        {
            foreach (var previousSymbol in _replacedSymbols)
                _onSymbolReplaced!(previousSymbol);
            _replacedSymbols.Clear();
        }
    }

    private void CountRangeUpdate(bool mergedLeft, bool mergedRight)
    {
        TotalRangeCount++;
        if (mergedLeft)
            LeftMergeCount++;
        if (mergedRight)
            RightMergeCount++;
        if (mergedLeft && mergedRight)
            HoleFillCount++;
    }

    private static bool TryFindAssemblyName(ReadOnlySpan<char> name, out Range assemblyNameRange)
    {
        // CoreCLR writes "[assembly] type::method". Return-type qualifiers are attached to the type.
        int separator = name.IndexOf("::", StringComparison.Ordinal);
        int open = -1;
        for (int i = 0; i < separator; i++)
        {
            if (name[i] == '[')
                open = i;
            else if (name[i] == ']')
            {
                if (open >= 0 && (open == 0 || char.IsWhiteSpace(name[open - 1])) &&
                    char.IsWhiteSpace(name[i + 1]) && !name[(open + 1)..i].Trim().IsEmpty)
                {
                    assemblyNameRange = open..(i + 1);
                    return true;
                }

                open = -1;
            }
        }
        assemblyNameRange = default;
        return false;
    }

    internal static void CopyPerfMap(string sessionDirectory)
    {
        string path = GetPerfMapPath();

        try
        {
            if (File.Exists(path))
                File.Copy(path, Path.Combine(sessionDirectory, Path.GetFileName(path)), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "Cannot copy perf map {Path} to {Directory}", path, sessionDirectory);
        }
    }

    internal static PerfMapResolver? GetForCurrentProcess(CancellationToken cancellationToken, Action<PerfMapSymbol> onSymbolReplaced)
    {
        if (s_processResolver is not null || !OperatingSystem.IsLinux())
            return s_processResolver;

        string path = GetPerfMapPath();
        if (!File.Exists(path))
            return null;

        var resolver = new PerfMapResolver(path, onSymbolReplaced);
        s_processResolver = resolver;
        _ = Task.Run(async () =>
        {
            try
            {
                await resolver.TailAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                Log.LogError(ex, "Stopped indexing perf map {Path}", path);
            }
        });
        return resolver;
    }

    private static string GetPerfMapPath()
    {
        string? directory = Environment.GetEnvironmentVariable("DOTNET_PerfMapJitDumpPath") ??
                            Environment.GetEnvironmentVariable("COMPlus_PerfMapJitDumpPath");
        return Path.Combine(string.IsNullOrEmpty(directory) ? "/tmp" : directory, $"perf-{Environment.ProcessId}.map");
    }
}



/*
 
0x7243e0248198 18 stub<949> Allocate<FixupPrecode>
0x7243e02481b0 18 stub<950> Allocate<FixupPrecode>
0x7243e02481c8 18 stub<951> Allocate<FixupPrecode>
0x7243e0291c00 e8 class Picollo.Profiling.ProfilerSession [Picollo] Picollo.Profiling.ProfilerClient::AttachProfiler(int32,valuetype Picollo.Profiling.ProfilerState,int32,string,string,uint32[],string[],valuetype Picollo.Profiling.ProfilingFlags,valuetype Picollo.Profiling.OutputFlags,valuetype Picollo.Profiling.DiagnosticsFlags,valuetype [System.Runtime]System.Threading.CancellationToken)[QuickJitted]
0x7243e0291d00 59 instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::.ctor()[QuickJitted]
0x7243e0291d70 21 instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_OnAttachState(valuetype Picollo.Profiling.ProfilerState)[QuickJitted]
0x7243e0291db0 21 instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_SamplingFrequency(int32)[QuickJitted]
0x7243e0291df0 2a instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_SessionName(string)[QuickJitted]
0x7243e0291e30 2a instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_BaseOutputDir(string)[QuickJitted]
0x7243e0291e70 24 instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_ProfilingFlags(valuetype Picollo.Profiling.ProfilingFlags)[QuickJitted]
0x7243e0291eb0 24 instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_OutputFlags(valuetype Picollo.Profiling.OutputFlags)[QuickJitted]
0x7243e0291ef0 24 instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_DiagnosticsFlags(valuetype Picollo.Profiling.DiagnosticsFlags)[QuickJitted]
0x7243e0291f30 2a instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_OsThreadIdFilter(uint32[])[QuickJitted]
0x7243e0291f70 2a instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::set_ThreadNameFilter(string[])[QuickJitted]
0x7243e02481e0 18 stub<952> Allocate<FixupPrecode>
0x7243e02481f8 18 stub<953> Allocate<FixupPrecode>
0x7243e0248210 18 stub<954> Allocate<FixupPrecode>
0x7243e0248228 18 stub<955> Allocate<FixupPrecode>
0x7243e0248240 18 stub<956> Allocate<FixupPrecode>

0x7243e02dab00 359 instance bool [System.Text.Json] System.Text.Json.Utf8JsonReader::ConsumeValue(uint8)[OptimizedTier1]
0x7243e02dae80 1b instance valuetype System.ReadOnlySpan`1<!0> [System.Private.CoreLib] System.ReadOnlySpan`1[System.Byte]::Slice(int32)[OptimizedTier1]
0x7243e18a1638 18 stub<14538> Allocate<FixupPrecode>
0x7243e18a1650 18 stub<14539> Allocate<FixupPrecode>
0x7243e18a1668 18 stub<14540> Allocate<FixupPrecode>
0x7243e18a1680 18 stub<14541> Allocate<FixupPrecode>
0x7243e18a1698 18 stub<14542> Allocate<FixupPrecode>
0x7243e18a16b0 18 stub<14543> Allocate<FixupPrecode>
0x7243e18a16c8 18 stub<14544> Allocate<FixupPrecode>
0x7243e02daec0 54 bool [System.Private.CoreLib] System.Buffers.Text.Utf8Parser::TryParse(valuetype System.ReadOnlySpan`1<uint8>,int64&,int32&,char)[OptimizedTier1]
0x7243e18a16e0 18 stub<14545> Allocate<FixupPrecode>
0x7243e18a16f8 18 stub<14546> Allocate<FixupPrecode>
0x7243e02daf40 54 int64 [Picollo.Runner] Picollo.Runner.ProfilerTests::SampleCpuPmuInfo()[OptimizedTier1OSR]
0x7243e18a1710 18 stub<14547> Allocate<FixupPrecode>
0x7243e18a1728 18 stub<14548> Allocate<FixupPrecode>
0x7243e18a1740 18 stub<14549> Allocate<FixupPrecode>
0x7243e02dafc0 f2 bool [System.Private.CoreLib] System.Buffers.Text.Utf8Parser::TryParseInt64D(valuetype System.ReadOnlySpan`1<uint8>,int64&,int32&)[OptimizedTier1]
0x7243e02db0d0 7c instance bool [System.Text.Json] System.Text.Json.Utf8JsonReader::ConsumeNextTokenOrRollback(uint8)[OptimizedTier1]
0x7243e18a1758 18 stub<14550> Allocate<FixupPrecode>
0x7243e18a1770 18 stub<14551> Allocate<FixupPrecode>
0x7243e02db170 27c instance valuetype System.Text.Json.ConsumeTokenResult [System.Text.Json] System.Text.Json.Utf8JsonReader::ConsumeNextToken(uint8)[OptimizedTier1]
0x7243e02db410 1a object [System.Private.CoreLib] System.Runtime.CompilerServices.CastHelpers::ChkCastClass(void*,object)[OptimizedTier1]
0x7243e02db440 5 instance class [System.Runtime]System.Func`1<object> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonTypeInfo::get_CreateObject()[OptimizedTier1]
0x7243e02db460 a8 instance bool [System.Text.Json] System.Text.Json.Utf8JsonReader::ConsumeNumber()[OptimizedTier1]
0x7243e18a1788 18 stub<14552> Allocate<FixupPrecode>
0x7243e18a17a0 18 stub<14553> Allocate<FixupPrecode>


-----


0x7a4cdab9b8e8 18 stub<8074> Allocate<FixupPrecode>
0x7a4cdab9b900 18 stub<8075> Allocate<FixupPrecode>
0x7a4cd9eafe70 28b class System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1<!!0> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonMetadataServices::CreatePropertyInfoCore(class System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1<!!0>,class System.Text.Json.JsonSerializerOptions)[QuickJitted]
0x7a4cd9eb0120 41 instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::.ctor(class [System.Runtime]System.Type,class System.Text.Json.Serialization.Metadata.JsonTypeInfo,class System.Text.Json.JsonSerializerOptions)[QuickJitted]
0x7a4cd9eb0180 3a instance bool [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::get_PropertyTypeCanBeNull()[QuickJitted]
0x7a4cd9eb01d0 1c instance string [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_JsonPropertyName()[QuickJitted]
0x7a4cd9eb0200 1c instance bool [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_IsPublic()[QuickJitted]
0x7a4cd9eb0230 1c instance bool [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_HasJsonInclude()[QuickJitted]
0x7a4cd9eb0260 1c instance bool [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_IsExtensionData()[QuickJitted]
0x7a4cd9eb0290 1c instance class System.Text.Json.Serialization.JsonConverter`1<!0> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_Converter()[QuickJitted]
0x7a4cd9eb02c0 1b instance !0 [System.Private.CoreLib] System.Nullable`1[System.Text.Json.Serialization.JsonIgnoreCondition]::GetValueOrDefault()[QuickJitted]
0x7a4cd9eb02f0 1c instance class [System.Runtime]System.Func`2<object,!0> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_Getter()[QuickJitted]
0x7a4cdab9b918 18 stub<8076> Allocate<FixupPrecode>
0x7a4cd9eb0320 2f instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::set_Get(class [System.Runtime]System.Func`2<object,!0>)[QuickJitted]
0x7a4cdab9b930 18 stub<8077> Allocate<FixupPrecode>
0x7a4cdab9b948 18 stub<8078> Allocate<FixupPrecode>
0x7a4cdab9b960 18 stub<8079> Allocate<FixupPrecode>
0x7a4cdab9b978 18 stub<8080> Allocate<FixupPrecode>
0x7a4cd9eb0370 1ea instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::SetGetter(class [System.Runtime]System.Delegate)[QuickJitted]
0x7a4cd9eb0570 1f instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1+<>c__DisplayClass9_0[System.DateTimeOffset]::.ctor()[QuickJitted]
0x7a4cd9eb05b0 1c instance class [System.Runtime]System.Action`2<object,!0> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_Setter()[QuickJitted]
0x7a4cdab9b990 18 stub<8081> Allocate<FixupPrecode>
0x7a4cd9eb05e0 2f instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::set_Set(class [System.Runtime]System.Action`2<object,!0>)[QuickJitted]
0x7a4cdab9b9a8 18 stub<8082> Allocate<FixupPrecode>
0x7a4cdab9b9c0 18 stub<8083> Allocate<FixupPrecode>
0x7a4cdab9b9d8 18 stub<8084> Allocate<FixupPrecode>
0x7a4cdab9b9f0 18 stub<8085> Allocate<FixupPrecode>
0x7a4cd9eb0630 1ea instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::SetSetter(class [System.Runtime]System.Delegate)[QuickJitted]
0x7a4cd9eb0830 1f instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1+<>c__DisplayClass10_0[System.DateTimeOffset]::.ctor()[QuickJitted]
0x7a4cd9eb0870 1c instance valuetype [System.Runtime]System.Nullable`1<valuetype System.Text.Json.Serialization.JsonIgnoreCondition> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_IgnoreCondition()[QuickJitted]
0x7a4cdab9ba08 18 stub<8086> Allocate<FixupPrecode>
0x7a4cdab9ba20 18 stub<8087> Allocate<FixupPrecode>
0x7a4cdab9ba38 18 stub<8088> Allocate<FixupPrecode>
0x7a4cdab9ba50 18 stub<8089> Allocate<FixupPrecode>
0x7a4cdab9ba68 18 stub<8090> Allocate<FixupPrecode>


*/
