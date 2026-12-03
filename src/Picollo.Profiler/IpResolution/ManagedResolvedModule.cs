using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using Silhouette;

namespace Picollo.Profiler.IpResolution;

public class ManagedResolvedModule : ResolvedModule
{
    private static readonly ILogger Log = Logger.ForType<ManagedResolvedModule>();

    public ModuleId ModuleId { get; }
    public string AssemblySimpleName { get; }
    public Guid? Mvid { get; }
    internal ConcurrentDictionary<MdToken, ManagedResolvedMethod> Methods { get; } = new();

    public static readonly ManagedResolvedModule Dynamic =
        new(PicolloConstants.DynamicModuleName, PicolloConstants.DynamicModuleName, isDynamic: true);
    public static readonly ManagedResolvedModule Jit =
        new(PicolloConstants.JitModuleName, PicolloConstants.JitModuleName, isDynamic: true);

    internal SignatureTypeProvider? SignatureTypeProvider { get; }
    private readonly PEReader? _peReader;

    public ManagedResolvedModule(ModuleId moduleId, string moduleName, string modulePath, string assemblySimpleName, IpRange range)
        : base(moduleName, modulePath, range, false)
    {
        ModuleId = moduleId;
        AssemblySimpleName = assemblySimpleName;

        try
        {
            var stream = File.OpenRead(modulePath);
            var peReader = new PEReader(stream);
            var metadataReader = peReader.GetMetadataReader();
            var mvid = metadataReader.GetGuid(metadataReader.GetModuleDefinition().Mvid);

            _peReader = peReader;
            SignatureTypeProvider = new SignatureTypeProvider(metadataReader);
            Mvid = mvid == Guid.Empty ? null : mvid;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Cannot create TypeProvider for {ModuleName}", moduleName);    
        }
    }

    internal ManagedResolvedModule(string name, string assemblySimpleName, bool isDynamic) : base(name, name, new IpRange(0, 1), false)
    {
        ModuleId = new ModuleId(-1);
        AssemblySimpleName = assemblySimpleName;
        IsDynamic = isDynamic;
    }

    public override bool IsNative => false;

    public override void Dispose()
    {
        _peReader?.Dispose();
        base.Dispose();
    }
}
