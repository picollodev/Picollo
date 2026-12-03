using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.NETCore.Client;
using Picollo.PerfEvent;
using Picollo.Profiling;

namespace Picollo.Runner;

public static class ProfilerTests
{
    private static long s_nativeCallChecksum;
    private static int s_hashChecksum;
    private static int s_managedChecksum;
    private static byte[] _arr = new byte[100_000];
    private static readonly JsonSerializerOptions s_jsonOptions = new();

    public static void AttachProfilerSample()
    {
        Thread.CurrentThread.Name = "Picollo Attach Sample";
        
        var profilerSession = ProfilerClient.AttachProfiler(new ProfilerConfiguration
        {
            OnAttachState = ProfilerState.DryRun,
            SessionName = "Sample attach",
            ThreadNameFilter = ["picollo"],
            DiagnosticsFlags = DiagnosticsFlags.WithDebug | DiagnosticsFlags.WithConsole | DiagnosticsFlags.WithFile |
                               DiagnosticsFlags.WithNetMapsCopy,
            EnablePerfMapOnAttach = true,
        });

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        Task.Run(async () =>
        {
            await Task.Delay(2000);
            profilerSession.SendStart("Start segment");
        });

        Workload2(cts.Token);

        profilerSession.Dispose();
    }

    private static volatile int n256 = 1000;
    private static volatile int n512 = 500;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Workload()
    {
        CpuUtils.AddChain256(n256);
        CpuUtils.AddChain512(n512);

        // _arr = new byte[8192];
        // Random.Shared.NextBytes(_arr);

        var sum = _arr.Sum(x => (int)x);
        if (sum < 0)
            throw new Exception();

        for (int i = 0; i < 50; i++)
        {
            _arr.AsSpan().Clear();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Workload2(CancellationToken cancellationToken)
    {
        const int valueRange = 100_000_000;
        const int repeatsPerPayload = 16;
        const int iterationsPerPayload = 32_000;
        const int keyShift = 12;
        const int flushLineThreshold = 512;
        TimeSpan flushInterval = TimeSpan.FromMilliseconds(15);

        using var payloads = new BlockingCollection<string>(boundedCapacity: 4);
        string tempDirectory = Path.Combine(Path.GetTempPath(), "Picollo.Workload2");
        Directory.CreateDirectory(tempDirectory);
        string sumsFilePath = Path.Combine(tempDirectory, "sums.log");

        var workerThread = new Thread(() =>
        {
            Thread.CurrentThread.Name = "Picollo Workload2 Worker renamed";
            var flatValues = new List<long>();
            var pendingLines = new StringBuilder(capacity: 1024);
            int pendingLineCount = 0;
            var flushStopwatch = Stopwatch.StartNew();
            using var stream = new FileStream(
                sumsFilePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096);
            using var writer = new StreamWriter(stream);

            foreach (string payload in payloads.GetConsumingEnumerable())
            {
                var dictionary = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<long, List<long>>>(payload)
                                 ?? new Dictionary<long, List<long>>();

                for (int i = 0; i < repeatsPerPayload; i++)
                {
                    long sum = SumDictionaryValues(dictionary, flatValues);
                    AppendSum(writer, stream, pendingLines, ref pendingLineCount, flushStopwatch, flushInterval, flushLineThreshold, sum);
                }
            }

            FlushPendingSums(writer, stream, pendingLines, ref pendingLineCount, flushStopwatch);
        })
        {
            IsBackground = true,
            Name = "Picollo Workload2 Worker"
        };

        var rng = new Random(42);
        var hashInput = new byte[64 * 1024];
        var lookup = new Dictionary<int, int>(32_768);
        for (int i = 0; i < 32_768; i++)
            lookup.Add(i, i * 3);

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stopExpressions = new CancellationTokenSource();
        var expressionThread = new Thread(() =>
        {
            int value = 1;
            var stop = stopExpressions.Token;
            while (!stop.IsCancellationRequested)
                value = SampleCompiledExpression(value, stop);
        })
        {
            IsBackground = true,
            Name = "Picollo Expressions"
        };

        workerThread.Start();
        expressionThread.Start();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SampleClockAndNativeCalls();
                SampleRandomAndHash(rng, hashInput, sha256);

                // Reuse the random bytes as lookup keys and sort them after hashing.
                var values = MemoryMarshal.Cast<byte, int>(hashInput.AsSpan());
                int checksum = SampleDictionaryLookups(lookup, values) ^ SampleSpanSort(values);
                Volatile.Write(ref s_managedChecksum, checksum);

                var dictionary = new Dictionary<long, List<long>>();

                for (int i = 0; i < iterationsPerPayload; i++)
                {
                    long value = rng.Next(0, valueRange + 1);
                    long key = value >> keyShift;

                    if (!dictionary.TryGetValue(key, out var list))
                    {
                        list = new List<long>();
                        dictionary.Add(key, list);
                    }

                    if (!list.Contains(value))
                        list.Add(value);
                }

                string payload = JsonSerializer.Serialize(dictionary, s_jsonOptions);
                payloads.Add(payload, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            stopExpressions.Cancel();
            payloads.CompleteAdding();
            expressionThread.Join();
            workerThread.Join();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumDictionaryValues(Dictionary<long, List<long>> dictionary, List<long> flatValues)
    {
        flatValues.Clear();
        foreach (List<long> list in dictionary.Values)
            flatValues.AddRange(list);

        flatValues.Sort();

        long sum = 0;
        foreach (long value in flatValues)
            sum += value;

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AppendSum(
        StreamWriter writer,
        FileStream stream,
        StringBuilder pendingLines,
        ref int pendingLineCount,
        Stopwatch flushStopwatch,
        TimeSpan flushInterval,
        int flushLineThreshold,
        long sum)
    {
        pendingLines.Append(sum);
        pendingLines.AppendLine();
        pendingLineCount++;

        if (pendingLineCount >= flushLineThreshold || flushStopwatch.Elapsed >= flushInterval)
            FlushPendingSums(writer, stream, pendingLines, ref pendingLineCount, flushStopwatch);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FlushPendingSums(
        StreamWriter writer,
        FileStream stream,
        StringBuilder pendingLines,
        ref int pendingLineCount,
        Stopwatch flushStopwatch)
    {
        if (pendingLineCount == 0)
            return;

        writer.Write(pendingLines);
        writer.Flush();
        stream.Flush(flushToDisk: true);

        pendingLines.Clear();
        pendingLineCount = 0;
        flushStopwatch.Restart();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SampleClockAndNativeCalls()
    {
        long checksum = SampleClock();
        for (int i = 0; i < 250_000; i++)
            checksum += CpuUtils.GetCpu();

        if (PerfEventCounterSession.IsSupported)
            checksum += SampleCpuPmuInfo();

        Volatile.Write(ref s_nativeCallChecksum, checksum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SampleClock()
    {
        long checksum = 0;
        for (int i = 0; i < 125_000; i++)
            checksum ^= DateTime.UtcNow.Ticks;

        return checksum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SampleCpuPmuInfo()
    {
        long checksum = 0;
        for (int i = 0; i < 1_638; i++)
        {
            PerfEventCounterSession.TryGetNumberOfCounters(out uint fixedCounters, out uint programmableCounters);
            checksum += fixedCounters + programmableCounters;
        }

        return checksum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SampleRandomAndHash(Random rng, byte[] input, IncrementalHash sha256)
    {
        rng.NextBytes(input);
        for (int i = 0; i < 21; i++)
            sha256.AppendData(input);

        Span<byte> digest = stackalloc byte[32];
        sha256.GetHashAndReset(digest);
        Volatile.Write(ref s_hashChecksum, digest[0]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SampleDictionaryLookups(Dictionary<int, int> lookup, ReadOnlySpan<int> values)
    {
        int sum = 0;
        for (int pass = 0; pass < 16; pass++)
        {
            foreach (int value in values)
            {
                int key = (value + pass) & 0xffff;
                if (lookup.TryGetValue(key, out int found))
                    sum += found;
            }
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SampleSpanSort(Span<int> values)
    {
        values.Sort();
        return values[values.Length / 2];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SampleCompiledExpression(int value, CancellationToken stop)
    {
        long nextCompilation = Environment.TickCount64 + 500;
        Expression<Func<int, int>> expression = x => unchecked(x * 31 + 1);
        var step = expression.Compile();
        do
        {
            for (int i = 0; i < 32; i++)
                value = step(value);
        } while (Environment.TickCount64 < nextCompilation && !stop.IsCancellationRequested);

        return value;
    }
}