using System.Buffers.Binary;
using Iced.Intel;

namespace SeamCore;

internal readonly record struct RelocatedCode(byte[] Code, int OverwriteLength);

/// <summary>
/// Decodes whole instructions and lets Iced rewrite relative branches and IP-relative operands.
/// The caller must allocate the trampoline near the original method for RIP-relative memory access.
/// </summary>
internal static class X86Architecture
{
    private const int MaximumPrologueLength = 64;
    private const int EndBranchLength = 4;
    public const int RelativeJumpSize = 5;

    /// <summary>
    /// Creates the short entry jump used with a nearby relay. The x64 relay must
    /// be reachable by a signed rel32 displacement; x86 rel32 wraps naturally.
    /// </summary>
    public static byte[] CreateRelativeJump(nint from, nint to, InstructionSet architecture)
    {
        if (architecture is not (InstructionSet.X86 or InstructionSet.X64))
            throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Expected x86 or x64.");

        var result = new byte[RelativeJumpSize];
        result[0] = 0xE9;
        if (architecture == InstructionSet.X86)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(1), unchecked((uint)to - (uint)from - RelativeJumpSize));
        }
        else
        {
            Int128 displacement = (Int128)(long)to - (long)from - RelativeJumpSize;
            if (displacement < int.MinValue || displacement > int.MaxValue)
                throw new NotSupportedException("The x64 relay is outside the entry jump's signed 32-bit displacement range.");
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(1), (int)displacement);
        }
        return result;
    }

    public static int JumpSize(InstructionSet architecture) => architecture switch
    {
        InstructionSet.X86 => 5,
        InstructionSet.X64 => 14,
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Expected x86 or x64.")
    };

    public static byte[] CreateJump(nint from, nint to, InstructionSet architecture)
    {
        var bytes = new byte[JumpSize(architecture)];
        if (architecture == InstructionSet.X86)
        {
            // In 32-bit mode rel32 wraps at the address-space boundary and reaches any address.
            bytes[0] = 0xE9;
            var displacement = unchecked((uint)to - (uint)from - 5u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), displacement);
        }
        else
        {
            // jmp qword ptr [rip+0]; dq target. Unlike mov rax/jmp rax this preserves registers.
            bytes[0] = 0xFF;
            bytes[1] = 0x25;
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(6), unchecked((ulong)(nuint)to));
        }

        return bytes;
    }

    public static RelocatedCode Relocate(
        ReadOnlySpan<byte> original,
        nint source,
        nint destination,
        int minimumBytes,
        InstructionSet architecture)
    {
        _ = JumpSize(architecture);
        if (minimumBytes is <= 0 or > MaximumPrologueLength)
            throw new ArgumentOutOfRangeException(nameof(minimumBytes), "A prologue must contain between 1 and 64 bytes.");
        if (original.Length < minimumBytes)
            throw new ArgumentException("Not enough original code was supplied for the entry jump.", nameof(original));

        var bitness = architecture == InstructionSet.X86 ? 32 : 64;
        var sourceAddress = Address(source, bitness);
        var destinationAddress = Address(destination, bitness);
        var decoder = Decoder.Create(
            bitness,
            original[..Math.Min(original.Length, MaximumPrologueLength)].ToArray(),
            sourceAddress);
        var instructions = new List<Instruction>();
        var consumed = 0;

        while (consumed < minimumBytes)
        {
            decoder.Decode(out var instruction);
            if (instruction.Code == Code.INVALID || instruction.Length == 0)
                throw new NotSupportedException($"Cannot decode an instruction at prologue offset {consumed}.");
            if (consumed + instruction.Length > MaximumPrologueLength)
                throw new NotSupportedException("The required instruction boundary exceeds the 64-byte prologue limit.");
            if (instruction.FlowControl is FlowControl.Interrupt or FlowControl.Exception)
                throw new NotSupportedException("An interrupt, trap, or invalid-code instruction occurs in the required prologue.");

            // CALL $+5 / POP is commonly used to read the original PC. Moving it would silently
            // change the value observed by the program even though the branch itself relocates.
            if (instruction.FlowControl == FlowControl.Call && HasNearBranch(instruction) &&
                instruction.NearBranchTarget == instruction.NextIP)
                throw new NotSupportedException("A call-to-next-instruction PC acquisition sequence cannot be relocated safely.");

            instructions.Add(instruction);
            consumed += instruction.Length;
            if (consumed < minimumBytes && instruction.FlowControl is
                FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.IndirectBranch)
                throw new NotSupportedException(
                    $"The function terminates after {consumed} bytes, before the {minimumBytes}-byte entry jump fits. " +
                    "Refusing to overwrite an adjacent function or literal data.");
        }

        ValidateReferences(instructions, sourceAddress, consumed, bitness);

        // Encode the continuation as part of the block. Iced can append a literal-pointer table
        // for far branches; appending a jump after that table would execute data on fall-through.
        var continuation = Instruction.CreateBranch(
            bitness == 32 ? Code.Jmp_rel32_32 : Code.Jmp_rel32_64,
            Wrap(sourceAddress + (uint)consumed, bitness));
        continuation.IP = FindUnusedInstructionAddress(instructions, sourceAddress, consumed, bitness);
        instructions.Add(continuation);

        var writer = new BufferCodeWriter();
        var block = new InstructionBlock(writer, instructions, Wrap(destinationAddress + EndBranchLength, bitness));
        if (!BlockEncoder.TryEncode(bitness, block, out var error, out _, BlockEncoderOptions.None))
            throw new NotSupportedException(
                $"Cannot relocate this prologue: {error} " +
                "RIP-relative operands require a trampoline within reach of the original data.");

        // An original delegate is called indirectly. ENDBR is a no-op without CET, and supplies
        // the required landing pad when indirect branch tracking is enabled.
        var result = new byte[EndBranchLength + writer.Bytes.Count];
        result[0] = 0xF3;
        result[1] = 0x0F;
        result[2] = 0x1E;
        result[3] = architecture == InstructionSet.X64 ? (byte)0xFA : (byte)0xFB;
        writer.Bytes.CopyTo(result, EndBranchLength);
        return new RelocatedCode(result, consumed);
    }

    private static void ValidateReferences(List<Instruction> instructions, ulong source, int length, int bitness)
    {
        var boundaries = instructions.Select(instruction => instruction.IP).ToHashSet();
        foreach (var instruction in instructions)
        {
            if (HasNearBranch(instruction))
            {
                var target = instruction.NearBranchTarget;
                if (InsideCopiedCode(target, source, length, bitness) && !boundaries.Contains(target))
                    throw new NotSupportedException("A branch targets the middle of an overwritten instruction.");
            }

            // Iced intentionally preserves memory addresses. Check the entire access range:
            // e.g. an 8-byte load beginning four bytes before the patch still overlaps it.
            // LEA does not access memory; conservatively treat its address as one byte.
            if (instruction.IsIPRelativeMemoryOperand)
            {
                var accessSize = instruction.MemorySize.GetSize();
                if (accessSize == 0 && instruction.Mnemonic != Mnemonic.Lea)
                    throw new NotSupportedException("An IP-relative memory operand has an unknown or variable access size.");
                accessSize = Math.Max(1, accessSize);
                var address = instruction.IPRelativeMemoryAddress;
                if (InsideCopiedCode(address, source, length, bitness) ||
                    InsideCopiedCode(source, address, accessSize, bitness))
                    throw new NotSupportedException("An IP-relative memory operand overlaps code bytes that the hook would overwrite.");
            }
        }
    }

    private static ulong FindUnusedInstructionAddress(List<Instruction> instructions, ulong source, int length, int bitness)
    {
        var used = new HashSet<ulong>();
        foreach (var instruction in instructions)
        {
            used.Add(instruction.IP);
            if (HasNearBranch(instruction))
                used.Add(instruction.NearBranchTarget);
        }

        // A synthetic branch must not have IP == continuation target: BlockEncoder would
        // otherwise identify that target as an internal label and create a self-loop.
        var candidate = Wrap(unchecked(source - 1), bitness);
        while (InsideCopiedCode(candidate, source, length, bitness) || used.Contains(candidate))
            candidate = Wrap(unchecked(candidate - 1), bitness);
        return candidate;
    }

    private static bool HasNearBranch(Instruction instruction) => instruction.Op0Kind is
        OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64;

    private static bool InsideCopiedCode(ulong address, ulong source, int length, int bitness) =>
        Wrap(unchecked(address - source), bitness) < (uint)length;

    private static ulong Address(nint address, int bitness) =>
        bitness == 32 ? unchecked((uint)address) : unchecked((ulong)(nuint)address);

    private static ulong Wrap(ulong address, int bitness) => bitness == 32 ? (uint)address : address;

    private sealed class BufferCodeWriter : CodeWriter
    {
        public List<byte> Bytes { get; } = [];

        public override void WriteByte(byte value) => Bytes.Add(value);
    }
}
