using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SeamCore;
using Xunit;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

namespace SeamTests;

public sealed class HookLifecycleTests
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeConstant();

    [Fact]
    public void PreparePublishesOriginalBeforeEnableAndDisposeRetainsPatchedEntry()
    {
        using var target = new NativeTarget();
        NativeConstant original = null!;
        NativeConstant replacement = () => original() + 100;
        byte[] before = target.Memory.Read(target.Address, target.CodeLength);
        var hook = Seam.PrepareUnManaged(target.Address, replacement, out nint originalAddress, target.Options);
        try
        {
            original = Marshal.GetDelegateForFunctionPointer<NativeConstant>(originalAddress);
            Assert.True(hook.IsPrepared);
            Assert.False(hook.IsInstalled);
            Assert.False(hook.IsEnabled);
            Assert.False(hook.IsReleased);
            Assert.Equal(originalAddress, hook.OriginalAddress);
            Assert.NotEqual(0, hook.RelayAddress);
            Assert.NotEqual(0, hook.RouteSlotAddress);
            Assert.Equal(before, target.Memory.Read(target.Address, target.CodeLength));
            Assert.Equal(42, target.Invoke(original));
            Assert.Equal(42, target.Invoke(target.Function));

            hook.Enable();
            Assert.True(hook.IsInstalled);
            Assert.True(hook.IsEnabled);
            Assert.Equal(target.Architecture == InstructionSet.Arm64 ? 4 : 5, hook.OverwriteLength);
            byte[] patch = target.Memory.Read(hook.PatchAddress, hook.OverwriteLength);
            Assert.Equal(142, target.Invoke(target.Function));
            Assert.Equal(42, target.Invoke(original));

            hook.Disable();
            Assert.True(hook.IsInstalled);
            Assert.False(hook.IsEnabled);
            Assert.Equal(patch, target.Memory.Read(hook.PatchAddress, hook.OverwriteLength));
            Assert.Equal(42, target.Invoke(target.Function));
            hook.Enable();
            Assert.Equal(142, target.Invoke(target.Function));
            Assert.Equal(patch, target.Memory.Read(hook.PatchAddress, hook.OverwriteLength));

            hook.Dispose();
            hook.Dispose();
            Assert.True(hook.IsInstalled);
            Assert.False(hook.IsEnabled);
            Assert.False(hook.IsReleased);
            Assert.Equal(patch, target.Memory.Read(hook.PatchAddress, hook.OverwriteLength));
            Assert.Equal(42, target.Invoke(target.Function));
            Assert.Equal(42, target.Invoke(original));
            Assert.Equal(42, target.Invoke(hook.GetOriginal<NativeConstant>()));

            // Dispose disables routing; the retained prepared hook can be enabled again.
            hook.Enable();
            Assert.Equal(142, target.Invoke(target.Function));
            hook.Release();
            Assert.True(hook.IsReleased);
            Assert.False(hook.IsPrepared);
            Assert.False(hook.IsInstalled);
            Assert.False(hook.IsEnabled);
            Assert.Equal(before, target.Memory.Read(target.Address, target.CodeLength));
            Assert.Equal(42, target.Invoke(target.Function));
            Assert.Throws<ObjectDisposedException>(() => hook.GetOriginal<NativeConstant>());
            Assert.Throws<ObjectDisposedException>(() => hook.Enable());
        }
        finally { hook.Release(); }
    }

    [Fact]
    public void FirstEnableRequiresCoordinatorAndDoesNotModifyEntryWhenMissing()
    {
        using var target = new NativeTarget();
        NativeConstant replacement = () => 142;
        byte[] before = target.Memory.Read(target.Address, target.CodeLength);
        var hook = Seam.PrepareUnManaged(target.Address, replacement, out _, new SeamOptions());
        try
        {
            Assert.Throws<InvalidOperationException>(() => hook.Enable());
            Assert.False(hook.IsInstalled);
            Assert.False(hook.IsEnabled);
            Assert.Equal(before, target.Memory.Read(target.Address, target.CodeLength));
            Assert.Equal(42, target.Invoke(target.Function));
        }
        finally { hook.Release(target.Coordinator); }
    }

    [Fact]
    public void CoordinatorCanBeBoundExplicitlyAtFirstEnable()
    {
        using var target = new NativeTarget();
        using var foreignCoordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        NativeConstant replacement = () => 142;
        var hook = Seam.PrepareUnManaged(target.Address, replacement, out _, new SeamOptions());
        try
        {
            hook.Enable(target.Coordinator);
            Assert.Equal(142, target.Invoke(target.Function));
            // Idempotent enable still validates any explicitly supplied coordinator.
            Assert.Throws<InvalidOperationException>(() => hook.Enable(foreignCoordinator));
            Assert.True(hook.IsEnabled);
            Assert.Throws<InvalidOperationException>(() => hook.Release(foreignCoordinator));
            Assert.True(hook.IsInstalled);
        }
        finally { hook.Release(target.Coordinator); }
    }

    [Fact]
    public void PreparedTargetIsReservedUntilExplicitRelease()
    {
        using var target = new NativeTarget();
        NativeConstant replacement = () => 142;
        var hook = Seam.PrepareUnManaged(target.Address, replacement, out _, target.Options);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                Seam.PrepareUnManaged(target.Address, replacement, out _, target.Options));
            hook.Enable();
            hook.Dispose();
            Assert.Throws<InvalidOperationException>(() =>
                Seam.PrepareUnManaged(target.Address, replacement, out _, target.Options));
        }
        finally { hook.Release(); }

        var next = Seam.PrepareUnManaged(target.Address, replacement, out _, target.Options);
        try { Assert.True(next.IsPrepared); }
        finally { next.Release(); }
    }

    [Fact]
    public void QuiesceDisablesRoutingAndPreventsEnableUntilItsScopeEnds()
    {
        using var target = new NativeTarget();
        NativeConstant replacement = () => 142;
        var hook = Seam.PrepareUnManaged(target.Address, replacement, out _, target.Options);
        try
        {
            hook.Enable();
            byte[] patch = target.Memory.Read(hook.PatchAddress, hook.OverwriteLength);
            using (hook.Quiesce())
            {
                Assert.False(hook.IsEnabled);
                Assert.True(hook.IsInstalled);
                Assert.Throws<InvalidOperationException>(() => hook.Enable());
                Assert.Throws<InvalidOperationException>(() => target.Coordinator.EnterExecution());
                Assert.Equal(patch, target.Memory.Read(hook.PatchAddress, hook.OverwriteLength));
            }
            Assert.Equal(42, target.Invoke(target.Function));
            hook.Enable();
            Assert.Equal(142, target.Invoke(target.Function));
        }
        finally { hook.Release(); }
    }

    [Fact]
    public void ManagedPreparationPublishesTypedOriginalBeforeEnablingReplacement()
    {
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        MethodInfo method = typeof(HookLifecycleTests).GetMethod(nameof(ManagedTarget),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Func<int, int> original = null!;
        Func<int, int> replacement = value => original(value) + 100;
        var hook = Seam.PrepareManaged(method, replacement, out original, options);
        try
        {
            using (coordinator.EnterExecution())
            {
                Assert.Equal(13, original(5));
                Assert.Equal(13, ManagedTarget(5));
            }
            hook.Enable();
            using (coordinator.EnterExecution())
            {
                Assert.Equal(113, ManagedTarget(5));
                Assert.Equal(13, original(5));
            }
            hook.Dispose();
            using (coordinator.EnterExecution())
            {
                Assert.Equal(13, ManagedTarget(5));
                Assert.Equal(13, original(5));
            }
        }
        finally { hook.Release(); }
        using (coordinator.EnterExecution())
            Assert.Equal(13, ManagedTarget(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThinNativeExportThunkResolvesToActualBodyAndCanBeHooked(bool indirect)
    {
        using var target = new NativeTarget();
        nint thunk = target.Address + 256;
        nint slot = target.Address + 512;
        byte[] thunkBytes;
        if (target.Architecture == InstructionSet.Arm64)
        {
                thunkBytes = new byte[indirect ? 8 : 4];
            if (indirect)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(thunkBytes, 0x58000810); // ldr x16, .+256
                BinaryPrimitives.WriteUInt32LittleEndian(thunkBytes.AsSpan(4), 0xD61F0200); // br x16
                target.WritePointer(slot, target.Address);
            }
            else
                BinaryPrimitives.WriteUInt32LittleEndian(thunkBytes, 0x17FFFFF0); // b .-64
        }
        else if (indirect)
        {
            thunkBytes = [0xFF, 0x25, 0, 0, 0, 0];
            if (target.Architecture == InstructionSet.X64)
                BinaryPrimitives.WriteInt32LittleEndian(thunkBytes.AsSpan(2), (int)(slot - thunk - 6));
            else
                BinaryPrimitives.WriteUInt32LittleEndian(thunkBytes.AsSpan(2), (uint)(nuint)slot);
            target.WritePointer(slot, target.Address);
        }
        else
            thunkBytes = X86Architecture.CreateRelativeJump(thunk, target.Address, target.Architecture);
        target.Memory.Write(thunk, thunkBytes);
        var exported = Marshal.GetDelegateForFunctionPointer<NativeConstant>(thunk);
        NativeConstant replacement = () => 142;
        Assert.Equal(42, target.Invoke(exported));
        var hook = Seam.PrepareUnManaged(thunk, replacement, out _, target.Options);
        try
        {
            Assert.Equal(target.Address, hook.PatchAddress);
            hook.Enable();
            Assert.Equal(142, target.Invoke(exported));
            Assert.Equal(142, target.Invoke(target.Function));
            Assert.Equal(42, target.Invoke(hook.GetOriginal<NativeConstant>()));
            Assert.Equal(thunkBytes, target.Memory.Read(thunk, thunkBytes.Length));
        }
        finally { hook.Release(); }
        Assert.Equal(42, target.Invoke(exported));
    }

    [Fact]
    public void AtomicEnableDisableRemainsCallableDuringOneThousandSwitches()
    {
        // Keep ownership explicit: if a timeout leaves any thread alive, retain its
        // native mapping instead of freeing code that the thread might still enter.
        var target = new NativeTarget();
        NativeConstant original = null!;
        NativeConstant replacement = () => original() + 100;
        var hook = Seam.PrepareUnManaged(target.Address, replacement, out nint pointer, target.Options);
        original = Marshal.GetDelegateForFunctionPointer<NativeConstant>(pointer);
        using var stop = new CancellationTokenSource();
        using var started = new CountdownEvent(2);
        using var sawOriginal = new ManualResetEventSlim();
        var errors = new ConcurrentQueue<Exception>();
        int originalCalls = 0, replacementCalls = 0;
        bool allStopped = false;
        var callers = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            bool signaled = false;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    int value = target.Invoke(target.Function);
                    if (value == 42)
                    {
                        Interlocked.Increment(ref originalCalls);
                        sawOriginal.Set();
                    }
                    else if (value == 142)
                        Interlocked.Increment(ref replacementCalls);
                    else
                        throw new InvalidOperationException($"A call observed an invalid routing result: {value}.");
                    if (!signaled)
                    {
                        started.Signal();
                        signaled = true;
                    }
                }
            }
            catch (Exception error) { errors.Enqueue(error); stop.Cancel(); }
        }) { IsBackground = true }).ToArray();
        var controller = new Thread(() =>
        {
            try
            {
                hook.Disable();
                if (!sawOriginal.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Active callers did not observe the disabled route.");
                for (int index = 0; index < 1000; index++)
                {
                    hook.Enable();
                    hook.Disable();
                    if ((index & 15) == 0) Thread.Yield();
                }
            }
            catch (Exception error) { errors.Enqueue(error); }
            finally { stop.Cancel(); }
        }) { IsBackground = true };
        try
        {
            hook.Enable();
            byte[] patch = target.Memory.Read(hook.PatchAddress, hook.OverwriteLength);
            foreach (var caller in callers) caller.Start();
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)), "Native callers did not start within the timeout.");
            controller.Start();
            Assert.True(controller.Join(TimeSpan.FromSeconds(15)), "Atomic route switching timed out.");
            stop.Cancel();
            foreach (var caller in callers)
                Assert.True(caller.Join(TimeSpan.FromSeconds(5)), "A native caller did not stop within the timeout.");
            allStopped = true;
            Assert.Empty(errors);
            Assert.True(Volatile.Read(ref originalCalls) > 0);
            Assert.True(Volatile.Read(ref replacementCalls) > 0);
            Assert.Equal(patch, target.Memory.Read(hook.PatchAddress, hook.OverwriteLength));
        }
        finally
        {
            stop.Cancel();
            bool controllerDone = (controller.ThreadState & ThreadState.Unstarted) != 0 || controller.Join(TimeSpan.FromSeconds(5));
            bool callersDone = true;
            foreach (var caller in callers)
                callersDone &= (caller.ThreadState & ThreadState.Unstarted) != 0 || caller.Join(TimeSpan.FromSeconds(5));
            allStopped |= controllerDone && callersDone;
            if (allStopped)
            {
                hook.Release();
                target.Dispose();
            }
        }
    }

    private sealed class NativeTarget : IDisposable
    {
        public NativeMemory Memory { get; }
        public SeamCooperativeCoordinator Coordinator { get; } = new(TimeSpan.FromSeconds(5));
        public SeamOptions Options => new() { PatchCoordinator = Coordinator };
        public InstructionSet Architecture { get; }
        public nint Address { get; }
        public NativeConstant Function { get; }
        public int CodeLength => Architecture == InstructionSet.Arm64 ? 8 : 6;

        public NativeTarget()
        {
            var environment = RuntimeEnvironment.Detect();
            Architecture = environment.Architecture;
            Memory = new NativeMemory(environment.Platform, environment.Architecture);
            Address = Memory.Allocate(Memory.PageSize);
            byte[] code = new byte[64];
            if (Architecture == InstructionSet.Arm64)
            {
                for (int offset = 0; offset < code.Length; offset += 4)
                    BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(offset), 0xD4200000); // BRK guard
                BinaryPrimitives.WriteUInt32LittleEndian(code, 0x52800540); // mov w0,#42
                BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(4), 0xD65F03C0); // ret
            }
            else
            {
                code.AsSpan().Fill(0xCC); // Trap immediately after the real six-byte leaf.
                new byte[] { 0xB8, 42, 0, 0, 0, 0xC3 }.CopyTo(code, 0);
            }
            Memory.Write(Address, code);
            Memory.SealExecutable(Address, Memory.PageSize);
            Function = Marshal.GetDelegateForFunctionPointer<NativeConstant>(Address);
        }

        public int Invoke(NativeConstant function)
        {
            using (Coordinator.EnterExecution())
                return function();
        }

        public void WritePointer(nint address, nint value)
        {
            var bytes = new byte[IntPtr.Size];
            if (IntPtr.Size == 8) BinaryPrimitives.WriteInt64LittleEndian(bytes, (long)value);
            else BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)value);
            Memory.Write(address, bytes);
        }

        public void Dispose()
        {
            Memory.Dispose();
            Coordinator.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int ManagedTarget(int value)
    {
        int result = value * 2;
        for (int index = 0; index < 3; index++) result += index;
        return result;
    }
}
