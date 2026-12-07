using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SeamCore;
using Xunit;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace SeamTests;

public sealed class HookIntegrationTests
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeUnary(int value);

    [Fact]
    public void NativeHookCallsOriginalAndRestoresExecutablePages()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        nint address = memory.Allocate(4096);
        memory.Write(address, NativeCode(environment));
        memory.SealExecutable(address, 4096);
        var target = Marshal.GetDelegateForFunctionPointer<NativeUnary>(address);
        using (coordinator.EnterExecution()) Assert.Equal(12, target(5));

        NativeUnary? original = null;
        NativeUnary replacement = value => original!(value) * 3;
        var hook = Seam.HookUnManaged(address, replacement, out nint pointer, options);
        try
        {
            original = hook.GetOriginal<NativeUnary>();
            Assert.Equal(pointer, hook.OriginalAddress);
            using (coordinator.EnterExecution())
            {
                Assert.Equal(12, original(5));
                Assert.Equal(36, target(5));
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using (coordinator.EnterExecution()) Assert.Equal(39, target(6));
            Assert.Throws<InvalidOperationException>(() => Seam.PrepareUnManaged(address, replacement, out _, options));
        }
        finally
        {
            hook.Release();
        }
        using (coordinator.EnterExecution()) Assert.Equal(12, target(5));
        Assert.False(hook.IsInstalled);
        hook.Dispose();
        Assert.Throws<ObjectDisposedException>(() => hook.GetOriginal<NativeUnary>());
    }

    [Fact]
    public void ManagedStaticHookSupportsClosureAndOriginal()
    {
        var method = typeof(HookIntegrationTests).GetMethod(nameof(ManagedTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        using (coordinator.EnterExecution()) Assert.Equal(13, ManagedTarget(5));
        Func<int, int> original = null!;
        int extra = 100;
        Func<int, int> replacement = value => original!(value) + extra;
        var hook = Seam.HookManaged(method, replacement, out original, options);
        try
        {
            using (coordinator.EnterExecution()) Assert.Equal(113, ManagedTarget(5));
            Assert.Equal(13, original(5));
            extra = 200;
            using (coordinator.EnterExecution()) Assert.Equal(213, ManagedTarget(5));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using (coordinator.EnterExecution()) Assert.Equal(215, ManagedTarget(6));
        }
        finally { hook.Release(); }
        using (coordinator.EnterExecution()) Assert.Equal(13, ManagedTarget(5));
    }

    [Fact]
    public void ManagedReferenceInstanceTakesExplicitThis()
    {
        var method = typeof(Counter).GetMethod(nameof(Counter.Compute))!;
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        var counter = new Counter(9);
        using (coordinator.EnterExecution()) Assert.Equal(17, counter.Compute(5));
        Func<Counter, int, int> original = null!;
        Func<Counter, int, int> replacement = (self, value) => original!(self, value) + 50;
        var hook = Seam.HookManaged(method, replacement, out original, options);
        try
        {
            using (coordinator.EnterExecution()) Assert.Equal(67, counter.Compute(5));
            Assert.Equal(17, original(counter, 5));
        }
        finally { hook.Release(); }
        using (coordinator.EnterExecution()) Assert.Equal(17, counter.Compute(5));
    }

    [Fact]
    public void ManagedSignatureValidationRunsBeforePatching()
    {
        var method = typeof(Counter).GetMethod(nameof(Counter.Compute))!;
        Func<int, int> invalid = value => value;
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        Assert.Throws<ArgumentException>(() => Seam.PrepareManaged<Func<int, int>>(method, invalid, out _, new SeamOptions { PatchCoordinator = coordinator }));
        using (coordinator.EnterExecution()) Assert.Equal(13, ManagedTarget(5));
    }

    [Fact]
    public void ManagedDuplicateAndSelfReplacementsAreRejected()
    {
        var method = typeof(HookIntegrationTests).GetMethod(nameof(ManagedTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        Func<int, int> self = ManagedTarget;
        Assert.Throws<ArgumentException>(() => Seam.HookManaged<Func<int, int>>(method, self, out _, options));
        Func<int, int> replacement = value => value + 70;
        var hook = Seam.HookManaged<Func<int, int>>(method, replacement, out _, options);
        try
        {
            Assert.Throws<InvalidOperationException>(() => Seam.PrepareManaged<Func<int, int>>(method, replacement, out _, options));
            using (coordinator.EnterExecution()) Assert.Equal(75, ManagedTarget(5));
        }
        finally { hook.Release(); }
        using (coordinator.EnterExecution()) Assert.Equal(13, ManagedTarget(5));
    }

    [Fact]
    public void ManagedReferenceSignatureSurvivesGcInsideOriginalBody()
    {
        var method = typeof(HookIntegrationTests).GetMethod(nameof(ReferenceTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        Func<object, string> original = null!;
        Func<object, string> replacement = value => "hook:" + original(value);
        var hook = Seam.HookManaged(method, replacement, out original, options);
        try
        {
            using (coordinator.EnterExecution()) Assert.Equal("hook:42", ReferenceTarget(42));
            Assert.Equal("43", original(43));
        }
        finally { hook.Release(); }
        using (coordinator.EnterExecution()) Assert.Equal("44", ReferenceTarget(44));
    }

    [Fact]
    public void ReleaseRejectsExternalPatchThenAllowsSafeRetry()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        nint address = memory.Allocate(4096);
        memory.Write(address, NativeCode(environment));
        memory.SealExecutable(address, 4096);
        NativeUnary replacement = value => value;
        var hook = Seam.HookUnManaged(address, replacement, out _, options);
        byte[] installed = memory.Read(hook.PatchAddress, hook.OverwriteLength);
        try
        {
            byte[] changed = (byte[])installed.Clone();
            changed[^1] ^= 1; // Never execute this deliberately modified entry.
            memory.Write(hook.PatchAddress, changed);
            // Dispose only disables the route. Release owns entry restoration and
            // therefore detects an out-of-band modification before changing code.
            Assert.Throws<InvalidOperationException>(() => hook.Release());
            Assert.True(hook.IsInstalled);
            Assert.False(hook.IsEnabled);
        }
        finally
        {
            memory.Write(hook.PatchAddress, installed);
            hook.Release();
        }
        using (coordinator.EnterExecution()) Assert.Equal(12, Marshal.GetDelegateForFunctionPointer<NativeUnary>(address)(5));
    }

    [Fact]
    public void InvalidPointersAndForeignArchitectureAreRejected()
    {
        NativeUnary replacement = value => value;
        Assert.Throws<ArgumentNullException>(() => Seam.PrepareUnManaged(0, replacement, out _));
        Assert.ThrowsAny<Exception>(() => Seam.PrepareUnManaged(1, replacement, out _));
        var foreign = Seam.CurrentArchitecture == SeamArchitecture.X86 ? SeamArchitecture.Arm64 : SeamArchitecture.X86;
        Assert.Throws<PlatformNotSupportedException>(() => Seam.Configure(new() { Architecture = foreign }));
    }

    [Fact]
    public void NativeHookPreservesLandingPad()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        nint address = memory.Allocate(4096);
        byte[] body = NativeCode(environment);
        byte[] code = new byte[body.Length + 4];
        if (environment.Architecture == InstructionSet.Arm64)
            BinaryPrimitives.WriteUInt32LittleEndian(code, 0xD503245F);
        else
            new byte[] { 0xF3, 0x0F, 0x1E, environment.Architecture == InstructionSet.X64 ? (byte)0xFA : (byte)0xFB }.CopyTo(code, 0);
        body.CopyTo(code, 4);
        memory.Write(address, code);
        memory.SealExecutable(address, 4096);
        NativeUnary replacement = value => value + 90;
        var hook = Seam.HookUnManaged(address, replacement, out _, options);
        try
        {
            Assert.Equal(address + 4, hook.PatchAddress);
            Assert.Equal(code[..4], memory.Read(address, 4));
            using (coordinator.EnterExecution()) Assert.Equal(95, Marshal.GetDelegateForFunctionPointer<NativeUnary>(address)(5));
        }
        finally { hook.Release(); }
    }

    private static byte[] NativeCode(RuntimeEnvironment environment)
    {
        var code = new byte[64];
        if (environment.Architecture == InstructionSet.Arm64)
        {
            for (int offset = 0; offset < code.Length; offset += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(offset), 0xD503201F);
            BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(16), 0x11001C00); // add w0,w0,#7
            BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(20), 0xD65F03C0); // ret
        }
        else
        {
            code.AsSpan().Fill(0x90);
            byte[] body = environment.Architecture == InstructionSet.X86
                ? [0x8B, 0x44, 0x24, 0x04, 0x83, 0xC0, 0x07, 0xC3] // mov eax,[esp+4]; add eax,7; ret
                : [0x8D, environment.Platform == RuntimePlatform.Windows ? (byte)0x41 : (byte)0x47, 0x07, 0xC3];
            body.CopyTo(code, 16);
        }
        return code;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int ManagedTarget(int value)
    {
        int result = value * 2;
        for (int index = 0; index < 3; index++)
            result += index;
        return result;
    }

    private sealed class Counter(int offset)
    {
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        public int Compute(int value)
        {
            int result = offset + value;
            for (int index = 0; index < 3; index++)
                result += index;
            return result;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static string ReferenceTarget(object value)
    {
        object result = value;
        for (int index = 0; index < 3; index++)
            GC.KeepAlive(result);
        GC.Collect();
        return result.ToString()!;
    }
}
