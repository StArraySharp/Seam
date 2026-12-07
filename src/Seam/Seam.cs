using System.Reflection;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SeamCore;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

/// <summary>Prepares and installs current-process function entry detours.</summary>
public static class Seam
{
    internal static readonly object Gate = new();
    internal static readonly Dictionary<nint, SeamHook> Active = new();
    private static SeamOptions _options = new();

    public static SeamPlatform CurrentPlatform => RuntimeEnvironment.Detect().PublicPlatform;
    public static SeamArchitecture CurrentArchitecture => RuntimeEnvironment.Detect().PublicArchitecture;
    public static int ActiveHookCount { get { lock (Gate) return Active.Values.Count(hook => hook.IsInstalled); } }
    public static int RetainedHookCount { get { lock (Gate) return Active.Count; } }

    public static void Configure(SeamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ = RuntimeEnvironment.Resolve(options);
        Volatile.Write(ref _options, options);
    }

    public static SeamHook PrepareManaged(MethodInfo method, Delegate replace, out Delegate orig, SeamOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(replace);
        options ??= Volatile.Read(ref _options);
        var environment = RuntimeEnvironment.Resolve(options);
        orig = null!;
        lock (Gate)
        {
            EnsureNoOverlap(method.MethodHandle.GetFunctionPointer(), 1);
            var bridge = ManagedBridge.Create(method, replace, options);
            try
            {
                var hook = Prepare(method.MethodHandle.GetFunctionPointer(), bridge.EntryPoint,
                    replace, environment, bridge, method, options.PatchCoordinator);
                orig = hook.OriginalDelegate!;
                return hook;
            }
            catch { bridge.Release(); throw; }
        }
    }

    public static SeamHook PrepareManaged<TDelegate>(MethodInfo method, TDelegate replace,
        out TDelegate orig, SeamOptions? options = null) where TDelegate : Delegate
    {
        var hook = PrepareManaged(method, (Delegate)replace, out Delegate original, options);
        orig = (TDelegate)original;
        return hook;
    }

    public static SeamHook PrepareUnManaged(nint method, Delegate replace, out nint orig, SeamOptions? options = null)
    {
        if (method == 0) throw new ArgumentNullException(nameof(method));
        ArgumentNullException.ThrowIfNull(replace);
        if (replace.GetInvocationList().Length != 1 || replace.GetType().IsGenericType ||
            replace.GetType().GetCustomAttribute<UnmanagedFunctionPointerAttribute>() is null)
            throw new ArgumentException("Use a single named, non-generic delegate annotated with UnmanagedFunctionPointerAttribute.", nameof(replace));
        options ??= Volatile.Read(ref _options);
        var environment = RuntimeEnvironment.Resolve(options);
        lock (Gate)
        {
            var hook = Prepare(method, Marshal.GetFunctionPointerForDelegate(replace), replace,
                environment, null, null, options.PatchCoordinator);
            orig = hook.OriginalAddress;
            return hook;
        }
    }

    public static SeamHook HookManaged(MethodInfo method, Delegate replace, out Delegate orig, SeamOptions? options = null)
    {
        options ??= Volatile.Read(ref _options);
        RequireCoordinator(options.PatchCoordinator);
        var hook = PrepareManaged(method, replace, out orig, options);
        try { hook.Enable(); return hook; }
        catch { hook.Release(options.PatchCoordinator); throw; }
    }

    public static SeamHook HookManaged<TDelegate>(MethodInfo method, TDelegate replace,
        out TDelegate orig, SeamOptions? options = null) where TDelegate : Delegate
    {
        options ??= Volatile.Read(ref _options);
        RequireCoordinator(options.PatchCoordinator);
        var hook = PrepareManaged(method, replace, out orig, options);
        try { hook.Enable(); return hook; }
        catch { hook.Release(options.PatchCoordinator); throw; }
    }

    public static SeamHook HookUnManaged(nint method, Delegate replace, out nint orig, SeamOptions? options = null)
    {
        options ??= Volatile.Read(ref _options);
        RequireCoordinator(options.PatchCoordinator);
        var hook = PrepareUnManaged(method, replace, out orig, options);
        try { hook.Enable(); return hook; }
        catch { hook.Release(options.PatchCoordinator); throw; }
    }

    internal static ISeamPatchCoordinator RequireCoordinator(ISeamPatchCoordinator? coordinator) =>
        coordinator ?? throw new InvalidOperationException(
            "The first entry patch and Release require an explicit ISeamPatchCoordinator. " +
            "SeamCooperativeCoordinator only protects callers registered with EnterExecution; " +
            "unregistered native or driver threads require host-provided native thread coordination.");

    private static SeamHook Prepare(nint entry, nint replacement, Delegate replacementRoot,
        RuntimeEnvironment environment, ManagedBridge? bridge, MethodInfo? method, ISeamPatchCoordinator? coordinator)
    {
        var memory = new NativeMemory(environment.Platform, environment.Architecture);
        try
        {
            EnsureNoOverlap(entry, 1);
            nint actual = method is null
                ? EntryPoint.ResolveUnmanaged(entry, memory, environment.Architecture, address => EnsureNoOverlap(address, 1))
                : EntryPoint.ResolveManaged(entry, memory, environment.Architecture);
            nint patchAddress = EntryPoint.SkipLandingPad(actual, memory, environment.Architecture);
            if (entry == replacement || actual == replacement) throw new ArgumentException("A function cannot replace itself.");
            EnsureNoOverlap(patchAddress, 1);
            byte[] source = memory.ReadAvailable(patchAddress, 64);
            bool implicitBti = environment.Architecture == InstructionSet.Arm64 && patchAddress == actual && source.Length >= 4 &&
                BinaryPrimitives.ReadUInt32LittleEndian(source) is 0xD503233F or 0xD503237F;
            nint allocation = memory.Allocate(checked(memory.PageSize * 2), patchAddress);
            nint trampoline = allocation + HookRoute.TrampolineOffset;
            nint slot = allocation + memory.PageSize;
            byte[] entryPatch = HookRoute.Entry(patchAddress, allocation, environment.Architecture, implicitBti);
            var relocated = environment.Architecture == InstructionSet.Arm64
                ? Arm64Architecture.Relocate(source, patchAddress, trampoline, entryPatch.Length)
                : X86Architecture.Relocate(source, patchAddress, trampoline, entryPatch.Length, environment.Architecture);
            if (relocated.Code.Length > memory.PageSize - HookRoute.TrampolineOffset)
                throw new NotSupportedException("The relocated prologue exceeds the executable allocation.");
            EnsureNoOverlap(patchAddress, relocated.OverwriteLength);
            byte[] original = source[..relocated.OverwriteLength];
            if (method is not null) ManagedBridge.ValidatePrologue(original, environment.Architecture);
            byte[] patch = new byte[relocated.OverwriteLength];
            if (environment.Architecture == InstructionSet.Arm64)
                for (int offset = 0; offset < patch.Length; offset += 4)
                    BinaryPrimitives.WriteUInt32LittleEndian(patch.AsSpan(offset), 0xD503201F);
            else patch.AsSpan().Fill(0x90);
            entryPatch.CopyTo(patch, 0);

            memory.Write(allocation, HookRoute.Relay(allocation, slot, environment.Architecture));
            memory.Write(trampoline, relocated.Code);
            memory.ExchangePointer(slot, trampoline);
            memory.SealExecutable(allocation, memory.PageSize);
            Delegate? originalDelegate = method is null ? null : ManagedBridge.Original(method, replacementRoot.GetType(), trampoline);
            var hook = new SeamHook(entry, patchAddress, trampoline, allocation, slot, replacement,
                original, patch, replacementRoot, originalDelegate, memory, bridge, method, environment, coordinator);
            Active.Add(patchAddress, hook);
            return hook;
        }
        catch (Exception preparationError)
        {
            try { memory.Dispose(); }
            catch (Exception cleanupError)
            {
                bridge?.Release();
                throw new AggregateException("Preparation failed and freeing unpublished executable memory also failed.", preparationError, cleanupError);
            }
            bridge?.Release();
            throw;
        }
    }

    internal static void EnsureNoOverlap(nint address, int length)
    {
        ulong start = (ulong)(nuint)address;
        ulong end = checked(start + (uint)length);
        foreach (var hook in Active.Values)
        {
            ulong existing = (ulong)(nuint)hook.PatchAddress;
            if (start < existing + (uint)hook.OverwriteLength && existing < end)
                throw new InvalidOperationException("This entry overlaps a retained hook. Reuse its handle or explicitly Release it under coordination.");
        }
    }
}
