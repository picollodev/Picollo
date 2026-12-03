using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Microsoft.Extensions.Logging;
using Picollo.Profiler.PerfEvent;

namespace Picollo.Profiler.IpResolution;

internal sealed class NativeResolvedModule : ResolvedModule
{
    private static readonly ILogger Log = Logger.ForType<PerfEventSampler>();

    // Consecutive unresolved lookups per mapping. Zero disables the cutoff.
    private const uint ModuleMissLimit = 100;

    internal sealed record MappingFile(string Path, (uint Major, uint Minor, ulong Inode)? Identity, string? BuildId);

    public override bool IsNative => true;
    public readonly ulong FileOffset;
    public volatile MappingFile File;
    public readonly bool IsVdso;
    public readonly bool IsFileBacked;

    // Only the sample consumer binds ELF symbols or publishes frames.
    private MappingFile? _cachedFile;
    private ElfSymbolReader? _symbolReader;
    private Dictionary<string, ResolvedNativeMethod>? _methodsByName;
    private IpRangeLookup<ResolvedNativeMethod>? _methodsByIp;
    private ulong _missCount;
    private bool _unknownCached;
    private ResolvedNativeMethod? _fallbackFrame;

    public NativeResolvedModule(MappingFile file, IpRange range, ulong fileOffset)
        : base(GetDisplayName(file.Path), file.Path, range, isKernel: false)
    {
        FileOffset = fileOffset;
        File = file;
        IsVdso = file.Path == PicolloConstants.VdsoModuleName;
        IsFileBacked = Path.IsPathFullyQualified(file.Path) &&
            !file.Path.StartsWith("/memfd:", StringComparison.Ordinal) && file.Path != "//anon";
    }

    public bool MatchesFile(string path, (uint Major, uint Minor, ulong Inode)? identity, string? buildId)
    {
        var file = File;
        if (file.BuildId is not null && buildId is not null && file.BuildId != buildId)
            return false;

        if (file.Identity is { } known && identity is { } observed)
        {
            if (known != observed)
                return false;
            if (IsFileBacked && known.Inode != 0)
                return true;
        }

        return file.Path == path;
    }

    private static string GetDisplayName(string path)
    {
        const string deleted = " (deleted)";
        var name = path.AsSpan();
        if (name.EndsWith(deleted, StringComparison.Ordinal))
            name = name[..^deleted.Length];

        return name switch
        {
            "" or "//anon" => "[anonymous executable]",
            "/memfd:doublemapper" => "[memfd:doublemapper]",
            ['/', ..] => Path.GetFileName(name).ToString(),
            _ => name.ToString()
        };
    }

    public bool TryGetCachedMethod(ulong ip, [NotNullWhen(true)] out ResolvedNativeMethod? method)
    {
        method = null;
        if (!ReferenceEquals(_cachedFile, File))
            return false;

        if (_methodsByIp is { } methods && methods.TryFind(ip, out method))
            return true;

        if (_unknownCached && _symbolReader is null)
            method = _fallbackFrame;

        return method is not null;
    }

    public ResolvedNativeMethod? ResolveMethod(ulong ip, IpRange liveRange, int processId, Dictionary<MappingFile, ElfSymbolReader?> elfReaders)
    {
        var file = File;
        if (!ReferenceEquals(file, _cachedFile))
        {
            _symbolReader = OpenSymbolReader(file, processId, elfReaders);
            _methodsByIp = null;
            _missCount = 0;
            _unknownCached = false;
            _cachedFile = file;
        }

        if (_methodsByIp is { } cached && cached.TryFind(ip, out var cachedMethod))
        {
            _missCount = 0;
            return cachedMethod;
        }

        if (_symbolReader is { } reader)
        {
            bool firstSource = true;
            ulong fileOffset = (IsVdso ? 0 : FileOffset) + (ip - ModuleRange.Start);

            foreach (var source in reader.GetSymbolSources(IsFileBacked ? file.Path : null))
            {
                if (!reader.TryResolve(source, fileOffset, liveRange, ip, out var symbol, out bool wholeRange))
                {
                    firstSource = false;
                    continue;
                }

                var methods = _methodsByName ??= new(StringComparer.Ordinal);
                var range = symbol.IpRange;
                if (!methods.TryGetValue(symbol.Name, out var method))
                {
                    method = new ResolvedNativeMethod(this, symbol.Name, range);
                    methods.Add(symbol.Name, method);
                }
                else if (!method.IpRangeSet.Contains(range))
                {
                    method.IpRangeSet.Update(range);
                }

                // A competing symbol can take precedence elsewhere in the function's range.
                var methodsByIp = _methodsByIp ??= new();
                methodsByIp.AddOrReplaceRange(firstSource && wholeRange ? range : new IpRange(ip, 1), method);
                _missCount = 0;
                if (Log.IsEnabled(LogLevel.Debug))
                    Log.LogDebug("Resolved IP 0x{IP:x} to {Module}!{Method} (frame {FrameId}) using {Source}",
                        ip, ModulePath, method.MethodName, method.Index, IsVdso ? "vDSO exports" : "ELF symbols");
                return method;
            }
        }

        if (_unknownCached)
            return _fallbackFrame;
        return ResolveModuleFallback(ip);
    }

    private ResolvedNativeMethod ResolveModuleFallback(ulong ip)
    {
        var frame = _fallbackFrame ??= new ResolvedNativeMethod(this);
        ++_missCount;
        if (Log.IsEnabled(LogLevel.Trace))
            Log.LogTrace("No symbol for IP 0x{IP:x} in {Module} at 0x{MappingStart:x}. Mapping miss count {MissCount}, unknown frame {FrameId}",
                ip, ModulePath, ModuleRange.Start, _missCount, frame.Index);

        // Once the limit is reached, reuse the fallback for confirmed misses.
        _unknownCached = ModuleMissLimit != 0 && _missCount >= ModuleMissLimit;
        if (_unknownCached && Log.IsEnabled(LogLevel.Debug))
            Log.LogDebug("Reached the miss limit for unknown frame {FrameId} in {Module} mapping [0x{Start:x}, 0x{End:x}) after {MissCount} misses",
                frame.Index, ModulePath, ModuleRange.Start, ModuleRange.EndExclusive, _missCount);
        return frame;
    }

    private ElfSymbolReader? OpenSymbolReader(MappingFile file, int processId, Dictionary<MappingFile, ElfSymbolReader?> elfReaders)
    {
        var mapping = ModuleRange;
        if (IsVdso)
        {
            ElfSymbolReader.TryOpenVdso(processId, mapping, out var vdsoReader);
            return vdsoReader;
        }

        if (!IsFileBacked)
            return null;

        if (file.Identity is { Inode: > 0 } || file.BuildId is not null)
        {
            if (!elfReaders.TryGetValue(file, out var reader))
            {
                ElfSymbolReader.TryOpen(file.Path, file.BuildId, out reader);
                elfReaders.Add(file, reader);
            }

            return reader;
        }

        // Without a file identity a reopened pathname might belong to a different image.
        string mappedFile = $"/proc/{processId}/map_files/{mapping.Start:x}-{mapping.EndExclusive:x}";
        ElfSymbolReader.TryOpen(mappedFile, null, out var mappedReader);
        return mappedReader;
    }
}
