// Portions of the /proc/maps and perf sample-ID trailer parsing are adapted from Ultra.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;
using Picollo.PerfEvent;
using Picollo.Profiler.IpResolution;
using MappingFile = Picollo.Profiler.IpResolution.NativeResolvedModule.MappingFile;

namespace Picollo.Profiler.PerfEvent;

internal sealed partial class PerfEventSampler
{
    // Mappings also identify modules with no symbols and guard against IP reuse after a reload.
    private readonly IpRangeLookup<NativeResolvedModule> _mappings = new();

    private readonly Dictionary<MappingFile, ElfSymbolReader?> _elfReaders = new();

    internal void ReadExecutableMappings()
    {
        try
        {
            var maps = File.ReadAllText($"/proc/{_processId}/maps");
            Span<Range> fields = stackalloc Range[6];
            foreach (var line in maps.AsSpan().EnumerateLines())
            {
                // The first five columns are fixed. The remaining pathname can contain spaces or be absent.
                int count = line.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries);
                if (count < 5 || line[fields[1]] is not [_, _, 'x', ..])
                    continue;

                var addresses = line[fields[0]];
                var device = line[fields[3]];
                int dash = addresses.IndexOf('-');
                int colon = device.IndexOf(':');
                const NumberStyles hex = NumberStyles.AllowHexSpecifier;
                var culture = CultureInfo.InvariantCulture;
                if (dash < 0 || colon < 0 ||
                    !ulong.TryParse(addresses[..dash], hex, culture, out var start) ||
                    !ulong.TryParse(addresses[(dash + 1)..], hex, culture, out var end) || end <= start ||
                    !ulong.TryParse(line[fields[2]], hex, culture, out var offset) ||
                    !uint.TryParse(device[..colon], hex, culture, out var major) ||
                    !uint.TryParse(device[(colon + 1)..], hex, culture, out var minor) ||
                    !ulong.TryParse(line[fields[4]], NumberStyles.None, culture, out var inode))
                    continue;

                var path = count == 6 ? line[fields[5]].TrimStart(' ').ToString() : string.Empty;
                AddMapping(start, end - start, offset, path, (major, minor, inode), null, fromSnapshot: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "Cannot read executable mappings for process {Pid}", _processId);
        }
    }

    private void OnMappingRecord(PerfEventRecord record)
    {
        var payload = record.Payload;
        bool mmap2 = record.Header.Type == PerfEventType.PERF_RECORD_MMAP2;
        int filenameOffset = mmap2 ? 64 : 32;
        const int sampleIdSize = 24; // PERF_SAMPLE_TID, PERF_SAMPLE_TIME, PERF_SAMPLE_CPU
        if (payload.Length <= filenameOffset + sampleIdSize || BinaryPrimitives.ReadInt32LittleEndian(payload) != _processId)
            return;

        if ((record.Header.Misc & PerfRecordMisc.PERF_RECORD_MISC_MMAP_DATA) != 0 ||
            (mmap2 && (BinaryPrimitives.ReadUInt32LittleEndian(payload[56..]) & 4) == 0)) // PROT_EXEC
            return;

        var filename = payload[filenameOffset..^sampleIdSize];
        int terminator = filename.IndexOf((byte)0);
        if (terminator < 0)
            return;

        (uint, uint, ulong)? fileIdentity = null;
        string? buildId = null;
        if (mmap2)
        {
            if ((record.Header.Misc & PerfRecordMisc.PERF_RECORD_MISC_MMAP_BUILD_ID) != 0)
            {
                int size = payload[32];
                if (size is > 0 and <= 20)
                    buildId = Convert.ToHexStringLower(payload.Slice(36, size));
            }
            else
            {
                fileIdentity = (BinaryPrimitives.ReadUInt32LittleEndian(payload[32..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(payload[36..]), BinaryPrimitives.ReadUInt64LittleEndian(payload[40..]));
            }
        }

        ulong start = BinaryPrimitives.ReadUInt64LittleEndian(payload[8..]);
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(payload[16..]);
        ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(payload[24..]);
        AddMapping(start, length, offset, Encoding.UTF8.GetString(filename[..terminator]), fileIdentity, buildId);
    }

    private void AddMapping(ulong start, ulong length, ulong offset, string path,
        (uint Major, uint Minor, ulong Inode)? fileIdentity, string? buildId, bool fromSnapshot = false)
    {
        var range = new IpRange(start, length);
        if (range.Size != length || range.EndExclusive <= start)
            return;

        // A file mapping can be reported again under a different pathname.
        // Keep its published frames when the address range, file offset and backing file agree.
        if (_mappings.TryFind(start, out var existing) && existing.ModuleRange == range && existing.FileOffset == offset &&
            (existing.IsFileBacked || fromSnapshot) &&
            existing.MatchesFile(path, fileIdentity, buildId))
        {
            var file = existing.File;
            if ((file.Identity is null && fileIdentity.HasValue) || (file.BuildId is null && buildId is not null))
                existing.File = file with { Identity = file.Identity ?? fileIdentity, BuildId = file.BuildId ?? buildId };
            _mappings.AddOrReplaceRanges(existing);
            return;
        }

        _mappings.AddOrReplaceRanges(new NativeResolvedModule(new MappingFile(path, fileIdentity, buildId), range, offset));
    }

    public override bool TryGetCachedNativeMethod(ulong ip, [NotNullWhen(true)] out ResolvedNativeMethod? method)
    {
        if (_mappings.TryFind(ip, out var module))
            return module.TryGetCachedMethod(ip, out method);

        method = null;
        return false;
    }

    public override ResolvedNativeMethod? ResolveNativeMethod(ulong ip) =>
        _mappings.TryFindRange(ip, out var mapping)
            ? mapping.Owner.ResolveMethod(ip, new IpRange(mapping.Start, mapping.Length), _processId, _elfReaders)
            : null;
}
