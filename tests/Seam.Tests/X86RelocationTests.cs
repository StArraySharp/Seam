using System.Buffers.Binary;
using Iced.Intel;
using SeamCore;
using Xunit;

namespace SeamTests;

public sealed class X86RelocationTests
{
    private const long Source = 0x10000000;
    private const long Destination = 0x11000000;

    [Fact]
    public void X64EntryJumpUsesRipIndirectAddressWithoutClobberingRegisters()
    {
        byte[] jump = X86Architecture.CreateJump((nint)Source, (nint)Destination, InstructionSet.X64);
        Assert.Equal(14, jump.Length);
        Assert.Equal(new byte[] { 0xFF, 0x25, 0, 0, 0, 0 }, jump[..6]);
        Assert.Equal((ulong)Destination, BinaryPrimitives.ReadUInt64LittleEndian(jump.AsSpan(6)));
    }

    [Fact]
    public void X86EntryJumpUsesWrappingRel32Displacement()
    {
        byte[] jump = X86Architecture.CreateJump(unchecked((nint)(int)0xFFFFFFF0), (nint)0x20, InstructionSet.X86);
        Assert.Equal(0xE9, jump[0]);
        Assert.Equal(0x2Bu, BinaryPrimitives.ReadUInt32LittleEndian(jump.AsSpan(1)));
    }

    [Fact]
    public void X64RelativeEntryJumpUsesFiveBytesAndPreservesTarget()
    {
        byte[] jump = X86Architecture.CreateRelativeJump((nint)Source, (nint)Destination, InstructionSet.X64);
        Assert.Equal(X86Architecture.RelativeJumpSize, jump.Length);
        Instruction instruction = Decoder.Create(64, jump, (ulong)Source).Decode();
        Assert.Equal(Code.Jmp_rel32_64, instruction.Code);
        Assert.Equal((ulong)Destination, instruction.NearBranchTarget);
    }

    [Fact]
    public void X64RelativeJumpRejectsOutOfRangeRelay()
    {
        if (IntPtr.Size != 8) return;
        nint far = unchecked((nint)(Source + 5L + int.MaxValue + 1L));
        Assert.Throws<NotSupportedException>(() =>
            X86Architecture.CreateRelativeJump((nint)Source, far, InstructionSet.X64));
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void X64RelativeJumpAcceptsBothSignedDisplacementBoundaries(int displacement)
    {
        if (IntPtr.Size != 8) return;
        long source = 0x200000000;
        long destination = source + 5 + displacement;
        byte[] jump = X86Architecture.CreateRelativeJump((nint)source, (nint)destination, InstructionSet.X64);
        Assert.Equal(displacement, BinaryPrimitives.ReadInt32LittleEndian(jump.AsSpan(1)));
    }

    [Fact]
    public void X86RelativeEntryJumpWrapsAtTheAddressSpaceBoundary()
    {
        byte[] jump = X86Architecture.CreateRelativeJump(unchecked((nint)(int)0xFFFFFFF0), (nint)0x20, InstructionSet.X86);
        Assert.Equal(5, jump.Length);
        Assert.Equal(0x2Bu, BinaryPrimitives.ReadUInt32LittleEndian(jump.AsSpan(1)));
    }

    [Fact]
    public void FiveByteBodyRelocatesWithoutNopPadding()
    {
        byte[] body = [0xB8, 42, 0, 0, 0, 0xC3]; // mov eax,42; ret
        var result = X86Architecture.Relocate(body, (nint)Source, (nint)Destination, 5, InstructionSet.X64);
        Assert.Equal(5, result.OverwriteLength);
        Decoder decoder = Decoder.Create(64, result.Code, (ulong)Destination);
        decoder.Decode(); // ENDBR64
        Assert.Equal(42u, decoder.Decode().Immediate32);
        Assert.Equal((ulong)(Source + 5), decoder.Decode().NearBranchTarget);
    }

    [Fact]
    public void RipRelativeLoadRetainsItsOriginalMemoryAddress()
    {
        byte[] source = Nops(32);
        source[0] = 0x48;
        source[1] = 0x8B;
        source[2] = 0x05; // mov rax, [rip+disp32]
        BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(3), 0x200 - 7);
        var result = Relocate(source);
        Decoder decoder = Decoder.Create(64, result.Code, (ulong)Destination);
        Assert.Equal(Mnemonic.Endbr64, decoder.Decode().Mnemonic);
        Instruction load = decoder.Decode();
        Assert.Equal(Mnemonic.Mov, load.Mnemonic);
        Assert.True(load.IsIPRelativeMemoryOperand);
        Assert.Equal((ulong)(Source + 0x200), load.IPRelativeMemoryAddress);
    }

    [Fact]
    public void ConditionalBranchMapsAnInternalInstructionToTheTrampoline()
    {
        byte[] source = Nops(32);
        source[0] = 0x75; // jne source+7
        source[1] = 5;
        var result = Relocate(source);
        Decoder decoder = Decoder.Create(64, result.Code, (ulong)Destination);
        decoder.Decode(); // ENDBR64
        Instruction branch = decoder.Decode();
        Assert.Equal(FlowControl.ConditionalBranch, branch.FlowControl);
        Assert.Equal((ulong)(Destination + 4 + 7), branch.NearBranchTarget);
    }

    [Fact]
    public void ExternalCallAndContinuationRetainTheirOriginalTargets()
    {
        byte[] source = Nops(32);
        source[0] = 0xE8; // call source+0x400
        BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(1), 0x400 - 5);
        var result = Relocate(source);
        Decoder decoder = Decoder.Create(64, result.Code, (ulong)Destination);
        decoder.Decode(); // ENDBR64
        Instruction call = decoder.Decode();
        Assert.Equal(FlowControl.Call, call.FlowControl);
        Assert.Equal((ulong)(Source + 0x400), call.NearBranchTarget);
        Instruction continuation;
        do
        {
            continuation = decoder.Decode();
            Assert.NotEqual(Code.INVALID, continuation.Code);
        } while (continuation.FlowControl != FlowControl.UnconditionalBranch);
        Assert.Equal((ulong)(Source + result.OverwriteLength), continuation.NearBranchTarget);
    }

    [Fact]
    public void WholeInstructionBoundariesDetermineOverwriteLength()
    {
        byte[] source = Nops(32);
        source[13] = 0xB8; // mov eax, imm32 crosses the 14-byte entry-patch boundary
        source[14] = 1;
        source[15] = source[16] = source[17] = 0;
        var result = Relocate(source);
        Assert.Equal(18, result.OverwriteLength);
    }

    [Fact]
    public void X86TrampolineGetsThe32BitIndirectBranchLandingPad()
    {
        var result = X86Architecture.Relocate(Nops(32), (nint)Source, (nint)Destination, 5, InstructionSet.X86);
        Assert.Equal(5, result.OverwriteLength);
        Decoder decoder = Decoder.Create(32, result.Code, (ulong)Destination);
        Assert.Equal(Mnemonic.Endbr32, decoder.Decode().Mnemonic);
        Instruction instruction;
        do { instruction = decoder.Decode(); }
        while (instruction.FlowControl != FlowControl.UnconditionalBranch && instruction.Code != Code.INVALID);
        Assert.NotEqual(Code.INVALID, instruction.Code);
        Assert.Equal((ulong)(Source + 5), instruction.NearBranchTarget);
    }

    [Fact]
    public void ShortFunctionIsRejectedBeforeOverwritingTheNextFunction()
    {
        byte[] source = Nops(32);
        source[8] = 0xC3; // ret before the 14-byte patch fits
        Assert.Throws<NotSupportedException>(() => Relocate(source));
    }

    [Fact]
    public void ShortTailJumpIsRejectedBeforeOverwritingTheNextFunction()
    {
        byte[] source = Nops(32);
        source[0] = 0xEB;
        source[1] = 0x7E;
        Assert.Throws<NotSupportedException>(() => Relocate(source));
    }

    [Fact]
    public void BranchIntoTheMiddleOfAnInstructionIsRejected()
    {
        byte[] source = Nops(32);
        source[0] = 0x75;
        source[1] = 1; // branch into the immediate of the following mov
        source[2] = 0xB8;
        source[3] = source[4] = source[5] = source[6] = 0;
        Assert.Throws<NotSupportedException>(() => Relocate(source));
    }

    [Fact]
    public void RipRelativeReadOfOverwrittenCodeIsRejected()
    {
        byte[] source = Nops(32);
        source[0] = 0x48;
        source[1] = 0x8B;
        source[2] = 0x05;
        BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(3), -7); // mov rax,[source]
        Assert.Throws<NotSupportedException>(() => Relocate(source));
    }

    [Fact]
    public void RipRelativeReadPartlyOverlappingOverwrittenCodeIsRejected()
    {
        byte[] source = Nops(32);
        source[0] = 0x48;
        source[1] = 0x8B;
        source[2] = 0x05;
        BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(3), -11); // mov rax,[source-4] reads across source
        Assert.Throws<NotSupportedException>(() => Relocate(source));
    }

    [Fact]
    public void CallPopPcAcquisitionIsRejected()
    {
        byte[] source = Nops(32);
        source[0] = 0xE8;
        source[1] = source[2] = source[3] = source[4] = 0;
        source[5] = 0x58; // pop rax
        Assert.Throws<NotSupportedException>(() => Relocate(source));
    }

    [Fact]
    public void FarRipRelativeOperandIsRejectedInsteadOfLoadingTheWrongAddress()
    {
        if (IntPtr.Size != 8)
            return; // 32-bit hosts cannot represent the 64-bit source address this test needs.
        // Addresses below 4 GiB may be represented with an EIP-relative operand
        // even from a far 64-bit trampoline, so use a genuine 64-bit data address.
        long highSource = 0x100000000;
        byte[] source = Nops(32);
        source[0] = 0x48;
        source[1] = 0x8B;
        source[2] = 0x05;
        BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(3), 0x200 - 7);
        Assert.Throws<NotSupportedException>(() =>
            X86Architecture.Relocate(source, unchecked((nint)highSource), unchecked((nint)0x7FFF00000000L), 14, InstructionSet.X64));
    }

    private static RelocatedCode Relocate(byte[] source) =>
        X86Architecture.Relocate(source, (nint)Source, (nint)Destination, 14, InstructionSet.X64);

    private static byte[] Nops(int length)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)0x90);
        return bytes;
    }
}
