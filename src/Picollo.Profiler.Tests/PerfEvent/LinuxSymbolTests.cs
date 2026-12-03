using System;
using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Shouldly;
using Picollo.Profiler.PerfEvent;

namespace Picollo.Profiler.Tests.PerfEvent;

[TestFixture]
[Platform("Linux")]
public class LinuxSymbolTests
{
    private static string Library => Path.Combine(AppContext.BaseDirectory, "libpicollo_test_symbols.so");

    [SetUp]
    public void RequireSupportedArchitecture()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("PerfEventSampler supports Linux x64.");
    }

    [Test]
    public void MissingElfFileFallsBackToTheMappedModule()
    {
        var directory = Directory.CreateTempSubdirectory();
        string path = Path.Combine(directory.FullName, "removed.so");
        File.Copy(Library, path);
        var handle = NativeLibrary.Load(path);
        try
        {
            ulong start = (ulong)NativeLibrary.GetExport(handle, "exported_function");
            var sampler = new PerfEventSampler(Environment.ProcessId, 99);
            sampler.ReadExecutableMappings();
            File.Delete(path);

            var method = sampler.ResolveNativeMethod(start + 2)!;
            method.MethodName.ShouldBe("Unknown");
            method.Module.ModuleName.ShouldBe("removed.so");
            sampler.ResolveNativeMethod(start).ShouldBeSameAs(method);
        }
        finally
        {
            NativeLibrary.Free(handle);
            directory.Delete(true);
        }
    }

    [Test]
    public void ElfResolvesSizedFunctionsAndLeavesGapsAndUnsizedSymbolsModuleOnly()
    {
        var handle = NativeLibrary.Load(Library);
        try
        {
            ulong start = (ulong)NativeLibrary.GetExport(handle, "exported_function");
            var sampler = new PerfEventSampler(Environment.ProcessId, 99);
            sampler.ReadExecutableMappings();

            // Offsets are fixed by symbols.S.
            sampler.ResolveNativeMethod(start + 2)!.MethodName.ShouldBe("exported_function");
            var gap = sampler.ResolveNativeMethod(start + 4)!;
            gap.MethodName.ShouldBe("Unknown");
            gap.Module.ModuleName.ShouldBe(Path.GetFileName(Library));
            var local = sampler.ResolveNativeMethod(start + 11)!;
            local.MethodName.ShouldBe("local_function");
            sampler.ResolveNativeMethod(start + 8).ShouldBeSameAs(local);
            sampler.ResolveNativeMethod(start + 12).ShouldBeSameAs(gap);
            sampler.ResolveNativeMethod(start + 16).ShouldBeSameAs(gap);
            sampler.ResolveNativeMethod(start + 17).ShouldBeSameAs(gap);
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    [Test]
    public void VdsoResolvesDifferentExportsAndLeavesTheElfHeaderModuleOnly()
    {
        var handle = NativeLibrary.Load("linux-vdso.so.1");
        try
        {
            var sampler = new PerfEventSampler(Environment.ProcessId, 99);
            sampler.ReadExecutableMappings();

            foreach (string export in new[] { "__vdso_clock_gettime", "__vdso_gettimeofday", "__vdso_getcpu" })
            {
                ulong start = (ulong)NativeLibrary.GetExport(handle, export);
                var method = sampler.ResolveNativeMethod(start + 1)!;
                method.Module.ModuleName.ShouldBe("[vdso]");
                // The kernel may export several names at the same address.
                NativeLibrary.TryGetExport(handle, method.MethodName, out var namedAddress).ShouldBeTrue(export);
                ((ulong)namedAddress).ShouldBe(start);
                sampler.ResolveNativeMethod(start).ShouldBeSameAs(method);

                var header = sampler.ResolveNativeMethod(method.Module.ModuleRange.Start)!;
                header.MethodName.ShouldBe("Unknown");
                header.Module.ModuleName.ShouldBe("[vdso]");
            }
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }
}
