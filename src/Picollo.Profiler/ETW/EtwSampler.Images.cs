using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Symbols;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Extensions.Logging;
using Picollo.Profiler.IpResolution;

namespace Picollo.Profiler.ETW;

internal sealed partial class EtwSampler
{
    private readonly IpRangeLookup<LoadedImage> _images = new();
    private readonly IpRangeLookup<ResolvedNativeMethod> _nativeMethods = new();
    private readonly DbgHelpSymbolResolver _symbols = new();
    private SymbolReader? _symbolReader;

    private sealed class LoadedImage(string path, IpRange range)
        : ResolvedModule(Path.GetFileName(path), path, range, isKernel: false)
    {
        public override bool IsNative => true;
        public volatile bool IsUnloaded;

        // Only the sample consumer touches cached results.
        public bool CheckedPdb;
        public string? PdbPath;
        public ResolvedNativeMethod? ModuleFrame;
    }

    private void OnImageLoad(ImageLoadTraceData e)
    {
        if (e.ProcessID != _processId || IsKernelAddress(e.ImageBase) || e.ImageBase == 0 || e.ImageSize <= 0 ||
            (ulong)e.ImageSize > uint.MaxValue)
            return;

        string path = e.FileName;
        if (string.IsNullOrEmpty(path))
            return;

        var range = new IpRange(e.ImageBase, (ulong)e.ImageSize);
        if (_images.TryFind(range.Start, out var existing) && existing.ModuleRange == range &&
            string.Equals(existing.ModulePath, path, StringComparison.OrdinalIgnoreCase) &&
            !existing.IsUnloaded)
            return;

        _images.AddOrReplaceRanges(new LoadedImage(path, range));
    }

    private void OnImageUnload(ImageLoadTraceData e)
    {
        if (e.ProcessID == _processId && _images.TryFind(e.ImageBase, out var image) &&
            image.ModuleRange.Start == e.ImageBase &&
            string.Equals(image.ModulePath, e.FileName, StringComparison.OrdinalIgnoreCase))
        {
            image.IsUnloaded = true;
        }
    }

    public override bool TryGetCachedNativeMethod(ulong ip, [NotNullWhen(true)] out ResolvedNativeMethod? method)
    {
        if (_nativeMethods.TryFind(ip, out method) &&
            _images.TryFind(ip, out var image) && ReferenceEquals(image, method.Module) &&
            !image.IsUnloaded)
            return true;

        method = null;
        return false;
    }

    public override ResolvedNativeMethod? ResolveNativeMethod(ulong ip)
    {
        if (!_images.TryFind(ip, out var image) || image.IsUnloaded)
            return null;

        if (!image.CheckedPdb)
        {
            image.CheckedPdb = true;
            var reader = _symbolReader ??= CreateLocalSymbolReader();
            var imageDirectory = Path.GetDirectoryName(image.ModulePath);
            reader.SecurityCheck = pdb => string.Equals(Path.GetDirectoryName(pdb), imageDirectory,
                StringComparison.OrdinalIgnoreCase);
            image.PdbPath = reader.FindSymbolFilePathForModule(image.ModulePath);
        }

        if (image.PdbPath is { } pdbPath && _symbols.TryResolve(ip, image, pdbPath, out var symbol))
        {
            var method = new ResolvedNativeMethod(image, symbol.Name, symbol.IpRange);
            _nativeMethods.AddOrReplaceRanges(method);
            if (Log.IsEnabled(LogLevel.Debug))
                Log.LogDebug("Resolved IP 0x{IP:x} to {Module}!{Method} (frame {FrameId}) using DbgHelp with {PdbPath}",
                    ip, image.ModulePath, symbol.Name, method.Index, pdbPath);
            return method;
        }

        var frame = image.ModuleFrame ??= new ResolvedNativeMethod(image);
        if (Log.IsEnabled(LogLevel.Debug))
            Log.LogDebug("No symbol for IP 0x{IP:x} in {Module}. PDB {PdbPath}, unknown frame {FrameId}",
                ip, image.ModulePath, image.PdbPath, frame.Index);
        return frame;
    }

    public override void OnSampleConsumerStopped()
    {
        _symbols.Dispose();
        _symbolReader?.Dispose();
    }

    private SymbolReader CreateLocalSymbolReader()
    {
        var path = new SymbolPath();
        if (TryGetProcessPath(_processId) is { } processPath && Path.GetDirectoryName(processPath) is { Length: > 0 } directory)
            path.Add(directory);
        if (GetProfilerDirectory() is { } profilerDirectory)
            path.Add(profilerDirectory);
        path.Add(SymbolPath.SymbolPathFromEnvironment);
        path.Add($"srv*{Path.Combine(PicolloConstants.PicolloHome, PicolloConstants.SymbolsCache)}");

        return new SymbolReader(TextWriter.Null, path.LocalOnly().ToString())
        {
            Options = SymbolReaderOptions.NoNGenSymbolCreation,
        };
    }

    // The profiler can be loaded from a directory other than the target executable's.
    private static unsafe string? GetProfilerDirectory()
    {
        delegate* unmanaged<void> address = &ProfilerModuleMarker;
        const uint fromAddressWithoutAddingReference = 0x00000004 | 0x00000002;
        if (!GetModuleHandleExW(fromAddressWithoutAddingReference, (nint)address, out nint module))
            return null;

        const int maxPathLength = 32768;
        char* path = stackalloc char[maxPathLength];
        uint length = GetModuleFileNameW(module, path, maxPathLength);
        return length == 0 || length >= maxPathLength ? null : Path.GetDirectoryName(new string(path, 0, (int)length));
    }

    [UnmanagedCallersOnly]
    private static void ProfilerModuleMarker() { }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe uint GetModuleFileNameW(nint module, char* path, uint length);
}
