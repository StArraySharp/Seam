using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SeamCore;

internal sealed class ManagedBridge
{
    private readonly FieldInfo _callback;
    private readonly MethodInfo _wrapper;

    private ManagedBridge(FieldInfo callback, MethodInfo wrapper)
    {
        _callback = callback;
        _wrapper = wrapper;
    }

    public nint EntryPoint => _wrapper.MethodHandle.GetFunctionPointer();

    public static ManagedBridge Create(MethodInfo method, Delegate replacement, SeamOptions options)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new PlatformNotSupportedException("HookManaged requires a JIT runtime with Reflection.Emit. NativeAOT, Mono full-AOT and AOT-only Android builds are not supported.");
        if (method.IsAbstract || method.ContainsGenericParameters || method.IsGenericMethod ||
            method.DeclaringType is null || method.DeclaringType.IsGenericType ||
            (!method.IsStatic && method.DeclaringType.IsValueType) ||
            (method.Attributes & MethodAttributes.PinvokeImpl) != 0 ||
            method.IsDefined(typeof(System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute)) ||
            (method.GetMethodImplementationFlags() & MethodImplAttributes.Synchronized) != 0 ||
            (method.GetMethodImplementationFlags() & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) != 0 ||
            (method.CallingConvention & CallingConventions.VarArgs) != 0)
            throw new NotSupportedException("Managed hooks require a non-generic JIT method. Value-type instance methods, P/Invoke, runtime intrinsics and varargs are not supported.");
        if (replacement.GetInvocationList().Length != 1)
            throw new ArgumentException("A replacement must be a single delegate, not a multicast delegate.", nameof(replacement));
        if (replacement.Method == method)
            throw new ArgumentException("The replacement delegate points to the target itself; use the returned original delegate to call the original body.", nameof(replacement));

        var invoke = replacement.GetType().GetMethod("Invoke")!;
        var signature = Signature(method);
        if (!method.IsStatic && method.ReturnType.IsValueType && !method.ReturnType.IsPrimitive &&
            !method.ReturnType.IsEnum && method.ReturnType != typeof(void))
            throw new NotSupportedException("Instance methods returning structs by value can use a different hidden return-buffer ABI from a static forwarder. Use a supported scalar/reference return type.");
        if (invoke.ReturnType != method.ReturnType ||
            !invoke.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature))
            throw new ArgumentException("Replacement signature must match exactly. An instance method requires an explicit first parameter of the declaring reference type (this).", nameof(replacement));

        if (!options.AllowTieredCompilation && Type.GetType("Mono.Runtime") is null && !TieringDisabled())
            throw new InvalidOperationException("Disable CoreCLR tiered compilation before starting the process: DOTNET_TieredCompilation=0 or <TieredCompilation>false</TieredCompilation>. Alternatively explicitly set SeamOptions.AllowTieredCompilation=true and accept that the hook can stop working after tier promotion/ReJIT.");

        // Use a managed forwarder, not Marshal.GetFunctionPointerForDelegate: the latter is
        // a reverse-P/Invoke entry and has the wrong transition/ABI for a managed method.
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"Seam.Bridge.{Guid.NewGuid():N}"), AssemblyBuilderAccess.RunAndCollect);
        var ignoresConstructor = typeof(System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute)
            .GetConstructor([typeof(string)])!;
        var referencedAssemblies = signature.Append(method.ReturnType).Append(replacement.GetType())
            .Select(t => t.Assembly).Append(method.Module.Assembly).Distinct();
        foreach (var referencedAssembly in referencedAssemblies)
            assembly.SetCustomAttribute(new CustomAttributeBuilder(ignoresConstructor, [referencedAssembly.GetName().Name!]));

        var module = assembly.DefineDynamicModule("Bridge");
        var type = module.DefineType("Forwarder", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var callback = type.DefineField("Callback", replacement.GetType(), FieldAttributes.Public | FieldAttributes.Static);
        var wrapper = type.DefineMethod("Invoke", MethodAttributes.Public | MethodAttributes.Static,
            CallingConventions.Standard, method.ReturnType, signature);
        wrapper.SetImplementationFlags(MethodImplAttributes.IL | MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization);
        var il = wrapper.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, callback);
        for (var index = 0; index < signature.Length; index++)
            il.Emit(OpCodes.Ldarg, index);
        il.Emit(OpCodes.Callvirt, invoke);
        il.Emit(OpCodes.Ret);

        var created = type.CreateType()!;
        var callbackField = created.GetField("Callback")!;
        callbackField.SetValue(null, replacement);
        var wrapperMethod = created.GetMethod("Invoke")!;
        RuntimeHelpers.PrepareMethod(wrapperMethod.MethodHandle);
        RuntimeHelpers.PrepareMethod(method.MethodHandle);
        return new(callbackField, wrapperMethod);
    }

    public static Delegate Original(MethodInfo method, Type delegateType, nint trampoline)
    {
        var signature = Signature(method);
        var dynamicMethod = new DynamicMethod("Seam_Original", method.ReturnType, signature, typeof(ManagedBridge).Module, skipVisibility: true);
        var il = dynamicMethod.GetILGenerator();
        for (var index = 0; index < signature.Length; index++)
            il.Emit(OpCodes.Ldarg, index);
        if (IntPtr.Size == 8)
            il.Emit(OpCodes.Ldc_I8, (long)trampoline);
        else
            il.Emit(OpCodes.Ldc_I4, (int)trampoline);
        il.Emit(OpCodes.Conv_I);
        il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, method.ReturnType, signature, null);
        il.Emit(OpCodes.Ret);
        return dynamicMethod.CreateDelegate(delegateType);
    }

    public void Release() => _callback.SetValue(null, null);

    internal static void ValidatePrologue(ReadOnlySpan<byte> bytes, InstructionSet architecture)
    {
        // There is no CoreCLR GC/unwind metadata for the temporary code range.
        // A call returning into it could make a GC stack walk or exception unwind fail.
        if (architecture == InstructionSet.Arm64)
        {
            for (int offset = 0; offset < bytes.Length; offset += 4)
            {
                uint word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
                if ((word & 0xFC000000) == 0x94000000 ||
                    ((word & 0xFE000000) == 0xD6000000 && (word & 0x00200000) != 0))
                    throw new NotSupportedException("A managed prologue containing a call requires GC/unwind metadata for the trampoline, which Seam does not provide.");
            }
        }
        else
        {
            var decoder = Iced.Intel.Decoder.Create(architecture == InstructionSet.X86 ? 32 : 64, bytes.ToArray());
            int offset = 0;
            while (offset < bytes.Length)
            {
                decoder.Decode(out var instruction);
                if (instruction.Code == Iced.Intel.Code.INVALID || instruction.Length == 0)
                    throw new NotSupportedException("The managed prologue contains an invalid instruction.");
                if (instruction.FlowControl is Iced.Intel.FlowControl.Call or Iced.Intel.FlowControl.IndirectCall)
                    throw new NotSupportedException("A managed prologue containing a call requires GC/unwind metadata for the trampoline, which Seam does not provide.");
                offset += instruction.Length;
            }
        }
    }

    private static Type[] Signature(MethodInfo method)
    {
        var parameters = method.GetParameters().Select(parameter => parameter.ParameterType);
        return (method.IsStatic ? parameters : parameters.Prepend(method.DeclaringType!)).ToArray();
    }

    private static bool TieringDisabled()
    {
        if (AppContext.GetData("System.Runtime.TieredCompilation") is bool configured)
            return !configured;
        if (AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out configured))
            return !configured;
        string? value = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation")
            ?? Environment.GetEnvironmentVariable("COMPlus_TieredCompilation");
        return value is "0" || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
