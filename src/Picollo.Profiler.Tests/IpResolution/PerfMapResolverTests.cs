using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Picollo.Profiler.IpResolution;
using Shouldly;

namespace Picollo.Profiler.Tests.IpResolution;

[TestFixture]
public class PerfMapResolverTests
{
    [Test]
    public void ResolvesRandomIpsInsideSampleRanges()
    {
        var resolver = new PerfMapResolver("unused.map");
        (string Line, ulong Start, int Length, string Module, string Method)[] records =
        [
            ("0x7243e0248198 18 stub<949> Allocate<FixupPrecode>",
                0x7243e0248198, 0x18, "[jit]", "Allocate<FixupPrecode>"),
            ("0x7243e0291d00 59 instance void [Picollo] Picollo.Profiling.ProfilerConfiguration::.ctor()[QuickJitted]",
                0x7243e0291d00, 0x59, "Picollo", ".ctor"),
            ("0x7243e02dab00 359 instance bool [System.Text.Json] System.Text.Json.Utf8JsonReader::ConsumeValue(uint8)[OptimizedTier1]",
                0x7243e02dab00, 0x359, "System.Text.Json", "ConsumeValue"),
            ("0x7243e02dae80 1b instance valuetype System.ReadOnlySpan`1<!0> [System.Private.CoreLib] System.ReadOnlySpan`1[System.Byte]::Slice(int32)[OptimizedTier1]",
                0x7243e02dae80, 0x1b, "System.Private.CoreLib", "Slice"),
            ("0x7243e18a1638 18 stub<14538> Allocate<FixupPrecode>",
                0x7243e18a1638, 0x18, "[jit]", "Allocate<FixupPrecode>"),
            ("0x7243e02481c8 18 stub<951> Allocate<FixupPrecode>",
                0x7243e02481c8, 0x18, "[jit]", "Allocate<FixupPrecode>"),
            ("0x7243e02481b0 18 stub<950> Allocate<FixupPrecode>",
                0x7243e02481b0, 0x18, "[jit]", "Allocate<FixupPrecode>"),
        ];

        foreach (var record in records)
            resolver.OnNewLine(record.Line);

        resolver.RangeCount.ShouldBe(5);
        var stub = resolver.ResolveSymbol(records[0].Start, out _);
        stub.ShouldNotBeNull();
        stub.Method.ShouldBeNull();
        resolver.ResolveSymbol(records[4].Start, out _).ShouldBeSameAs(stub);

        var random = new Random(1234);
        foreach (var record in records)
        {
            for (int i = 0; i < 3; i++)
            {
                ulong ip = record.Start + (ulong)random.Next(1, record.Length);
                var symbol = resolver.ResolveSymbol(ip, out _);
                symbol.ShouldNotBeNull($"No symbol for IP 0x{ip:x}");
                var method = symbol.Method ??= symbol.CreateManagedMethod();
                method.MethodName.ShouldBe(record.Method);
                method.Module.ModuleName.ShouldBe(record.Module);
            }
        }
    }

    [Test]
    public void ParsesGenericReturnTypeAndParameters()
    {
        var method = ReadMethod(
            "0x7a4cd9eafe70 28b class System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1<!!0> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonMetadataServices::CreatePropertyInfoCore(class System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1<!!0>,class System.Text.Json.JsonSerializerOptions)[QuickJitted]",
            0x7a4cd9eafe70);

        method.Module.ModuleName.ShouldBe("System.Text.Json");
        method.MethodName.ShouldBe("CreatePropertyInfoCore");
        method.Metadata.DeclaringType.FullName.ShouldBe("System.Text.Json.Serialization.Metadata.JsonMetadataServices");
        method.Metadata.ReturnType!.FullName.ShouldBe("System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1<!!0>");
        method.Metadata.Parameters.Length.ShouldBe(2);
        method.Metadata.Parameters[0].Type.FullName.ShouldBe("System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1<!!0>");
        method.Metadata.Parameters[1].Type.FullName.ShouldBe("System.Text.Json.JsonSerializerOptions");
    }

    [Test]
    public void ParsesConstructorOnClosedGenericType()
    {
        var method = ReadMethod(
            "0x7a4cd9eb0120 41 instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::.ctor(class [System.Runtime]System.Type,class System.Text.Json.Serialization.Metadata.JsonTypeInfo,class System.Text.Json.JsonSerializerOptions)[QuickJitted]",
            0x7a4cd9eb0120);

        method.Module.ModuleName.ShouldBe("System.Text.Json");
        method.MethodName.ShouldBe(".ctor");
        method.Metadata.DeclaringType.FullName.ShouldBe("System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]");
        method.Metadata.ReturnType!.FullName.ShouldBe("void");
        method.Metadata.Parameters.Length.ShouldBe(3);
        method.Metadata.Parameters[0].Type.FullName.ShouldBe("System.Type");
        method.Metadata.Parameters[1].Type.FullName.ShouldBe("System.Text.Json.Serialization.Metadata.JsonTypeInfo");
        method.Metadata.Parameters[2].Type.FullName.ShouldBe("System.Text.Json.JsonSerializerOptions");
    }

    [Test]
    public void ParsesConstructorOnNestedCompilerGeneratedType()
    {
        var method = ReadMethod(
            "0x7a4cd9eb0570 1f instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1+<>c__DisplayClass9_0[System.DateTimeOffset]::.ctor()[QuickJitted]",
            0x7a4cd9eb0570);

        method.Module.ModuleName.ShouldBe("System.Text.Json");
        method.MethodName.ShouldBe(".ctor");
        method.Metadata.DeclaringType.FullName.ShouldBe("System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1+<>c__DisplayClass9_0[System.DateTimeOffset]");
        method.Metadata.ReturnType!.FullName.ShouldBe("void");
        method.Metadata.Parameters.ShouldBeEmpty();
    }

    [Test]
    public void KeepsCommaInsideGenericParameter()
    {
        var method = ReadMethod(
            "0x7a4cd9eb0320 2f instance void [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[System.DateTimeOffset]::set_Get(class [System.Runtime]System.Func`2<object,!0>)[QuickJitted]",
            0x7a4cd9eb0320);

        method.MethodName.ShouldBe("set_Get");
        method.Metadata.Parameters.Length.ShouldBe(1);
        method.Metadata.Parameters[0].Type.FullName.ShouldBe("System.Func`2<object,!0>");
    }

    [TestCase(
        "0x7a4cd9eb02f0 1c instance class [System.Runtime]System.Func`2<object,!0> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_Getter()[QuickJitted]",
        0x7a4cd9eb02f0UL, "get_Getter", "System.Func`2<object,!0>")]
    [TestCase(
        "0x7a4cd9eb0870 1c instance valuetype [System.Private.CoreLib]System.Nullable`1<valuetype System.Text.Json.Serialization.JsonIgnoreCondition> [System.Text.Json] System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]::get_IgnoreCondition()[QuickJitted]",
        0x7a4cd9eb0870UL, "get_IgnoreCondition", "System.Nullable`1<valuetype System.Text.Json.Serialization.JsonIgnoreCondition>")]
    public void ParsesDeclaringAssemblyAfterQualifiedReturnType(string line, ulong ip, string name, string returnType)
    {
        var method = ReadMethod(line, ip);

        method.Module.ModuleName.ShouldBe("System.Text.Json");
        method.MethodName.ShouldBe(name);
        method.Metadata.DeclaringType.FullName.ShouldBe("System.Text.Json.Serialization.Metadata.JsonPropertyInfoValues`1[System.DateTimeOffset]");
        method.Metadata.ReturnType!.FullName.ShouldBe(returnType);
        method.Metadata.Parameters.ShouldBeEmpty();
    }

    // Insertion

    [Test]
    public void AddsFirstRange()
    {
        var resolver = new PerfMapResolver("unused.map");

        AddRange(resolver, 0x10, 0x20, "A");

        AssertRanges(resolver, (0x10, 0x20, "A"));
        AssertCounts(resolver, total: 1);
    }

    [Test]
    public void KeepsDisjointRangesForSameSymbol()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");

        AddRange(resolver, 0x30, 0x40, "A");

        AssertRanges(resolver, (0x10, 0x20, "A"), (0x30, 0x40, "A"));
        AssertCounts(resolver, total: 2);
    }

    [Test]
    public void KeepsDuplicateAsOneRange()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");

        AddRange(resolver, 0x10, 0x20, "A");

        AssertRanges(resolver, (0x10, 0x20, "A"));
        AssertCounts(resolver, total: 2);
    }

    // Adjacency

    [Test]
    public void MergesLeftWithAHigherRangePresent()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");
        AddRange(resolver, 0x40, 0x50, "B");

        AddRange(resolver, 0x20, 0x30, "A");

        AssertRanges(resolver, (0x10, 0x30, "A"), (0x40, 0x50, "B"));
        AssertCounts(resolver, total: 3, left: 1);
    }

    [Test]
    public void MergesRight()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x20, 0x30, "A");

        AddRange(resolver, 0x10, 0x20, "A");

        AssertRanges(resolver, (0x10, 0x30, "A"));
        AssertCounts(resolver, total: 2, right: 1);
    }

    [Test]
    public void FillsHoleBetweenRangesOfSameSymbol()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");
        AddRange(resolver, 0x30, 0x40, "A");

        AddRange(resolver, 0x20, 0x30, "A");

        AssertRanges(resolver, (0x10, 0x40, "A"));
        AssertCounts(resolver, total: 3, left: 1, right: 1, holes: 1);
    }

    [Test]
    public void KeepsAdjacentDifferentSymbols()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");
        AddRange(resolver, 0x30, 0x40, "C");

        AddRange(resolver, 0x20, 0x30, "B");

        AssertRanges(resolver, (0x10, 0x20, "A"), (0x20, 0x30, "B"), (0x30, 0x40, "C"));
        AssertCounts(resolver, total: 3);
    }

    [Test]
    public void MergesOnlyLeftWhenRightOwnerDiffers()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");
        AddRange(resolver, 0x30, 0x40, "B");

        AddRange(resolver, 0x20, 0x30, "A");

        AssertRanges(resolver, (0x10, 0x30, "A"), (0x30, 0x40, "B"));
        AssertCounts(resolver, total: 3, left: 1);
    }

    [Test]
    public void MergesOnlyRightWhenLeftOwnerDiffers()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");
        AddRange(resolver, 0x30, 0x40, "B");

        AddRange(resolver, 0x20, 0x30, "B");

        AssertRanges(resolver, (0x10, 0x20, "A"), (0x20, 0x40, "B"));
        AssertCounts(resolver, total: 3, right: 1);
    }

    // Overlap

    [Test]
    public void ExtendsOverlappingRangeToTheRight()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x30, "A");

        AddRange(resolver, 0x20, 0x40, "A");

        AssertRanges(resolver, (0x10, 0x40, "A"));
        AssertCounts(resolver, total: 2);
    }

    [Test]
    public void ExtendsOverlappingRangeToTheLeft()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x20, 0x40, "A");

        AddRange(resolver, 0x10, 0x30, "A");

        AssertRanges(resolver, (0x10, 0x40, "A"));
        AssertCounts(resolver, total: 2);
    }

    [Test]
    public void DifferentSymbolOverlapsOnTheLeft()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x30, "A");

        AddRange(resolver, 0x20, 0x40, "B");

        AssertRanges(resolver, (0x10, 0x20, "A"), (0x20, 0x40, "B"));
        AssertCounts(resolver, total: 2);
    }

    [Test]
    public void DifferentSymbolOverlapsOnTheRight()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x20, 0x40, "A");

        AddRange(resolver, 0x10, 0x30, "B");

        AssertRanges(resolver, (0x10, 0x30, "B"), (0x30, 0x40, "A"));
        AssertCounts(resolver, total: 2);
    }

    [Test]
    public void DifferentSymbolPunchesHoleInExistingRange()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x40, "A");
        var original = resolver.ResolveSymbol(0x10, out _);
        original.ShouldNotBeNull();

        AddRange(resolver, 0x20, 0x30, "B");

        AssertRanges(resolver, (0x10, 0x20, "A"), (0x20, 0x30, "B"), (0x30, 0x40, "A"));
        resolver.ResolveSymbol(0x10, out _).ShouldBeSameAs(original);
        resolver.ResolveSymbol(0x30, out _).ShouldBeSameAs(original);
        AssertCounts(resolver, total: 2);
    }

    [Test]
    public void ReplacesCoverageAcrossMultipleOwners()
    {
        var resolver = new PerfMapResolver("unused.map");
        AddRange(resolver, 0x10, 0x20, "A");
        AddRange(resolver, 0x30, 0x40, "B");
        AddRange(resolver, 0x50, 0x60, "C");

        AddRange(resolver, 0x18, 0x58, "D");

        AssertRanges(resolver, (0x10, 0x18, "A"), (0x18, 0x58, "D"), (0x58, 0x60, "C"));
        AssertCounts(resolver, total: 4);
    }

    [Test]
    [Explicit("Set the perf-map path before running this test.")]
    public async Task MeasurePerfMapIndexingTime()
    {
        const string path = @"C:\temp\perf-1643911.map";
        Assert.That(File.Exists(path), Is.True, "Set path to an existing perf-map file.");

        var resolver = new PerfMapResolver(path);
        var stopwatch = Stopwatch.StartNew();
        await resolver.TailAsync(CancellationToken.None, waitForMoreLines: false);
        stopwatch.Stop();

        TestContext.Progress.WriteLine($"Indexed {path} in {stopwatch.Elapsed.TotalSeconds:F3} s");
        TestContext.Progress.WriteLine($"Symbols: {resolver.MethodCount}, indexed ranges: {resolver.RangeCount}, input ranges: {resolver.TotalRangeCount}");
        TestContext.Progress.WriteLine($"Left merges: {resolver.LeftMergeCount}, right merges: {resolver.RightMergeCount}, holes filled: {resolver.HoleFillCount}");
        resolver.DroppedLineCount.ShouldBe(0);
    }

    [Test]
    [Explicit("Set the perf-map path before running this test.")]
    public void CreatesMetadataForEverySymbolInPerfMap()
    {
        const string path = @"C:\temp\perf-1643911.map";
        Assert.That(File.Exists(path), Is.True, "Set path to an existing perf-map file.");

        var resolver = new PerfMapResolver(path);
        var symbols = new HashSet<PerfMapResolver.PerfMapSymbol>();
        var failures = new List<string>();
        int lineNumber = 0;
        foreach (var line in File.ReadLines(path))
        {
            lineNumber++;
            int previousCount = resolver.TotalRangeCount;
            resolver.OnNewLine(line);
            if (resolver.TotalRangeCount == previousCount)
            {
                failures.Add($"Line {lineNumber} was not indexed: {line}");
                continue;
            }

            var fields = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            var address = fields[0].AsSpan();
            if (address.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                address = address[2..];

            ulong ip = ulong.Parse(address, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (resolver.ResolveSymbol(ip, out _) is not { } symbol)
            {
                failures.Add($"Line {lineNumber} did not resolve at IP 0x{ip:x}: {line}");
                continue;
            }

            if (!symbols.Add(symbol))
                continue;

            try
            {
                var method = symbol.CreateManagedMethod();
                bool isStub = fields[2].StartsWith("stub<", StringComparison.Ordinal);
                var metadata = method.Metadata;
                if (string.IsNullOrEmpty(metadata.Name) || (isStub
                        ? !ReferenceEquals(method.Module, ManagedResolvedModule.Jit)
                        : metadata.ReturnType is null || string.IsNullOrEmpty(metadata.DeclaringType.Name)))
                    failures.Add($"Line {lineNumber} did not produce the expected metadata: {line}");
            }
            catch (Exception ex)
            {
                failures.Add($"Line {lineNumber} failed to create metadata: {line}{Environment.NewLine}{ex}");
            }
        }

        TestContext.Progress.WriteLine($"Checked {resolver.TotalRangeCount} ranges and {symbols.Count} symbols in {path}");
        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
        symbols.Count.ShouldBeGreaterThan(0);
        resolver.DroppedLineCount.ShouldBe(0);
    }

    private static ManagedResolvedMethod ReadMethod(string line, ulong ip)
    {
        var resolver = new PerfMapResolver("unused.map");
        resolver.OnNewLine(line);
        var symbol = resolver.ResolveSymbol(ip, out _);
        symbol.ShouldNotBeNull($"Expected a symbol at IP 0x{ip:x}");
        return symbol.CreateManagedMethod();
    }

    private static void AddRange(PerfMapResolver resolver, ulong start, ulong endExclusive, string name) =>
        resolver.OnNewLine($"0x{start:x} {endExclusive - start:x} stub<1> {name}");

    private static void AssertRanges(PerfMapResolver resolver,
        params (ulong Start, ulong EndExclusive, string Name)[] expected)
    {
        resolver.RangeCount.ShouldBe(expected.Length);
        var symbols = new Dictionary<string, PerfMapResolver.PerfMapSymbol>();
        int index = 0;
        for (ulong ip = expected[0].Start - 1; ip <= expected[^1].EndExclusive; ip++)
        {
            if (index < expected.Length && ip == expected[index].EndExclusive)
                index++;

            var symbol = resolver.ResolveSymbol(ip, out _);
            if (index == expected.Length || ip < expected[index].Start)
            {
                symbol.ShouldBeNull($"Expected a gap at IP 0x{ip:x}");
                continue;
            }

            symbol.ShouldNotBeNull($"Expected a symbol at IP 0x{ip:x}");
            symbol.Name.ShouldBe(expected[index].Name, $"Wrong owner at IP 0x{ip:x}");
            if (symbols.TryGetValue(symbol.Name, out var previous))
                symbol.ShouldBeSameAs(previous);
            else
                symbols.Add(symbol.Name, symbol);
        }
    }

    private static void AssertCounts(PerfMapResolver resolver, int total, int left = 0, int right = 0, int holes = 0)
    {
        resolver.TotalRangeCount.ShouldBe(total);
        resolver.LeftMergeCount.ShouldBe(left);
        resolver.RightMergeCount.ShouldBe(right);
        resolver.HoleFillCount.ShouldBe(holes);
    }
}
