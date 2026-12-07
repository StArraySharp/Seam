using System.Buffers.Binary;

namespace SeamCore;

/// <summary>
/// Relocates A64 instructions without borrowing a live general-purpose register.
/// A trampoline must be within direct-branch range of its source (128 MiB).
/// Pointer-authentication prologues require PSTATE.PACM == 0. FEAT_PAuth_LR
/// instructions that incorporate the original PC are deliberately unsupported.
/// </summary>
internal static class Arm64Architecture
{
    public static int JumpSize => 16;

    private const uint BtiC = 0xD503245F;
    private const uint Nop = 0xD503201F;

    /// <summary>
    /// An entry-point jump may use IP1/x17, which the AAPCS reserves for veneers.
    /// Do not use this sequence to resume in the middle of an existing function.
    /// </summary>
    public static byte[] CreateJump(nint from, nint to)
    {
        RequireAligned(from, nameof(from));
        RequireAligned(to, nameof(to));
        var code = new byte[JumpSize];
        BinaryPrimitives.WriteUInt32LittleEndian(code, 0x58000051); // ldr x17, .+8
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(4), 0xD61F0220); // br x17
        BinaryPrimitives.WriteUInt64LittleEndian(code.AsSpan(8), unchecked((ulong)(long)to));
        return code;
    }

    public static RelocatedCode Relocate(
        ReadOnlySpan<byte> original,
        nint source,
        nint destination,
        int minimumBytes)
    {
        RequireAligned(source, nameof(source));
        RequireAligned(destination, nameof(destination));
        if (minimumBytes <= 0 || minimumBytes > original.Length || minimumBytes > int.MaxValue - 3)
            throw new ArgumentOutOfRangeException(nameof(minimumBytes));

        int consumed = (minimumBytes + 3) & ~3;
        if (consumed > original.Length)
            throw new ArgumentException("The source does not contain enough complete ARM64 instructions.", nameof(original));

        long sourceAddress = (long)source;
        long destinationAddress = (long)destination;
        var instructions = new List<Instruction>(consumed / 4);
        int outputOffset = 4; // Every callable trampoline gets a BTI c landing pad.
        for (int offset = 0; offset < consumed; offset += 4)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(original.Slice(offset, 4));
            Kind kind = Classify(word);
            RejectUnsupportedEncoding(word, kind);
            if (IsTerminator(word, kind) && offset + 4 < consumed)
                throw new NotSupportedException(
                    "The ARM64 entry ends before enough complete instructions can be overwritten. " +
                    "Refusing to overwrite the next function or its literal data.");

            int length = RelocatedLength(word, kind);
            instructions.Add(new Instruction(word, kind, offset, outputOffset));
            outputOffset += length;
        }

        var code = new List<byte>(outputOffset + 4);
        EmitWord(code, BtiC);
        foreach (Instruction instruction in instructions)
        {
            uint word = instruction.Word;
            long oldPc = unchecked(sourceAddress + instruction.SourceOffset);
            long newPc = unchecked(destinationAddress + instruction.OutputOffset);
            switch (instruction.Kind)
            {
                case Kind.Branch:
                {
                    long target = unchecked(oldPc + (SignExtend(word & 0x03FF_FFFF, 26) << 2));
                    if ((word & 0x8000_0000) != 0 && target == unchecked(oldPc + 4))
                        throw new NotSupportedException("An ARM64 BL-to-next-instruction PC acquisition sequence cannot be relocated safely.");
                    target = MapBranchTarget(target, sourceAddress, destinationAddress, consumed, instructions);
                    EmitBranch(code, newPc, target, (word & 0x8000_0000) != 0);
                    break;
                }
                case Kind.ConditionalBranch:
                {
                    long target = unchecked(oldPc + (SignExtend((word >> 5) & 0x7FFFF, 19) << 2));
                    target = MapBranchTarget(target, sourceAddress, destinationAddress, consumed, instructions);
                    uint condition = word & 0xF;
                    if (condition >= 14)
                    {
                        // Both AL and NV are unconditional in A64; they cannot be inverted.
                        EmitBranch(code, newPc, target, false);
                        EmitWord(code, Nop);
                    }
                    else
                    {
                        EmitWord(code, (word & ~0x00FF_FFEFu) | (2u << 5) | (condition ^ 1));
                        EmitBranch(code, newPc + 4, target, false);
                    }
                    break;
                }
                case Kind.CompareBranch:
                case Kind.TestBranch:
                {
                    bool test = instruction.Kind == Kind.TestBranch;
                    uint immediateMask = test ? 0x3FFFu : 0x7FFFFu;
                    int immediateBits = test ? 14 : 19;
                    long target = unchecked(oldPc + (SignExtend((word >> 5) & immediateMask, immediateBits) << 2));
                    target = MapBranchTarget(target, sourceAddress, destinationAddress, consumed, instructions);
                    uint inverted = (word ^ 0x0100_0000) & ~(immediateMask << 5);
                    EmitWord(code, inverted | (2u << 5));
                    EmitBranch(code, newPc + 4, target, false);
                    break;
                }
                case Kind.Address:
                {
                    long immediate = SignExtend(((word >> 29) & 3) | (((word >> 5) & 0x7FFFF) << 2), 21);
                    bool page = (word & 0x8000_0000) != 0;
                    long address = page
                        ? unchecked((oldPc & ~0xFFFL) + (immediate << 12))
                        : unchecked(oldPc + immediate);
                    if (!page && IsInSource(address, sourceAddress, consumed))
                        throw new NotSupportedException("ADR points into overwritten instructions; their original byte address cannot be preserved safely.");
                    EmitAddress(code, (int)(word & 31), unchecked((ulong)address));
                    break;
                }
                case Kind.Literal:
                {
                    long target = unchecked(oldPc + (SignExtend((word >> 5) & 0x7FFFF, 19) << 2));
                    bool vector = (word & 0x0400_0000) != 0;
                    int operation = (int)(word >> 30);
                    int register = (int)(word & 31);
                    if (vector && operation == 3)
                        throw new NotSupportedException("The ARM64 literal instruction has an unallocated SIMD opcode.");

                    bool prefetch = !vector && operation == 3;
                    int loadBytes = prefetch ? 0 : vector ? 4 << operation : operation == 1 ? 8 : 4;
                    if (loadBytes != 0 && RangesOverlap(target, loadBytes, sourceAddress, consumed))
                        throw new NotSupportedException("An ARM64 literal load reads bytes that the entry patch would overwrite.");

                    if (!vector && !prefetch && register != 31)
                    {
                        // The destination itself is a safe temporary: the original load also
                        // destroys its old value. This preserves every other live register.
                        EmitAddress(code, register, unchecked((ulong)target));
                        uint load = operation switch
                        {
                            0 => 0xB9400000u, // ldr Wt, [Xt]
                            1 => 0xF9400000u, // ldr Xt, [Xt]
                            2 => 0xB9800000u, // ldrsw Xt, [Xt]
                            _ => throw new InvalidOperationException()
                        };
                        EmitWord(code, load | (uint)(register << 5) | (uint)register);
                    }
                    else
                    {
                        // SIMD loads, loads into XZR/WZR, and PRFM have no disposable GPR.
                        // A far rewrite would corrupt a live register, or change stack/fault
                        // semantics. Keep the original addressing form and reject if too far.
                        long displacement = unchecked(target - newPc);
                        if ((displacement & 3) != 0 || displacement < -(1L << 20) || displacement >= (1L << 20))
                            throw new NotSupportedException(
                                "An ARM64 SIMD/zero-register/prefetch literal is outside the trampoline's ±1 MiB literal-load range.");
                        EmitWord(code, (word & ~0x00FF_FFE0u) | ((uint)(displacement >> 2) & 0x7FFFF) << 5);
                    }
                    break;
                }
                default:
                    // All other A64 instruction classes use registers/immediates rather
                    // than PC-relative addressing. Ordinary PACIASP/AUTIASP prologues
                    // require PSTATE.PACM == 0; PACM and PC-authentication extensions
                    // are rejected above because copying them changes the modifier.
                    EmitWord(code, word);
                    break;
            }
        }

        // An absolute veneer here would destroy a possibly live x16/x17. Always use B.
        EmitBranch(code, unchecked(destinationAddress + code.Count), unchecked(sourceAddress + consumed), false);
        return new RelocatedCode(code.ToArray(), consumed);
    }

    private static Kind Classify(uint word)
    {
        if ((word & 0x7C00_0000) == 0x1400_0000) return Kind.Branch;
        if ((word & 0xFF00_0000) == 0x5400_0000) return Kind.ConditionalBranch;
        if ((word & 0x7E00_0000) == 0x3400_0000) return Kind.CompareBranch;
        if ((word & 0x7E00_0000) == 0x3600_0000) return Kind.TestBranch;
        if ((word & 0x1F00_0000) == 0x1000_0000) return Kind.Address;
        if ((word & 0x3B00_0000) == 0x1800_0000) return Kind.Literal;
        return Kind.Copy;
    }

    private static void RejectUnsupportedEncoding(uint word, Kind kind)
    {
        // Armv9.6 FEAT_CMPBR adds register/immediate compare branches with imm9.
        // They are not CBZ/CBNZ and must not fall through as position-independent.
        if ((word & 0x7E00_0000) == 0x7400_0000)
            throw new NotSupportedException("ARM64 FEAT_CMPBR compare-and-branch instructions are not supported.");

        // Armv9.5 FEAT_PAuth_LR: PAC*SPPC signs LR with the current PC, while
        // AUT*SPPC and RET*SPPC contain a PC-relative authentication modifier.
        // PACM changes the interpretation of ordinary PACIASP/PACIBSP as well.
        if (word is 0xDAC1A3FE or 0xDAC1A7FE or 0xDAC183FE or 0xDAC187FE or 0xD50324FF ||
            (word & 0xFF80_001F) == 0xF380_001F ||
            (word & 0xFF00_0000) == 0x5500_0000)
            throw new NotSupportedException("ARM64 PC-dependent pointer authentication and PACM are not supported; ordinary PAC prologues require PSTATE.PACM == 0.");

        if (kind != Kind.Copy)
            return;

        uint group = (word >> 25) & 15;
        if (group is 0 or 1 or 3)
            throw new NotSupportedException("This instruction is outside the supported A64 encoding groups (reserved/SME encoding).");

        // Unrecognized encodings in the branch/exception/system major group
        // cannot be presumed position-independent. Preserve ordinary system
        // instructions (D5) and register branches (D6/D7); reject other slots,
        // including exception-generating instructions and future branch forms.
        if (group is 10 or 11 && (word & 0xFF00_0000) != 0xD500_0000 &&
            (word & 0xFE00_0000) != 0xD600_0000)
            throw new NotSupportedException("An unsupported ARM64 branch, exception or system encoding occurs in the prologue.");
    }

    private static bool IsTerminator(uint word, Kind kind) =>
        (kind == Kind.Branch && (word & 0x8000_0000) == 0) ||
        (kind == Kind.ConditionalBranch && (word & 15) >= 14) ||
        // BR, RET, ERET and authenticated variants, excluding BLR/BLRAA/BLRAB.
        ((word & 0xFE00_0000) == 0xD600_0000 && (word & 0x0020_0000) == 0) ||
        (word & 0xFFFF_0000) == 0 || // UDF / zero padding
        (word & 0xFFE0_001F) is 0xD420_0000 or 0xD440_0000; // BRK / HLT

    private static int RelocatedLength(uint word, Kind kind) => kind switch
    {
        Kind.ConditionalBranch or Kind.CompareBranch or Kind.TestBranch => 8,
        Kind.Address => 16,
        Kind.Literal when (word & 0x0400_0000) == 0 && (word >> 30) != 3 && (word & 31) != 31 => 20,
        _ => 4
    };

    private static long MapBranchTarget(long target, long source, long destination, int consumed, List<Instruction> instructions)
    {
        if (!IsInSource(target, source, consumed)) return target;
        long offset = unchecked(target - source);
        if ((offset & 3) != 0)
            throw new NotSupportedException("An ARM64 branch targets the middle of an instruction.");
        return unchecked(destination + instructions[(int)(offset / 4)].OutputOffset);
    }

    private static bool IsInSource(long address, long source, int consumed) =>
        unchecked((ulong)(address - source)) < (ulong)consumed;

    private static bool RangesOverlap(long address, int length, long source, int consumed) =>
        IsInSource(address, source, consumed) || unchecked((ulong)(source - address)) < (ulong)length;

    private static void EmitAddress(List<byte> code, int register, ulong address)
    {
        EmitWord(code, 0xD2800000u | ((uint)(address & 0xFFFF) << 5) | (uint)register);
        for (int half = 1; half < 4; half++)
            EmitWord(code, 0xF2800000u | ((uint)half << 21) | ((uint)((address >> (half * 16)) & 0xFFFF) << 5) | (uint)register);
    }

    private static void EmitBranch(List<byte> code, long pc, long target, bool link)
    {
        long displacement = unchecked(target - pc);
        if ((displacement & 3) != 0 || displacement < -(1L << 27) || displacement >= (1L << 27))
            throw new NotSupportedException(
                "An ARM64 trampoline branch is outside its ±128 MiB range. Allocate the trampoline closer to the original function.");
        EmitWord(code, (link ? 0x94000000u : 0x14000000u) | ((uint)(displacement >> 2) & 0x03FF_FFFF));
    }

    private static void EmitWord(List<byte> code, uint word)
    {
        code.Add((byte)word);
        code.Add((byte)(word >> 8));
        code.Add((byte)(word >> 16));
        code.Add((byte)(word >> 24));
    }

    private static long SignExtend(uint value, int bits) => (long)((int)(value << (32 - bits)) >> (32 - bits));

    private static void RequireAligned(nint address, string parameter)
    {
        if (((long)address & 3) != 0)
            throw new ArgumentException("An ARM64 instruction address must be aligned to four bytes.", parameter);
    }

    private enum Kind { Copy, Branch, ConditionalBranch, CompareBranch, TestBranch, Address, Literal }
    private readonly record struct Instruction(uint Word, Kind Kind, int SourceOffset, int OutputOffset);
}
