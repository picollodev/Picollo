using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.Extensions.Logging;
using Picollo.Profiler.IpResolution;
using Picollo.Profiling.Messages;
using Silhouette;

namespace Picollo.Profiler;

public partial class CorProfiler
{
    private readonly ConcurrentDictionary<ModuleId, ManagedResolvedModule> _managedModules = new();
    private readonly ConcurrentDictionary<FunctionId, ManagedResolvedMethod> _dynamicMethods = new();
    // TODO Cleanup/Dispose them on Profile stop/dispose or session disconnect 
    
    [ThreadStatic]
    private static IpRange[]? s_tempIpRanges;

    internal bool TryGetManagedFunction(ulong ip, out FunctionFromIP function)
    {
        try
        {
            (HResult result, function) = ICorProfilerInfo8.GetFunctionFromIP3((nint)ip);
            return result.IsOK;
        }
        catch
        {
            function = default;
            return false;
        }
    }

    internal ManagedResolvedMethod? ResolveManagedMethod(ulong ip, FunctionFromIP function)
    {
        FunctionInfo functionInfo = default;
        ManagedResolvedModule? module = null;
        var functionId = function.FunctionId;
        try
        {
            ManagedResolvedMethod? cached = null;
            var (dynamicResult, isDynamic) = ICorProfilerInfo8.IsFunctionDynamic(functionId);
            if (dynamicResult.IsOK && isDynamic)
            {
                module = ManagedResolvedModule.Dynamic;
                _dynamicMethods.TryGetValue(functionId, out cached);
            }
            else
            {
                var (infoResult, info) = ICorProfilerInfo2.GetFunctionInfo(functionId);
                if (infoResult.IsOK)
                {
                    functionInfo = info;
                    if (!_managedModules.TryGetValue(info.ModuleId, out module))
                    {
                        var image = ICorProfilerInfo3.GetModuleInfo2(info.ModuleId).ThrowIfFailed();
                        string moduleName = Path.GetFileName(image.ModuleName);
                        var (assemblyResult, assembly) = ICorProfilerInfo.GetAssemblyInfo(image.AssemblyId);
                        string assemblySimpleName;
                        if (assemblyResult.IsOK && !string.IsNullOrEmpty(assembly.AssemblyName))
                            assemblySimpleName = assembly.AssemblyName;
                        else
                            assemblySimpleName = moduleName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? moduleName[..^4] : moduleName;

                        module = new ManagedResolvedModule(info.ModuleId, moduleName, image.ModuleName, assemblySimpleName,
                            new IpRange((ulong)image.BaseLoadAddress, 1));
                        _managedModules[info.ModuleId] = module;
                    }
                    module.Methods.TryGetValue(info.Token, out cached);
                }
            }

            if (module is not null)
            {
                if (cached is not null)
                {
                    if (!cached.IpRangeSet.Contains(ip))
                    {
                        cached.IpRangeSet.Update(GetIpRanges(functionId, function.ReJitId, ip));
                        if (Log.IsEnabled(LogLevel.Debug))
                            Log.LogDebug("Resolved IP 0x{IP:x} using CLR code ranges for {Method} (frame {FrameId})",
                                ip, cached.ToString(), cached.Index);
                    }
                    return cached;
                }

                if (TryResolveManagedMethod(ip, function, functionInfo, module, out var method))
                {
                    if (module.IsDynamic)
                        _dynamicMethods[functionId] = method;
                    if (Log.IsEnabled(LogLevel.Debug))
                        Log.LogDebug("Resolved IP 0x{IP:x} to {Method} (frame {FrameId}) using {Source}",
                            ip, method.ToString(), method.Index, module.IsDynamic ? "CLR dynamic function info" : "CLR metadata");
                    return method;
                }
            }
        }
        catch (Exception ex)
        {
            Log.LogDebug(ex, "Cannot resolve managed function {FunctionId}", functionId);
        }

        return null;
    }

    private bool TryResolveManagedMethod(ulong ip, FunctionFromIP functionFromIp, FunctionInfo functionInfo, ManagedResolvedModule module,
        [NotNullWhen(true)] out ManagedResolvedMethod? managedMethod)
    {
        managedMethod = null;
        try
        {
            // ICorProfilerInfo15.GetFunctionInfo2()
            // ICorProfilerInfo15.GetClassIDInfo2()

            var functionId = functionFromIp.FunctionId;

            var ipRanges = GetIpRanges(functionId, functionFromIp.ReJitId, ip);

            if (module.IsDynamic)
            {
                var dynamicFunctionInfoWithName = ICorProfilerInfo8.GetDynamicFunctionInfo(functionId).ThrowIfFailed();
                var methodName = dynamicFunctionInfoWithName.Name;
                if (string.IsNullOrWhiteSpace(methodName))
                    return false;

                managedMethod = new ManagedResolvedMethod(module, CreateFallbackMethodMetadata(PicolloConstants.DynamicModuleName, methodName), ipRanges, functionInfo);
            }
            else
            {
                using ComPtr<IMetaDataImport>? metaDataImport = ICorProfilerInfo2
                    .GetModuleMetaDataImport(functionInfo.ModuleId, CorOpenFlags.ofRead)
                    .ThrowIfFailed()
                    .Wrap();

                MethodPropsWithName methodProps = metaDataImport.Value.GetMethodProps(new MdMethodDef(functionInfo.Token)).ThrowIfFailed();
                TypeDefPropsWithName typeDefProps = metaDataImport.Value.GetTypeDefProps(methodProps.Class).ThrowIfFailed();

                var typeName = typeDefProps.TypeName;
                var methodName = methodProps.Name;
                string? returnType = null;
                ImmutableArray<string> parameterTypes = ImmutableArray<string>.Empty;
                var isDllImportPinvoke = (methodProps.Attributes & (uint)MethodAttributes.PinvokeImpl) != 0;
                var isInternalCall = (methodProps.ImplementationFlags & (uint)MethodImplAttributes.InternalCall) != 0;
                bool isLibraryImport = false, isDllImportAttribute = false;
                MethodMetadata? metadata = null;

                if (module.SignatureTypeProvider is not null)
                {
                    try
                    {
                        var handle = MetadataTokens.EntityHandle(functionInfo.Token.Value);
                        if (handle.Kind != HandleKind.MethodDefinition)
                            throw new NotSupportedException($"Expected MethodDef token, got {handle.Kind}");

                        metadata = module.SignatureTypeProvider.GetMethodMetadata((MethodDefinitionHandle)handle, methodProps.Signature);
                    }
                    catch (Exception ex)
                    {
                        Log.LogWarning(ex, $"Cannot create managed method metadata: {typeName}.{methodName}");
                    }
                }

                if (string.IsNullOrWhiteSpace(metadata?.Name ?? methodName))
                    return false;

                metadata ??= CreateFallbackMethodMetadata(typeDefProps.TypeName, methodProps.Name);

                managedMethod = new ManagedResolvedMethod(module, metadata, ipRanges, functionInfo)
                {
                    IsDllImportPinvoke = isDllImportPinvoke,
                    IsLibraryImport = isLibraryImport,
                    IsDllImportAttribute = isDllImportAttribute,
                    IsInternalCall = isInternalCall
                };
            }

            if (ipRanges.Length == 0)
            {
                Log.LogWarning($"Cannot find IP ranges for a new method: {managedMethod}");
                // return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, $"TryResolveManagedMethod threw an unexpected exception");
            return false;
        }
    }

    private static MethodMetadata CreateFallbackMethodMetadata(string typeName, string methodName)
    {
        var separator = typeName.LastIndexOf('.');
        var typeNamespace = separator < 0 ? "" : typeName[..separator];
        var name = separator < 0 ? typeName : typeName[(separator + 1)..];

        return new MethodMetadata(
            new TypeMetadata(typeNamespace, name),
            methodName,
            null,
            ImmutableArray<ParameterMetadata>.Empty);
    }

    private ReadOnlySpan<IpRange> GetIpRanges(FunctionId functionId, ReJITId reJitId, ulong ip)
    {
        int stackAllocSize = 16;

        RESIZE_CODE_START:
        Span<nint> codeStartAddresses = stackalloc nint[stackAllocSize];

        const uint insufficientBuffer = 0x8007007A; // HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER)
        
        var res = ICorProfilerInfo9.GetNativeCodeStartAddresses(functionId, reJitId, codeStartAddresses, out uint nbCodeStartAddresses);
        
        if (!res.IsOK && unchecked((uint)res.Code) != insufficientBuffer)
        {
            Log.LogError(
                $"{nameof(ICorProfilerInfo9.GetNativeCodeStartAddresses)}(functionId={functionId}) for IP={ip} returned non-OK status: {res.Code} - {res.ToString()}");
            nbCodeStartAddresses = 0;
        }
        else if (nbCodeStartAddresses == 0)
        {
            Log.LogDebug($"{nameof(ICorProfilerInfo9.GetNativeCodeStartAddresses)}(functionId={functionId}) for IP={ip} returned zero nbCodeStartAddresses");
        }

        if (nbCodeStartAddresses > codeStartAddresses.Length)
        {
            stackAllocSize *= 2;
            if (stackAllocSize > 128)
                throw new InvalidOperationException($"GetNativeCodeStartAddresses returned abnormal nbCodeStartAddresses={nbCodeStartAddresses}");
            goto RESIZE_CODE_START;
        }

        codeStartAddresses = codeStartAddresses.Slice(0, (int)nbCodeStartAddresses);

        RESIZE_CODE_INFOS:
        Span<COR_PRF_CODE_INFO> codeInfos = stackalloc COR_PRF_CODE_INFO[stackAllocSize];

        IpRange[]? ipRanges = s_tempIpRanges;
        if (ipRanges is null || ipRanges.Length < stackAllocSize)
            s_tempIpRanges = ipRanges = new IpRange[stackAllocSize];

        var count = 0;

        foreach (nint codeStartAddress in codeStartAddresses)
        {
            res = ICorProfilerInfo9.GetCodeInfo4(codeStartAddress, codeInfos, out var nbCodeInfos);
            if (!res.IsOK || nbCodeInfos == 0)
                continue;

            if (nbCodeInfos > codeInfos.Length)
            {
                stackAllocSize *= 2;
                if (stackAllocSize > 128)
                    throw new InvalidOperationException($"GetCodeInfo4 returned abnormal nbCodeInfos={nbCodeInfos}");
                goto RESIZE_CODE_INFOS;
            }

            var foundCodeInfos = codeInfos.Slice(0, (int)nbCodeInfos);

            foreach (var codeInfo in foundCodeInfos)
            {
                var start = (ulong)codeInfo.StartAddress;
                var size = (ulong)codeInfo.Size;

                if (size == 0)
                    continue;

                if (count == ipRanges.Length)
                {
                    Array.Resize(ref ipRanges, ipRanges.Length * 2);
                    s_tempIpRanges = ipRanges;
                }

                ipRanges[count++] = new IpRange(start, size);
            }
        }

        // TODO Track the largest count ever seen, limit stackalloc for some degenerate case, log even doubling of the initial value

        bool containsIp = false;

        for (int i = 0; i < count; i++)
        {
            if (ipRanges[i].Contains(ip))
            {
                containsIp = true;
                break;
            }
        }

        if (!containsIp)
        {
            Log.LogDebug("CLR code ranges for function {FunctionId} do not cover sampled IP 0x{IP:x}. Adding a one-byte implied range.",
                functionId.Value, ip);

            if (count == ipRanges.Length)
            {
                Log.LogWarning(
                    "Found a full temp ipRanges array that does not contain the requested IP. Allocating a temp array to add the implied IP range. That should rarely happen.");
                Array.Resize(ref ipRanges, ipRanges.Length + 1); // Allocate without updating
            }

            ipRanges[count++] = new IpRange(ip, 1, 0, IpRange.IpRangeFlags.Implied);
        }

        return ipRanges.AsSpan(0, count);
    }
}
