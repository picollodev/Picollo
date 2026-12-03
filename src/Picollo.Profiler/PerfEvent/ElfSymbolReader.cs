// ELF symbol-table loading, alias selection, and PT_LOAD translation adapted from Ultra's ElfSymbolReader.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Hashing;
using System.Text;
using Microsoft.Extensions.Logging;
using Picollo.Profiler.IpResolution;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Picollo.Profiler.PerfEvent;

internal sealed class ElfSymbolReader
{
    private static readonly ILogger Log = Logger.ForType<ElfSymbolReader>();

    private readonly record struct Segment(ulong Offset, ulong Size, ulong Address);
    private readonly record struct Section(uint NameOffset, uint Type, ulong Offset, ulong Size, uint Link, ulong EntrySize);
    private readonly record struct DebugLink(string Name, uint Crc);

    private readonly Segment[] _segments;
    private readonly ResolvedNativeSymbol[] _functions;
    private readonly uint _maxFunctionSize;
    private readonly DebugLink? _debugLink;
    private Dictionary<string, ElfSymbolReader?>? _debugFiles;
    public string? BuildId { get; }

    private ElfSymbolReader(Segment[] segments, ResolvedNativeSymbol[] functions, string? buildId, DebugLink? debugLink)
    {
        _segments = segments;
        _functions = functions;
        foreach (var function in functions)
            _maxFunctionSize = Math.Max(_maxFunctionSize, function.Size);
        BuildId = buildId;
        _debugLink = debugLink;
    }

    // Debug files supply symbol addresses. The loaded image supplies the PT_LOAD translation.
    public bool TryResolve(ElfSymbolReader symbolSource, ulong fileOffset, IpRange liveRange, ulong ip,
        out ResolvedNativeSymbol symbol, out bool wholeRange)
    {
        var functions = symbolSource._functions;
        for (int segmentIndex = _segments.Length - 1; segmentIndex >= 0; segmentIndex--)
        {
            var segment = _segments[segmentIndex];
            if (fileOffset < segment.Offset || fileOffset - segment.Offset >= segment.Size)
                continue;

            ulong address = segment.Address + (fileOffset - segment.Offset);
            int lo = 0;
            int hi = functions.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (functions[mid].Start <= address)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            // Within one source, a later start takes priority over an overlapping earlier one.
            for (int i = lo - 1; i >= 0; i--)
            {
                var function = functions[i];
                ulong offset = address - function.Start;
                if (function.Start < segment.Address || offset >= symbolSource._maxFunctionSize)
                    break;
                if (offset >= function.Size || function.Size > segment.Size - (function.Start - segment.Address))
                    continue;

                if (offset > ip - liveRange.Start)
                    continue;

                ulong start = ip - offset;
                if (function.Size > liveRange.EndExclusive - start)
                    continue;

                symbol = function with { Start = start, Offset = (uint)offset };
                wholeRange = _segments.Length == 1 &&
                    (i + 1 == functions.Length || functions[i + 1].Start - function.Start >= function.Size);
                return true;
            }
        }

        symbol = default;
        wholeRange = false;
        return false;
    }

    public IEnumerable<ElfSymbolReader> GetSymbolSources(string? imagePath)
    {
        if (imagePath is not null)
        {
            var symbolsCache = Path.Combine(PicolloConstants.PicolloHome, PicolloConstants.SymbolsCache);
            if (BuildId is { Length: > 2 } id)
            {
                if (TryOpenDebugFile($"/usr/lib/debug/.build-id/{id[..2]}/{id[2..]}.debug", id, null, out var byId))
                    yield return byId;

                // dotnet-symbol pads 8–20 byte ELF build IDs to 20 bytes in cache keys.
                if (id.Length is >= 16 and <= 40 &&
                    TryOpenDebugFile(Path.Combine(symbolsCache, "_.debug", $"elf-buildid-sym-{id.PadRight(40, '0')}", "_.debug"),
                        id, null, out var cached))
                    yield return cached;
            }

            if (_debugLink is { } link && Path.GetDirectoryName(imagePath) is { } directory)
            {
                var debugDirectory = Path.Join("/usr/lib/debug", directory);
                foreach (var path in new[]
                         {
                             Path.Combine(directory, link.Name),
                             Path.Combine(directory, ".debug", link.Name),
                             Path.Combine(symbolsCache, link.Name),
                             Path.Combine(debugDirectory, link.Name)
                         })
                {
                    if (TryOpenDebugFile(path, null, link.Crc, out var byLink))
                        yield return byLink;
                }
                // The old resolver also accepted the mirrored image path with a .debug suffix.
                var imageDebugName = Path.GetFileName(imagePath) + ".debug";
                if (imageDebugName != link.Name &&
                    TryOpenDebugFile(Path.Combine(debugDirectory, imageDebugName), null, link.Crc, out var mirrored))
                    yield return mirrored;
            }
        }
        yield return this;
    }

    private bool TryOpenDebugFile(string path, string? id, uint? crc, [NotNullWhen(true)] out ElfSymbolReader? reader)
    {
        _debugFiles ??= new();
        if (!_debugFiles.TryGetValue(path, out reader))
        {
            TryOpen(path, id, out reader, crc);
            _debugFiles.Add(path, reader);
        }
        return reader is not null;
    }

    public static bool TryOpen(string path, string? expectedBuildId, [NotNullWhen(true)] out ElfSymbolReader? reader,
        uint? expectedCrc = null)
    {
        reader = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (expectedCrc is { } checksum)
            {
                var crc = new Crc32();
                crc.Append(stream);
                if (crc.GetCurrentHashAsUInt32() != checksum)
                    return false;
                stream.Position = 0;
            }
            if (!TryRead(stream, expectedBuildId, out reader))
                return false;

            if (reader._functions.Length > 0 && Log.IsEnabled(LogLevel.Debug))
                Log.LogDebug("Loaded {SymbolCount} ELF function symbols from {Path}", reader._functions.Length, path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryRead(Stream stream, string? expectedBuildId, [NotNullWhen(true)] out ElfSymbolReader? reader,
        bool exportsOnly = false)
    {
        reader = null;
        Span<byte> header = stackalloc byte[64];
        stream.ReadExactly(header);
        if (!header[..6].SequenceEqual("\u007fELF\u0002\u0001"u8))
            return false;

        ulong length = (ulong)stream.Length;
        ulong phoff = ReadUInt64LittleEndian(header[32..]);
        ulong shoff = ReadUInt64LittleEndian(header[40..]);
        ushort phsize = ReadUInt16LittleEndian(header[54..]), phnum = ReadUInt16LittleEndian(header[56..]);
        ushort shsize = ReadUInt16LittleEndian(header[58..]), shnum = ReadUInt16LittleEndian(header[60..]);
        if ((phnum != 0 && phsize < 56) || phoff > length || (ulong)phnum * phsize > length - phoff ||
            (shnum != 0 && shsize < 64) || shoff > length || (ulong)shnum * shsize > length - shoff)
            return false;

        var segments = new List<Segment>();
        string? buildId = null;
        Span<byte> entry = stackalloc byte[64];
        for (int i = 0; i < phnum; i++)
        {
            stream.Position = (long)(phoff + (ulong)i * phsize);
            stream.ReadExactly(entry[..56]);
            uint type = ReadUInt32LittleEndian(entry);
            ulong offset = ReadUInt64LittleEndian(entry[8..]);
            ulong address = ReadUInt64LittleEndian(entry[16..]);
            ulong size = ReadUInt64LittleEndian(entry[32..]);
            if (offset > length || size > length - offset)
                continue;
            if (type == 1 && (ReadUInt32LittleEndian(entry[4..]) & 1) != 0 && size <= ulong.MaxValue - address)
                segments.Add(new Segment(offset, size, address));
            else if (type == 4 && buildId is null && size is > 0 and <= 1 << 20)
                buildId = ReadBuildId(ReadTable(stream, offset, size));
        }
        var sections = new Section[shnum];
        for (int i = 0; i < shnum; i++)
        {
            stream.Position = (long)(shoff + (ulong)i * shsize);
            stream.ReadExactly(entry);
            sections[i] = new Section(ReadUInt32LittleEndian(entry), ReadUInt32LittleEndian(entry[4..]), ReadUInt64LittleEndian(entry[24..]),
                ReadUInt64LittleEndian(entry[32..]), ReadUInt32LittleEndian(entry[40..]), ReadUInt64LittleEndian(entry[56..]));
            var section = sections[i];
            if (buildId is null && section.Type == 7 && section.Size is > 0 and <= 1 << 20)
                buildId = ReadBuildId(ReadTable(stream, section.Offset, section.Size));
        }
        if (expectedBuildId is not null && expectedBuildId != buildId)
            return false;

        int index = exportsOnly ? -1 : Array.FindIndex(sections, s => s.Type == 2); // SHT_SYMTAB
        if (index < 0)
            index = Array.FindIndex(sections, s => s.Type == 11); // SHT_DYNSYM
        ResolvedNativeSymbol[] functions = [];
        if (index >= 0)
        {
            var table = sections[index];
            if (table.Link >= (uint)sections.Length || table.EntrySize < 24 || table.EntrySize > int.MaxValue)
                return false;

            var names = sections[table.Link];
            if (names.Type != 3)
                return false;
            functions = ReadFunctions(ReadTable(stream, table.Offset, table.Size), (int)table.EntrySize,
                ReadTable(stream, names.Offset, names.Size));
        }

        var debugLink = exportsOnly ? null : ReadDebugLink(stream, sections, ReadUInt16LittleEndian(header[62..]));
        reader = new ElfSymbolReader(segments.ToArray(), functions, buildId, debugLink);
        return true;
    }

    private static DebugLink? ReadDebugLink(Stream stream, Section[] sections, ushort nameTableIndex)
    {
        if (nameTableIndex >= sections.Length || sections[nameTableIndex] is not { Type: 3 } names)
            return null;
        var length = (ulong)stream.Length;
        if (names.Offset > length || names.Size > length - names.Offset || names.Size > 1 << 20)
            return null;
        var sectionNames = ReadTable(stream, names.Offset, names.Size);
        foreach (var section in sections)
        {
            if (section.Type != 1 || section.NameOffset >= sectionNames.Length ||
                !sectionNames.AsSpan((int)section.NameOffset).StartsWith(".gnu_debuglink\0"u8) ||
                section.Offset > length || section.Size > length - section.Offset || section.Size is < 8 or > 4096)
                continue;

            var link = ReadTable(stream, section.Offset, section.Size).AsSpan();
            int end = link.IndexOf((byte)0);
            if (end <= 0 || ((end + 4) & ~3) != link.Length - 4 || link[..end].Contains((byte)'/'))
                return null;
            return new DebugLink(Encoding.UTF8.GetString(link[..end]), ReadUInt32LittleEndian(link[^4..]));
        }
        return null;
    }

    private static byte[] ReadTable(Stream stream, ulong offset, ulong size)
    {
        ulong length = (ulong)stream.Length;
        if (offset > length || size > length - offset || size > 256 * 1024 * 1024)
            throw new InvalidDataException("Invalid ELF table extent.");

        var table = new byte[(int)size];
        stream.Position = (long)offset;
        stream.ReadExactly(table);
        return table;
    }

    private static ResolvedNativeSymbol[] ReadFunctions(ReadOnlySpan<byte> entries, int stride, ReadOnlySpan<byte> names)
    {
        var functions = new List<ResolvedNativeSymbol>();
        while (entries.Length >= stride)
        {
            var entry = entries[..stride];
            entries = entries[stride..];
            uint nameOffset = ReadUInt32LittleEndian(entry);
            int type = entry[4] & 15;
            ulong start = ReadUInt64LittleEndian(entry[8..]);
            ulong size = ReadUInt64LittleEndian(entry[16..]);
            if (type is not (2 or 10) || ReadUInt16LittleEndian(entry[6..]) == 0 || nameOffset >= (uint)names.Length ||
                start == 0 || size is 0 or > uint.MaxValue)
                continue;

            var name = names[(int)nameOffset..];
            int end = name.IndexOf((byte)0);
            if (end > 0)
                functions.Add(new ResolvedNativeSymbol(Encoding.UTF8.GetString(name[..end]), start, 0, (uint)size));
        }

        functions.Sort(static (a, b) =>
        {
            int order = a.Start.CompareTo(b.Start);
            if (order != 0) return order;
            order = b.Size.CompareTo(a.Size);
            if (order != 0) return order;
            int aPrefix = a.Name.Length - a.Name.AsSpan().TrimStart('_').Length;
            int bPrefix = b.Name.Length - b.Name.AsSpan().TrimStart('_').Length;
            return aPrefix != bPrefix ? aPrefix.CompareTo(bPrefix) : string.CompareOrdinal(a.Name, b.Name);
        });
        // The first symbol at each start is the preferred alias.
        int count = 0;
        for (int i = 0; i < functions.Count; i++)
            if (count == 0 || functions[count - 1].Start != functions[i].Start)
                functions[count++] = functions[i];
        functions.RemoveRange(count, functions.Count - count);
        return functions.ToArray();
    }

    private static string? ReadBuildId(ReadOnlySpan<byte> notes)
    {
        while (notes.Length >= 12)
        {
            uint nameSize = ReadUInt32LittleEndian(notes);
            uint descSize = ReadUInt32LittleEndian(notes[4..]);
            uint type = ReadUInt32LittleEndian(notes[8..]);
            notes = notes[12..];
            ulong paddedName = ((ulong)nameSize + 3) & ~3UL;
            ulong total = paddedName + (((ulong)descSize + 3) & ~3UL);
            if (total > (ulong)notes.Length)
                break;
            if (type == 3 && nameSize == 4 && notes[..4].SequenceEqual("GNU\0"u8) && descSize > 0)
                return Convert.ToHexStringLower(notes.Slice((int)paddedName, (int)descSize));
            notes = notes[(int)total..];
        }
        return null;
    }

    public static bool TryOpenVdso(int processId, IpRange mapping, [NotNullWhen(true)] out ElfSymbolReader? reader)
    {
        reader = null;
        if (mapping.Size > 1024 * 1024 || mapping.Start > long.MaxValue)
            return false;

        try
        {
            // On Linux x64 each auxiliary vector entry is a pair of unsigned 64-bit words.
            ReadOnlySpan<byte> auxv = File.ReadAllBytes($"/proc/{processId}/auxv");
            const ulong AT_SYSINFO_EHDR = 33;
            while (auxv.Length >= 16)
            {
                ulong type = ReadUInt64LittleEndian(auxv);
                if (type == 0)
                    break;
                if (type == AT_SYSINFO_EHDR)
                {
                    if (ReadUInt64LittleEndian(auxv[8..]) != mapping.Start)
                        return false;

                    // Snapshot only this mapping. A failed read leaves the module-only frame usable.
                    using var memory = File.OpenHandle($"/proc/{processId}/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var image = new byte[(int)mapping.Size];
                    if (RandomAccess.Read(memory, image, (long)mapping.Start) != image.Length)
                        return false;

                    using var stream = new MemoryStream(image, writable: false);
                    return TryRead(stream, null, out reader, exportsOnly: true);
                }
                auxv = auxv[16..];
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
        return false;
    }
}
