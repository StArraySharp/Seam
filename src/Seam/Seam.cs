using System.Reflection;
using System.Runtime.InteropServices;
using SeamCore;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

/// <summary>Installs function entry detours in the current process.</summary>
public static class Seam
{
    internal static readonly object Gate = new();
    internal static readonly Dictionary<nint, SeamHook> Active = new();
    private static SeamOptions _options = new();

    public static SeamPlatform CurrentPlatform => RuntimeEnvironment.Detect().PublicPlatform;
    public static SeamArchitecture CurrentArchitecture => RuntimeEnvironment.Detect().PublicArchitecture;
    public static int ActiveHookCount { get { lock (Gate) return Active.Count; } }

    /// <summary>Sets defaults for subsequent hooks. Existing hooks retain their settings.</summary>
    public static void Configure(SeamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ = RuntimeEnvironment.Resolve(options);
        Volatile.Write(ref _options, options);
    }

    /// <summary>
    /// Detours a JIT method. For instance methods, the delegate takes an explicit first 'this' argument.
    /// The caller must quiesce calls into the target during installation and disposal.
    /// </summary>
    public static SeamHook HookManaged(MethodInfo method, Delegate replace, out Delegate orig, SeamOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(replace);
        options ??= Volatile.Read(ref _options);
        var environment = RuntimeEnvironment.Resolve(options);
        orig = null!;
        lock (Gate)
        {
            var bridge = ManagedBridge.Create(method, replace, options);
            var hook = Install(method.MethodHandle.GetFunctionPointer(), bridge.EntryPoint, replace, environment, bridge, method);
            orig = hook.OriginalDelegate!;
            return hook;
        }
    }

    public static SeamHook HookManaged<TDelegate>(MethodInfo method, TDelegate replace, out TDelegate orig, SeamOptions? options = null)
        where TDelegate : Delegate
    {
        var hook = HookManaged(method, (Delegate)replace, out Delegate original, options);
        orig = (TDelegate)original;
        return hook;
    }

    /// <summary>Detours an unmanaged function. The delegate must declare its native calling convention.</summary>
    public static SeamHook HookUnManaged(nint method, Delegate replace, out nint orig, SeamOptions? options = null)
    {
        if (method == 0)
            throw new ArgumentNullException(nameof(method));
        ArgumentNullException.ThrowIfNull(replace);
        if (replace.GetInvocationList().Length != 1)
            throw new ArgumentException("Multicast native replacements are not supported.", nameof(replace));
        if (replace.GetType().IsGenericType)
            throw new ArgumentException("Use a named, non-generic delegate annotated with UnmanagedFunctionPointerAttribute for a native hook.", nameof(replace));
        if (replace.GetType().GetCustomAttribute<UnmanagedFunctionPointerAttribute>() is null)
            throw new ArgumentException("Specify the native ABI with UnmanagedFunctionPointerAttribute on the replacement delegate type.", nameof(replace));
        var environment = RuntimeEnvironment.Resolve(options ?? Volatile.Read(ref _options));
        orig = 0;
        lock (Gate)
        {
            var hook = Install(method, Marshal.GetFunctionPointerForDelegate(replace), replace, environment, null, null);
            orig = hook.OriginalAddress;
            return hook;
        }
    }

    private static SeamHook Install(nint entry, nint replacement, Delegate replacementRoot,
        RuntimeEnvironment environment, ManagedBridge? bridge, MethodInfo? method)
    {
        var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint trampoline = 0;
        byte[]? original = null;
        nint patchAddress = 0;
        bool writeAttempted = false;
        try
        {
            EnsureNoOverlap(entry, 1);
            var actual = method is null ? entry : EntryPoint.ResolveManaged(entry, memory, environment.Architecture);
            patchAddress = EntryPoint.SkipLandingPad(actual, memory, environment.Architecture);
            if (entry == replacement || actual == replacement)
                throw new ArgumentException("A function cannot replace itself.");
            EnsureNoOverlap(patchAddress, 1);

            int minimum = environment.Architecture == InstructionSet.Arm64 ? Arm64Architecture.JumpSize
                : X86Architecture.JumpSize(environment.Architecture);
            var source = memory.Read(patchAddress, 64);
            bool implicitBti = environment.Architecture == InstructionSet.Arm64 && patchAddress == actual &&
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(source) is 0xD503233F or 0xD503237F;
            if (implicitBti)
                minimum += 4;
            trampoline = memory.Allocate(4096, patchAddress);
            var relocated = environment.Architecture == InstructionSet.Arm64
                ? Arm64Architecture.Relocate(source, patchAddress, trampoline, minimum)
                : X86Architecture.Relocate(source, patchAddress, trampoline, minimum, environment.Architecture);
            if (relocated.Code.Length > 4096)
                throw new NotSupportedException("The relocated prologue exceeds the trampoline allocation.");
            EnsureNoOverlap(patchAddress, relocated.OverwriteLength);
            original = source[..relocated.OverwriteLength];
            if (method is not null)
                ManagedBridge.ValidatePrologue(original, environment.Architecture);
            var jump = environment.Architecture == InstructionSet.Arm64
                ? Arm64Architecture.CreateJump(implicitBti ? patchAddress + 4 : patchAddress, replacement)
                : X86Architecture.CreateJump(patchAddress, replacement, environment.Architecture);
            var patch = new byte[relocated.OverwriteLength];
            if (environment.Architecture == InstructionSet.Arm64)
            {
                for (int offset = 0; offset < patch.Length; offset += 4)
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(patch.AsSpan(offset), 0xD503201F);
            }
            else
                patch.AsSpan().Fill(0x90);
            if (implicitBti)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(patch, 0xD50324DF); // BTI jc replaces PAC's implicit landing pad.
            jump.CopyTo(patch, implicitBti ? 4 : 0);

            memory.Write(trampoline, relocated.Code);
            memory.SealExecutable(trampoline, 4096);
            Delegate? originalDelegate = method is null ? null : ManagedBridge.Original(method, replacementRoot.GetType(), trampoline);
            var hook = new SeamHook(entry, patchAddress, trampoline, original, patch, replacementRoot, originalDelegate, memory, bridge, method, environment);
            writeAttempted = true;
            memory.Write(patchAddress, patch);
            Active.Add(patchAddress, hook);
            return hook;
        }
        catch (Exception installationError)
        {
            if (writeAttempted && original is not null)
            {
                try { memory.Write(patchAddress, original); }
                catch (Exception rollbackError)
                {
                    // Keep both the executable mapping and callback alive if we cannot prove
                    // that the original bytes were restored; releasing either could crash.
                    FailedInstallations.Add((memory, replacementRoot, bridge, method));
                    throw new AggregateException("Hook installation and rollback both failed. Resources were retained because the target may still be patched; terminate the process before releasing them.", installationError, rollbackError);
                }
            }
            try { memory.Dispose(); }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Hook installation failed and releasing its executable memory also failed.", installationError, cleanupError);
            }
            finally { bridge?.Release(); }
            throw;
        }
    }

    private static readonly List<(NativeMemory Memory, Delegate Replacement, ManagedBridge? Bridge, MethodInfo? Method)> FailedInstallations = [];

    private static void EnsureNoOverlap(nint address, int length)
    {
        ulong start = (ulong)(nuint)address;
        ulong end = checked(start + (uint)length);
        foreach (var hook in Active.Values)
        {
            ulong existing = (ulong)(nuint)hook.PatchAddress;
            if (start < existing + (uint)hook.OverwriteLength && existing < end)
                throw new InvalidOperationException("This entry overlaps an active hook. Dispose the existing hook first.");
        }
    }
}
