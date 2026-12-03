using System;
using Picollo.Profiling.Messages;
using Silhouette;

namespace Picollo.Profiler.IpResolution;

public class ManagedResolvedMethod : ResolvedMethod
{
    public MethodMetadata Metadata { get; }

    public Guid? ModuleMvid => (Module as ManagedResolvedModule)?.Mvid;

    public int? MethodToken { get; }

    public override string ClassName { get; }

    public bool IsDllImportPinvoke { get; set; }

    public bool IsLibraryImport { get; set; }

    public bool IsDllImportAttribute { get; set; }

    public bool IsInternalCall { get; set; }

    public ManagedResolvedMethod(ResolvedModule module,
                                 MethodMetadata metadata,
                                 ReadOnlySpan<IpRange> ipRanges,
                                 FunctionInfo functionInfo)
        : this(module,
               metadata,
               ipRanges,
               ((module as ManagedResolvedModule)?.Mvid).HasValue && functionInfo.Token.Value != 0 ? functionInfo.Token.Value : null)
    {
        if (functionInfo.Token.Value != 0 && module is ManagedResolvedModule { IsDynamic: false } managedModule)
            managedModule.Methods[functionInfo.Token] = this;
    }

    public ManagedResolvedMethod(ResolvedModule module,
                                 MethodMetadata metadata,
                                 ReadOnlySpan<IpRange> ipRanges,
                                 int? methodToken)
        : base(module, metadata.Name, ipRanges)
    {
        MethodToken = methodToken;
        Metadata = metadata;
        ClassName = metadata.DeclaringType.FullName;
    }
}
