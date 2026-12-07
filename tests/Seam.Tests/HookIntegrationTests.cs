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
        nint address = memory.Allocate(4096);
        memory.Write(address, NativeCode(environment));
        memory.SealExecutable(address, 4096);
        var target = Marshal.GetDelegateForFunctionPointer<NativeUnary>(address);
        Assert.Equal(12, target(5));

        NativeUnary? original = null;
        NativeUnary replacement = value => original!(value) * 3;
        var hook = Seam.HookUnManaged(address, replacement, out nint pointer);
        try
        {
            original = hook.GetOriginal<NativeUnary>();
            Assert.Equal(pointer, hook.OriginalAddress);
            Assert.Equal(12, original(5));
            Assert.Equal(36, target(5));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.Equal(39, target(6));
            Assert.Throws<InvalidOperationException>(() => Seam.HookUnManaged(address, replacement, out _));
        }
        finally
        {
            hook.Dispose();
        }
        Assert.Equal(12, target(5));
        Assert.False(hook.IsInstalled);
        hook.Dispose();
        Assert.Throws<ObjectDisposedException>(() => hook.GetOriginal<NativeUnary>());
    }

    [Fact]
    public void ManagedStaticHookSupportsClosureAndOriginal()
    {
        var method = typeof(HookIntegrationTests).GetMethod(nameof(ManagedTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(13, ManagedTarget(5));
        Func<int, int> original = null!;
        int extra = 100;
        Func<int, int> replacement = value => original!(value) + extra;
        using (var hook = Seam.HookManaged(method, replacement, out original))
        {
            Assert.Equal(113, ManagedTarget(5));
            Assert.Equal(13, original(5));
            extra = 200;
            Assert.Equal(213, ManagedTarget(5));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.Equal(215, ManagedTarget(6));
        }
        Assert.Equal(13, ManagedTarget(5));
    }

    [Fact]
    public void ManagedReferenceInstanceTakesExplicitThis()
    {
        var method = typeof(Counter).GetMethod(nameof(Counter.Compute))!;
        var counter = new Counter(9);
        Assert.Equal(17, counter.Compute(5));
        Func<Counter, int, int> original = null!;
        Func<Counter, int, int> replacement = (self, value) => original!(self, value) + 50;
        using (Seam.HookManaged(method, replacement, out original))
        {
            Assert.Equal(67, counter.Compute(5));
            Assert.Equal(17, original(counter, 5));
        }
        Assert.Equal(17, counter.Compute(5));
    }

    [Fact]
    public void ManagedSignatureValidationRunsBeforePatching()
    {
        var method = typeof(Counter).GetMethod(nameof(Counter.Compute))!;
        Func<int, int> invalid = value => value;
        Assert.Throws<ArgumentException>(() => Seam.HookManaged<Func<int, int>>(method, invalid, out _));
        Assert.Equal(13, ManagedTarget(5));
    }

    [Fact]
    public void ManagedDuplicateAndSelfReplacementsAreRejected()
    {
        var method = typeof(HookIntegrationTests).GetMethod(nameof(ManagedTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
        Func<int, int> self = ManagedTarget;
        Assert.Throws<ArgumentException>(() => Seam.HookManaged<Func<int, int>>(method, self, out _));
        Func<int, int> replacement = value => value + 70;
        using (Seam.HookManaged<Func<int, int>>(method, replacement, out _))
        {
            Assert.Throws<InvalidOperationException>(() => Seam.HookManaged<Func<int, int>>(method, replacement, out _));
            Assert.Equal(75, ManagedTarget(5));
        }
        Assert.Equal(13, ManagedTarget(5));
    }

    [Fact]
    public void ManagedReferenceSignatureSurvivesGcInsideOriginalBody()
    {
        var method = typeof(HookIntegrationTests).GetMethod(nameof(ReferenceTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
        Func<object, string> original = null!;
        Func<object, string> replacement = value => "hook:" + original(value);
        using (Seam.HookManaged(method, replacement, out original))
        {
            Assert.Equal("hook:42", ReferenceTarget(42));
            Assert.Equal("43", original(43));
        }
        Assert.Equal("44", ReferenceTarget(44));
    }

    [Fact]
    public void DisposeRejectsExternalPatchThenAllowsSafeRetry()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint address = memory.Allocate(4096);
        memory.Write(address, NativeCode(environment));
        memory.SealExecutable(address, 4096);
        NativeUnary replacement = value => value;
        var hook = Seam.HookUnManaged(address, replacement, out _);
        byte[] installed = memory.Read(hook.PatchAddress, hook.OverwriteLength);
        try
        {
            byte[] changed = (byte[])installed.Clone();
            changed[^1] ^= 1; // Never execute this deliberately modified entry.
            memory.Write(hook.PatchAddress, changed);
            Assert.Throws<InvalidOperationException>(() => hook.Dispose());
            Assert.True(hook.IsInstalled);
        }
        finally
        {
            memory.Write(hook.PatchAddress, installed);
            hook.Dispose();
        }
        Assert.Equal(12, Marshal.GetDelegateForFunctionPointer<NativeUnary>(address)(5));
    }

    [Fact]
    public void InvalidPointersAndForeignArchitectureAreRejected()
    {
        NativeUnary replacement = value => value;
        Assert.Throws<ArgumentNullException>(() => Seam.HookUnManaged(0, replacement, out _));
        Assert.ThrowsAny<Exception>(() => Seam.HookUnManaged(1, replacement, out _));
        var foreign = Seam.CurrentArchitecture == SeamArchitecture.X86 ? SeamArchitecture.Arm64 : SeamArchitecture.X86;
        Assert.Throws<PlatformNotSupportedException>(() => Seam.Configure(new() { Architecture = foreign }));
    }

    [Fact]
    public void NativeHookPreservesLandingPad()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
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
        using (var hook = Seam.HookUnManaged(address, replacement, out _))
        {
            Assert.Equal(address + 4, hook.PatchAddress);
            Assert.Equal(code[..4], memory.Read(address, 4));
            Assert.Equal(95, Marshal.GetDelegateForFunctionPointer<NativeUnary>(address)(5));
        }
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
