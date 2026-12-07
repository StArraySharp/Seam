using System.Buffers.Binary;
using SeamCore;
using Xunit;

namespace SeamTests;

public sealed class Arm64RelocationTests
{
    private const uint Nop = 0xD503201F;
    private const long Source = 0x10000000;
    private const long Destination = 0x11000000;

    [Fact]
    public void EntryJumpUsesIp1AndStoresFullDestination()
    {
        byte[] jump = Arm64Architecture.CreateJump((nint)Source, (nint)0x12345678);
        Assert.Equal(16, jump.Length);
        Assert.Equal(0x58000051u, Word(jump, 0));
        Assert.Equal(0xD61F0220u, Word(jump, 4));
        Assert.Equal(0x12345678UL, BinaryPrimitives.ReadUInt64LittleEndian(jump.AsSpan(8)));
    }

    [Fact]
    public void TrampolineGetsBtiAndReturnsWithDirectBranch()
    {
        var result = Relocate(Nop, Nop, Nop, Nop);
        Assert.Equal(16, result.OverwriteLength);
        Assert.Equal(24, result.Code.Length);
        Assert.Equal(0xD503245Fu, Word(result.Code, 0));
        Assert.Equal(Source + 16, BranchTarget(Word(result.Code, 20), Destination + 20));
    }

    [Fact]
    public void ConditionalBranchMapsInternalTargetAfterExpansion()
    {
        var result = Relocate(0x54000060, Nop, Nop, Nop); // b.eq source+12
        Assert.Equal(0x54000041u, Word(result.Code, 4)); // b.ne .+8
        Assert.Equal(Destination + 20, BranchTarget(Word(result.Code, 8), Destination + 8));
    }

    [Theory]
    [InlineData(0xB4000065u, 0xB5000045u)] // cbz x5, source+12 -> cbnz x5, .+8
    [InlineData(0xB6080065u, 0xB7080045u)] // tbz x5, #33, source+12 -> tbnz x5, #33, .+8
    public void CompareAndTestBranchesPreserveRegistersAndBit(uint instruction, uint inverted)
    {
        var result = Relocate(instruction, Nop, Nop, Nop);
        Assert.Equal(inverted, Word(result.Code, 4));
        Assert.Equal(Destination + 20, BranchTarget(Word(result.Code, 8), Destination + 8));
    }

    [Fact]
    public void BranchWithLinkPreservesCallOpcodeAndExternalTarget()
    {
        var result = Relocate(0x94000040, Nop, Nop, Nop); // bl source+256
        uint branch = Word(result.Code, 4);
        Assert.Equal(0x94000000u, branch & 0xFC000000);
        Assert.Equal(Source + 256, BranchTarget(branch, Destination + 4));
    }

    [Theory]
    [InlineData(0x10000800u, Source + 256, 0)] // adr x0, source+256
    [InlineData(0x10FFF802u, Source - 256, 2)] // adr x2, source-256
    [InlineData(0xB0000002u, Source + 4096, 2)] // adrp x2, source-page+4096
    public void AdrAndAdrpMaterializeOriginalAbsoluteAddress(uint instruction, long target, int register)
    {
        var result = Relocate(instruction, Nop, Nop, Nop);
        Assert.Equal(unchecked((ulong)target), ReadMaterializedAddress(result.Code, 4, register));
    }

    [Theory]
    [InlineData(0x18000403u, 0xB9400063u)] // ldr w3, source+128
    [InlineData(0x58000403u, 0xF9400063u)] // ldr x3, source+128
    [InlineData(0x98000403u, 0xB9800063u)] // ldrsw x3, source+128
    public void IntegerLiteralsUseOnlyTheirDestinationAsScratch(uint instruction, uint load)
    {
        var result = Relocate(instruction, Nop, Nop, Nop);
        Assert.Equal((ulong)(Source + 128), ReadMaterializedAddress(result.Code, 4, 3));
        Assert.Equal(load, Word(result.Code, 20));
    }

    [Fact]
    public void SimdLiteralIsReencodedWhenInRange()
    {
        byte[] bytes = Words(0x9C000803, Nop, Nop, Nop); // ldr q3, source+256
        long destination = Source + 4096;
        var result = Arm64Architecture.Relocate(bytes, (nint)Source, (nint)destination, 16);
        uint instruction = Word(result.Code, 4);
        Assert.Equal(0x9C000003u, instruction & ~0x00FFFFE0u);
        Assert.Equal(Source + 256, destination + 4 + (SignExtend((instruction >> 5) & 0x7FFFF, 19) << 2));
    }

    [Fact]
    public void FarSimdLiteralIsRejectedInsteadOfClobberingGeneralRegister()
    {
        Assert.Throws<NotSupportedException>(() => Relocate(0x9C000803, Nop, Nop, Nop));
    }

    [Fact]
    public void LiteralInsidePatchedBytesIsRejected()
    {
        Assert.Throws<NotSupportedException>(() => Relocate(0x58000043, Nop, Nop, Nop));
    }

    [Fact]
    public void ShortFunctionIsRejectedBeforeOverwritingAdjacentCode()
    {
        Assert.Throws<NotSupportedException>(() => Relocate(0xD65F03C0, Nop, Nop, Nop)); // ret
        Assert.Throws<NotSupportedException>(() => Relocate(0x14000010, Nop, Nop, Nop)); // tail b
    }

    [Fact]
    public void BranchLinkPcAcquisitionIsRejected()
    {
        Assert.Throws<NotSupportedException>(() => Relocate(0x94000001, Nop, Nop, Nop)); // bl .+4
    }

    [Fact]
    public void UnknownEncodingGroupsAreRejected()
    {
        Assert.Throws<NotSupportedException>(() => Relocate(0x06000001, Nop, Nop, Nop));
    }

    [Theory]
    [InlineData(0x74010040u)] // cbgt w0,w1,.+8 (FEAT_CMPBR)
    [InlineData(0xF4010040u)] // cbgt x0,x1,.+8
    [InlineData(0x75008040u)] // cbgt w0,#1,.+8
    [InlineData(0xF5008040u)] // cbgt x0,#1,.+8
    public void NewCompareBranchEncodingsAreRejected(uint word)
    {
        Assert.Throws<NotSupportedException>(() => Relocate(word, Nop, Nop, Nop));
    }

    [Theory]
    [InlineData(0xDAC1A3FEu)] // paciasppc
    [InlineData(0xDAC1A7FEu)] // pacibsppc
    [InlineData(0xDAC183FEu)] // pacnbiasppc
    [InlineData(0xDAC187FEu)] // pacnbibsppc
    [InlineData(0xF380005Fu)] // autiasppc PC-relative modifier
    [InlineData(0xF3A0005Fu)] // autibsppc PC-relative modifier
    [InlineData(0x5500005Fu)] // retaasppc PC-relative modifier
    [InlineData(0x5520005Fu)] // retabsppc PC-relative modifier
    [InlineData(0xD50324FFu)] // pacm
    public void PcDependentPointerAuthenticationIsRejected(uint word)
    {
        Assert.Throws<NotSupportedException>(() => Relocate(word, Nop, Nop, Nop));
    }

    [Theory]
    [InlineData(0x56000000u)] // currently unallocated control-flow encoding
    [InlineData(0xD4000001u)] // svc: exception semantics require original PC
    public void UnrecognizedControlFlowIsRejected(uint word)
    {
        Assert.Throws<NotSupportedException>(() => Relocate(word, Nop, Nop, Nop));
    }

    [Fact]
    public void FarContinuationIsRejectedInsteadOfClobberingLiveIpRegisters()
    {
        byte[] source = Words(Nop, Nop, Nop, Nop);
        Assert.Throws<NotSupportedException>(() =>
            Arm64Architecture.Relocate(source, (nint)Source, (nint)(Source + 0x10000000), 16));
    }

    [Fact]
    public void PointerAuthenticationPrologueIsCopiedWithoutChangingSpOrLr()
    {
        var result = Relocate(0xD503233F, 0xA9BF7BFD, 0x910003FD, Nop); // paciasp; stp fp,lr; mov fp,sp
        Assert.Equal(0xD503233Fu, Word(result.Code, 4));
        Assert.Equal(0xA9BF7BFDu, Word(result.Code, 8));
    }

    private static RelocatedCode Relocate(params uint[] instructions) =>
        Arm64Architecture.Relocate(Words(instructions), (nint)Source, (nint)Destination, 16);

    private static byte[] Words(params uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        return bytes;
    }

    private static uint Word(byte[] code, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(offset));

    private static long BranchTarget(uint branch, long pc) => pc + (SignExtend(branch & 0x03FFFFFF, 26) << 2);

    private static long SignExtend(uint immediate, int bits) => (int)(immediate << (32 - bits)) >> (32 - bits);

    private static ulong ReadMaterializedAddress(byte[] code, int offset, int register)
    {
        ulong address = 0;
        for (int half = 0; half < 4; half++)
        {
            uint instruction = Word(code, offset + half * 4);
            Assert.Equal((uint)register, instruction & 31);
            Assert.Equal((uint)half, (instruction >> 21) & 3);
            Assert.Equal(half == 0 ? 0xD2800000u : 0xF2800000u, instruction & 0xFF800000);
            address |= (ulong)((instruction >> 5) & 0xFFFF) << (half * 16);
        }
        return address;
    }
}
