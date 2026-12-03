using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Logging;
using Picollo.Profiler.IpResolution;

namespace Picollo.Profiler.ETW;

// Based on old Picollo's live DbgHelp resolver. One symbol session belongs to one sample consumer.
internal sealed unsafe class DbgHelpSymbolResolver : IDisposable
{
    private const uint SymoptUndname = 0x00000002;
    private const uint SymoptDeferredLoads = 0x00000004;
    private const uint SymoptFailCriticalErrors = 0x00000200;
    private const uint SymoptExactSymbols = 0x00000400;
    private const uint SymoptIgnoreNtSympath = 0x00001000;

    private static readonly Lock GlobalLock = new();
    private readonly Dictionary<ulong, ResolvedModule> _loadedImages = new();
    private GCHandle _session;
    private bool _unavailable;

    public bool TryResolve(ulong ip, ResolvedModule image, string pdbPath, out ResolvedNativeSymbol result)
    {
        result = default;
        if (_unavailable)
            return false;

        lock (GlobalLock)
        {
            try
            {
                uint previousOptions = SymGetOptions();
                SymSetOptions(SymoptUndname | SymoptDeferredLoads | SymoptFailCriticalErrors |
                    SymoptExactSymbols | SymoptIgnoreNtSympath);
                try
                {
                    if (!_session.IsAllocated && !TryInitialize())
                        return false;

                    nint session = GCHandle.ToIntPtr(_session);
                    var imageRange = image.ModuleRange;
                    if (!TryLoadImage(session, image, pdbPath))
                        return false;

                    const int maxNameLength = 2048;
                    byte* buffer = stackalloc byte[sizeof(SymbolInfo) + maxNameLength];
                    var symbol = (SymbolInfo*)buffer;
                    *symbol = default;
                    symbol->SizeOfStruct = (uint)sizeof(SymbolInfo);
                    symbol->MaxNameLen = maxNameLength;

                    if (!SymFromAddr(session, ip, out ulong displacement, symbol) ||
                        symbol->ModBase != imageRange.Start || displacement > ip ||
                        symbol->NameLen is 0 or >= maxNameLength)
                        return false;

                    ulong start = ip - displacement;
                    uint size = symbol->Size;
                    if (size == 0)
                    {
                        // With x64 images DbgHelp returns the same entry layout as RtlLookupFunctionEntry.
                        // Read it under the DbgHelp lock while the symbol session owns the entry.
                        var entry = SymFunctionTableAccess64(session, ip);
                        if (entry == null || imageRange.Start + entry->BeginAddress != start ||
                            entry->EndAddress <= entry->BeginAddress)
                            return false;
                        size = entry->EndAddress - entry->BeginAddress;
                    }

                    if (!imageRange.Contains(start) || size > imageRange.EndExclusive - start || displacement >= size)
                        return false;

                    string name = Encoding.UTF8.GetString(symbol->Name, (int)symbol->NameLen);
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith("??", StringComparison.Ordinal))
                        return false;

                    result = new ResolvedNativeSymbol(name, start, (uint)displacement, size);
                    return true;
                }
                finally
                {
                    SymSetOptions(previousOptions);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _unavailable = true;
                Logger.ForType<CorProfiler>().LogWarning(ex, "Windows native symbols are unavailable");
                return false;
            }
        }
    }

    private bool TryInitialize()
    {
        // DbgHelp needs a unique nonzero key for explicit image loads.
        var session = GCHandle.Alloc(this);
        if (SymInitializeW(GCHandle.ToIntPtr(session), "", false))
        {
            _session = session;
            return true;
        }

        session.Free();
        _unavailable = true;
        return false;
    }

    private bool TryLoadImage(nint session, ResolvedModule image, string pdbPath)
    {
        var range = image.ModuleRange;
        if (_loadedImages.TryGetValue(range.Start, out var loaded))
        {
            if (ReferenceEquals(loaded, image))
                return true;
            if (!SymUnloadModule64(session, range.Start))
                return false;
            _loadedImages.Remove(range.Start);
        }

        // Give DbgHelp the directory of the matching PDB found by TraceEvent.
        string searchPath = $"{Path.GetDirectoryName(pdbPath)};{Path.GetDirectoryName(image.ModulePath)}";
        if (!SymSetSearchPathW(session, searchPath) ||
            SymLoadModuleExW(session, 0, image.ModulePath, null, range.Start, (uint)range.Size, 0, 0) != range.Start)
            return false;

        _loadedImages.Add(range.Start, image);
        return true;
    }

    public void Dispose()
    {
        if (!_session.IsAllocated)
            return;

        lock (GlobalLock)
        {
            SymCleanup(GCHandle.ToIntPtr(_session));
            _session.Free();
            _loadedImages.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SymbolInfo
    {
        public uint SizeOfStruct;
        public uint TypeIndex;
        public ulong Reserved0;
        public ulong Reserved1;
        public uint Index;
        public uint Size;
        public ulong ModBase;
        public uint Flags;
        public ulong Value;
        public ulong Address;
        public uint Register;
        public uint Scope;
        public uint Tag;
        public uint NameLen;
        public uint MaxNameLen;
        public fixed byte Name[1];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RuntimeFunction
    {
        public uint BeginAddress;
        public uint EndAddress;
        public uint UnwindInfoAddress;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool SymInitializeW(nint session, string searchPath, bool invadeProcess);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true)]
    private static extern bool SymCleanup(nint session);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true)]
    private static extern uint SymGetOptions();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true)]
    private static extern uint SymSetOptions(uint options);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool SymSetSearchPathW(nint session, string searchPath);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern ulong SymLoadModuleExW(nint session, nint file, string imageName, string? moduleName,
        ulong imageBase, uint imageSize, nint data, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true)]
    private static extern bool SymUnloadModule64(nint session, ulong imageBase);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true)]
    private static extern bool SymFromAddr(nint session, ulong address, out ulong displacement, SymbolInfo* symbol);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dbghelp.dll", ExactSpelling = true)]
    private static extern RuntimeFunction* SymFunctionTableAccess64(nint session, ulong address);
}
