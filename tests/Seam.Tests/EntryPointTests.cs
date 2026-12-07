using System.Buffers.Binary;
using SeamCore;
using Xunit;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

namespace SeamTests;

public sealed class EntryPointTests
{
    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    [InlineData(16, true)]
    [InlineData(16, false)]
    public void Arm64PrecodeUsesScaledLiteralAndRuntimeTargetRegister(int register, bool methodDesc)
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint entry = memory.Allocate(4096);
        var code = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(code, 0x58000100u | (uint)register); // ldr Xn, .+32
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(4), methodDesc ? 0x5800012Cu : 0xD61F0000u | (uint)(register << 5));
        if (methodDesc)
            BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(8), 0xD61F0000u | (uint)(register << 5));
        BinaryPrimitives.WriteUInt64LittleEndian(code.AsSpan(32), (ulong)(nuint)(entry + 128));
        memory.Write(entry, code);
        Assert.Equal(entry + 128, EntryPoint.ResolveManaged(entry, memory, InstructionSet.Arm64));
    }

    [Fact]
    public void Arm64PointerCellVeneerDereferencesCell()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint entry = memory.Allocate(4096);
        var code = new byte[96];
        BinaryPrimitives.WriteUInt32LittleEndian(code, 0x58000110); // ldr x16, .+32
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(4), 0xF9400610); // ldr x16,[x16,#8]
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(8), 0xD61F0200); // br x16
        BinaryPrimitives.WriteUInt64LittleEndian(code.AsSpan(32), (ulong)(nuint)(entry + 64));
        BinaryPrimitives.WriteUInt64LittleEndian(code.AsSpan(72), (ulong)(nuint)(entry + 128));
        memory.Write(entry, code);
        Assert.Equal(entry + 128, EntryPoint.ResolveManaged(entry, memory, InstructionSet.Arm64));
    }

    [Theory]
    [InlineData(0x5802004Au, 0x5801FFECu, 0xD61F0140u, 0x4008)]
    [InlineData(0x5802000Bu, 0xD61F0160u, 0u, 0x4000)]
    public void Arm64CoreClrTemplatesUseRuntimeStubPageOffsets(uint first, uint second, uint third, int slot)
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint entry = memory.Allocate(32768);
        var bytes = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, first);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), second);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), third);
        memory.Write(entry, bytes);
        byte[] pointer = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(pointer, (ulong)(nuint)(entry + 128));
        memory.Write(entry + slot, pointer);
        Assert.Equal(entry + 128, EntryPoint.ResolveManaged(entry, memory, InstructionSet.Arm64));
    }

    [Fact]
    public void ManagedCallsInCopiedPrologueAreRejected()
    {
        Assert.Throws<NotSupportedException>(() => ManagedBridge.ValidatePrologue([0xE8, 0, 0, 0, 0], InstructionSet.X64));
        Assert.Throws<NotSupportedException>(() => ManagedBridge.ValidatePrologue([0x04, 0, 0, 0x94], InstructionSet.Arm64));
        ManagedBridge.ValidatePrologue([0x55, 0x48, 0x89, 0xE5], InstructionSet.X64);
    }

    [Fact]
    public void Arm64UnresolvedFixupIsRejected()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint entry = memory.Allocate(4096);
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x5800010B); // ldr x11, .+32
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 0xD61F0160); // br x11
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), (ulong)(nuint)(entry + 8));
        memory.Write(entry, bytes);
        Assert.Throws<NotSupportedException>(() => EntryPoint.ResolveManaged(entry, memory, InstructionSet.Arm64));
    }
}
