using System.Buffers.Binary;
using SeamCore;
using Xunit;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

namespace SeamTests;

public sealed class NativeEntryPointTests
{
    [Fact]
    public void FiveByteExportThunkResolvesToBodyWithoutPadding()
    {
        using var buffer = new NativeBuffer();
        nint body = buffer.Address + 128;
        buffer.Memory.Write(body, [0xB8, 42, 0, 0, 0, 0xC3]);
        buffer.Memory.Write(buffer.Address, X86Architecture.CreateRelativeJump(buffer.Address, body, InstructionSet.X64));
        Assert.Equal(body, EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void ShortJumpWithNegativeDisplacementResolvesToBody()
    {
        using var buffer = new NativeBuffer();
        nint entry = buffer.Address + 64;
        buffer.Memory.Write(buffer.Address, [0xB8, 42, 0, 0, 0, 0xC3]);
        buffer.Memory.Write(entry, [0xEB, unchecked((byte)-66)]);
        Assert.Equal(buffer.Address, EntryPoint.ResolveUnmanaged(entry, buffer.Memory, InstructionSet.X64));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(-32)]
    public void RipIndirectExportThunkReadsItsPointerCell(int displacement)
    {
        using var buffer = new NativeBuffer();
        nint entry = buffer.Address + 64;
        nint slot = entry + 6 + displacement;
        nint body = buffer.Address + 192;
        buffer.Memory.Write(body, [0xB8, 42, 0, 0, 0, 0xC3]);
        var code = new byte[6];
        code[0] = 0xFF;
        code[1] = 0x25;
        BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(2), displacement);
        buffer.Memory.Write(entry, code);
        buffer.WritePointer(slot, body);
        Assert.Equal(body, EntryPoint.ResolveUnmanaged(entry, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void X86AbsoluteIndirectEntryUsesFourBytePointerCell()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        // This low-address hint and its bounded near-allocation window fit in
        // uint32 even when these decoder vectors run inside an x64 process.
        nint entry = memory.Allocate(memory.PageSize, (nint)0x10000000);
        nint slot = entry + 32;
        nint body = entry + 128;
        Assert.True((ulong)(nuint)body <= uint.MaxValue);
        byte[] code = [0xFF, 0x25, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(2), (uint)(nuint)slot);
        memory.Write(entry, code);
        var pointer = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pointer, (uint)(nuint)body);
        memory.Write(slot, pointer);
        memory.Write(body, [0xB8, 42, 0, 0, 0, 0xC3]);
        Assert.Equal(body, EntryPoint.ResolveUnmanaged(entry, memory, InstructionSet.X86));
    }

    [Fact]
    public void FinalBodyLandingPadIsPreserved()
    {
        using var buffer = new NativeBuffer();
        nint body = buffer.Address + 128;
        buffer.Memory.Write(buffer.Address, [0xF3, 0x0F, 0x1E, 0xFA]);
        buffer.Memory.Write(buffer.Address + 4,
            X86Architecture.CreateRelativeJump(buffer.Address + 4, body, InstructionSet.X64));
        buffer.Memory.Write(body, [0xF3, 0x0F, 0x1E, 0xFA, 0xB8, 42, 0, 0, 0, 0xC3]);
        Assert.Equal(body, EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.X64));
        Assert.Equal(body + 4, EntryPoint.SkipLandingPad(body, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void CyclicThunkChainIsRejected()
    {
        using var buffer = new NativeBuffer();
        buffer.Memory.Write(buffer.Address,
            X86Architecture.CreateRelativeJump(buffer.Address, buffer.Address + 16, InstructionSet.X64));
        buffer.Memory.Write(buffer.Address + 16,
            X86Architecture.CreateRelativeJump(buffer.Address + 16, buffer.Address, InstructionSet.X64));
        Assert.Throws<NotSupportedException>(() =>
            EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.X64));
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void ThunkTraversalHasAnExplicitDepthBound(int count, bool accepted)
    {
        using var buffer = new NativeBuffer();
        for (int index = 0; index < count; index++)
        {
            nint source = buffer.Address + index * 16;
            buffer.Memory.Write(source,
                X86Architecture.CreateRelativeJump(source, source + 16, InstructionSet.X64));
        }
        nint body = buffer.Address + count * 16;
        buffer.Memory.Write(body, [0xB8, 42, 0, 0, 0, 0xC3]);
        if (accepted)
            Assert.Equal(body, EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.X64));
        else
            Assert.Throws<NotSupportedException>(() =>
                EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void NullPointerCellIsRejected()
    {
        using var buffer = new NativeBuffer();
        buffer.Memory.Write(buffer.Address, [0xFF, 0x25, 26, 0, 0, 0]);
        buffer.WritePointer(buffer.Address + 32, 0);
        Assert.Throws<NotSupportedException>(() =>
            EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void InvalidPointerCellTargetThrowsManagedReadError()
    {
        using var buffer = new NativeBuffer();
        buffer.Memory.Write(buffer.Address, [0xFF, 0x25, 26, 0, 0, 0]);
        buffer.WritePointer(buffer.Address + 32, 1);
        Assert.Throws<InvalidOperationException>(() =>
            EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void LastByteRetDoesNotReadAcrossTheEndOfItsAllocation()
    {
        using var buffer = new NativeBuffer();
        nint entry = buffer.Address + buffer.Memory.PageSize - 1;
        buffer.Memory.Write(entry, [0xC3]);
        Assert.Equal(entry, EntryPoint.ResolveUnmanaged(entry, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void FiveByteThunkAtPageEndDoesNotRequireAFourteenByteReadableEntry()
    {
        using var buffer = new NativeBuffer();
        nint entry = buffer.Address + buffer.Memory.PageSize - 5;
        buffer.Memory.Write(buffer.Address, [0xB8, 42, 0, 0, 0, 0xC3]);
        buffer.Memory.Write(entry,
            X86Architecture.CreateRelativeJump(entry, buffer.Address, InstructionSet.X64));
        Assert.Equal(buffer.Address, EntryPoint.ResolveUnmanaged(entry, buffer.Memory, InstructionSet.X64));
    }

    [Fact]
    public void EveryVisitedEntryIsValidatedBeforeFollowingItsHook()
    {
        using var buffer = new NativeBuffer();
        nint registeredHook = buffer.Address + 32;
        buffer.Memory.Write(buffer.Address,
            X86Architecture.CreateRelativeJump(buffer.Address, registeredHook, InstructionSet.X64));
        buffer.Memory.Write(registeredHook, [0xEB, 0xFE]);
        var visited = new List<nint>();
        Assert.Throws<InvalidOperationException>(() => EntryPoint.ResolveUnmanaged(
            buffer.Address, buffer.Memory, InstructionSet.X64, address =>
            {
                visited.Add(address);
                if (address == registeredHook)
                    throw new InvalidOperationException("Already registered.");
            }));
        Assert.Equal(new[] { buffer.Address, registeredHook }, visited);
    }

    [Fact]
    public void Arm64DirectBranchResolvesAndPreservesFinalBti()
    {
        using var buffer = new NativeBuffer();
        nint entry = buffer.Address + 64;
        buffer.WriteWord(entry, 0x17FFFFF0); // b entry-64
        buffer.WriteWord(buffer.Address, 0xD503245F); // bti c
        buffer.WriteWord(buffer.Address + 4, 0xD503201F); // nop
        Assert.Equal(buffer.Address, EntryPoint.ResolveUnmanaged(entry, buffer.Memory, InstructionSet.Arm64));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    public void Arm64LiteralVeneerResolvesWithoutAssumingScratchRegister(int register)
    {
        using var buffer = new NativeBuffer();
        nint body = buffer.Address + 128;
        buffer.WriteWord(buffer.Address, 0x58000100u | (uint)register); // ldr Xt, .+32
        buffer.WriteWord(buffer.Address + 4, 0xD61F0000u | (uint)(register << 5));
        buffer.WritePointer(buffer.Address + 32, body);
        buffer.WriteWord(body, 0xD503201F);
        Assert.Equal(body, EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.Arm64));
    }

    [Fact]
    public void Arm64PointerCellVeneerDereferencesTheCell()
    {
        using var buffer = new NativeBuffer();
        nint body = buffer.Address + 128;
        buffer.WriteWord(buffer.Address, 0x58000110); // ldr x16, .+32
        buffer.WriteWord(buffer.Address + 4, 0xF9400610); // ldr x16,[x16,#8]
        buffer.WriteWord(buffer.Address + 8, 0xD61F0200); // br x16
        buffer.WritePointer(buffer.Address + 32, buffer.Address + 64);
        buffer.WritePointer(buffer.Address + 72, body);
        buffer.WriteWord(body, 0xD503201F);
        Assert.Equal(body, EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.Arm64));
    }

    [Fact]
    public void Arm64UnknownMiddleInstructionIsNotTreatedAsAVeneer()
    {
        using var buffer = new NativeBuffer();
        buffer.WriteWord(buffer.Address, 0x58000110); // ldr x16, .+32
        buffer.WriteWord(buffer.Address + 4, 0xD503201F); // nop, not a supported cell load
        buffer.WriteWord(buffer.Address + 8, 0xD61F0200); // br x16
        Assert.Equal(buffer.Address, EntryPoint.ResolveUnmanaged(buffer.Address, buffer.Memory, InstructionSet.Arm64));
    }

    private sealed class NativeBuffer : IDisposable
    {
        public NativeMemory Memory { get; }
        public nint Address { get; }

        public NativeBuffer()
        {
            var environment = RuntimeEnvironment.Detect();
            Memory = new NativeMemory(environment.Platform, environment.Architecture);
            Address = Memory.Allocate(Memory.PageSize);
        }

        public void WritePointer(nint address, nint pointer)
        {
            byte[] bytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, (ulong)(nuint)pointer);
            Memory.Write(address, bytes);
        }

        public void WriteWord(nint address, uint word)
        {
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, word);
            Memory.Write(address, bytes);
        }

        public void Dispose() => Memory.Dispose();
    }
}
