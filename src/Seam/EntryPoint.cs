using System.Buffers.Binary;

namespace SeamCore;

internal static class EntryPoint
{
    private const int MaximumNativeThunkDepth = 8;

    /// <summary>
    /// Resolves only complete, known entry-only tail-jump veneers. The installer
    /// must check its own hook registry before invoking this method: a registered
    /// relay must never be mistaken for a foreign export thunk.
    /// </summary>
    public static nint ResolveUnmanaged(nint entry, NativeMemory memory, InstructionSet architecture,
        Action<nint>? validateAddress = null)
    {
        if (entry == 0)
            throw new ArgumentNullException(nameof(entry));
        if (architecture is not (InstructionSet.X86 or InstructionSet.X64 or InstructionSet.Arm64))
            throw new ArgumentOutOfRangeException(nameof(architecture));

        nint current = entry;
        var visited = new HashSet<nint>();
        for (int depth = 0; depth <= MaximumNativeThunkDepth; depth++)
        {
            validateAddress?.Invoke(current);
            if (!visited.Add(current))
                throw new NotSupportedException("The native entry contains a cycle of jump thunks.");
            nint code = SkipLandingPad(current, memory, architecture);
            if (code != current)
                validateAddress?.Invoke(code);
            if (code != current && !visited.Add(code))
                throw new NotSupportedException("The native entry jumps back into an already visited landing pad.");

            nint? next = architecture == InstructionSet.Arm64
                ? TryArm64NativeThunk(code, memory)
                : TryX86NativeThunk(code, memory, architecture);
            if (next is null)
                return current; // Preserve the final body's own ENDBR/BTI address.
            if (next.Value == 0)
                throw new NotSupportedException("The native entry thunk resolves to a null function pointer.");
            if (depth == MaximumNativeThunkDepth)
                throw new NotSupportedException($"The native entry exceeds the supported {MaximumNativeThunkDepth}-thunk indirection limit.");
            current = next.Value;
        }
        throw new InvalidOperationException("Unreachable thunk resolution state.");
    }

    public static nint ResolveManaged(nint entry, NativeMemory memory, InstructionSet architecture)
    {
        // PrepareMethod resolves CoreCLR's fixup precode. Follow only the entry
        // indirection, never arbitrary branches inside the method's actual body.
        var bytes = memory.Read(entry, 24);
        if (architecture == InstructionSet.X64 && bytes[0] == 0xFF && bytes[1] == 0x25)
        {
            int displacement = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(2));
            return ReadPointer(memory, entry + 6 + displacement);
        }
        if (architecture == InstructionSet.X86 && bytes[0] == 0xFF && bytes[1] == 0x25)
            return ReadPointer(memory, (nint)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(2)));
        if (architecture == InstructionSet.X86 && bytes[0] == 0xE9)
            return entry + 5 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1));

        // .NET 10 ARM64 StubPrecode loads its target in x10 and MethodDesc in
        // x12; FixupPrecode loads its resolved target in x11. Other runtimes
        // also use x16 literal veneers. Match complete known forms only.
        if (architecture == InstructionSet.Arm64)
        {
            uint first = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if ((first & 0xFF000000) == 0x58000000)
            {
                int register = (int)(first & 31);
                int immediate = ((int)(first << 8) >> 13) << 2; // sign-extended imm19 * 4; exclude Rt bits
                uint second = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
                uint third = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8));
                uint branch = 0xD61F0000u | (uint)(register << 5);
                if (register == 11 && second == branch)
                {
                    nint target = ReadPointer(memory, entry + immediate);
                    if ((nuint)(target - entry) < 24)
                        throw new NotSupportedException("The ARM64 CoreCLR fixup precode is unresolved after PrepareMethod.");
                    return target;
                }
                if (register == 16 && second == branch ||
                    (register is 10 or 16) && (second & 0xFF00001F) == 0x5800000C && third == branch)
                    return ReadPointer(memory, entry + immediate);
                if (register == 16 && (second & 0xFFC003FF) == 0xF9400210 && third == branch)
                {
                    int loadOffset = (int)((second >> 10) & 0xFFF) * 8;
                    return ReadPointer(memory, ReadPointer(memory, entry + immediate) + loadOffset);
                }
                if (third == branch)
                    throw new NotSupportedException("The ARM64 managed entry uses an unrecognized indirection sequence.");
            }
        }
        return entry;
    }

    public static nint SkipLandingPad(nint entry, NativeMemory memory, InstructionSet architecture)
    {
        // Most x86 entries are not ENDBR. Do not read four bytes from a one-byte
        // RET (or other non-prefix instruction) at the end of a readable page.
        if (architecture != InstructionSet.Arm64 && memory.Read(entry, 1)[0] != 0xF3)
            return entry;
        var bytes = memory.Read(entry, 4);
        if (architecture == InstructionSet.Arm64)
        {
            uint instruction = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (instruction is 0xD503245F or 0xD503249F or 0xD50324DF)
                return entry + 4;
        }
        else if (bytes[0] == 0xF3 && bytes[1] == 0x0F && bytes[2] == 0x1E &&
                 bytes[3] == (architecture == InstructionSet.X64 ? 0xFA : 0xFB))
            return entry + 4;
        return entry;
    }

    private static nint? TryX86NativeThunk(nint entry, NativeMemory memory, InstructionSet architecture)
    {
        byte opcode = memory.Read(entry, 1)[0];
        if (opcode == 0xE9)
        {
            var instruction = memory.Read(entry, 5);
            return AddRelative(entry, 5L + BinaryPrimitives.ReadInt32LittleEndian(instruction.AsSpan(1)), architecture);
        }
        if (opcode == 0xEB)
        {
            var instruction = memory.Read(entry, 2);
            return AddRelative(entry, 2L + unchecked((sbyte)instruction[1]), architecture);
        }
        if (opcode != 0xFF || memory.Read(entry, 2)[1] != 0x25)
            return null;

        var indirect = memory.Read(entry, 6);
        nint slot = architecture == InstructionSet.X86
            ? unchecked((nint)(nuint)BinaryPrimitives.ReadUInt32LittleEndian(indirect.AsSpan(2)))
            : AddRelative(entry, 6L + BinaryPrimitives.ReadInt32LittleEndian(indirect.AsSpan(2)), architecture);
        var pointer = memory.Read(slot, architecture == InstructionSet.X86 ? 4 : 8);
        return architecture == InstructionSet.X86
            ? unchecked((nint)(nuint)BinaryPrimitives.ReadUInt32LittleEndian(pointer))
            : unchecked((nint)BinaryPrimitives.ReadInt64LittleEndian(pointer));
    }

    private static nint? TryArm64NativeThunk(nint entry, NativeMemory memory)
    {
        if (((nuint)entry & 3) != 0)
            throw new NotSupportedException("An ARM64 function entry must be four-byte aligned.");
        uint first = BinaryPrimitives.ReadUInt32LittleEndian(memory.Read(entry, 4));
        if ((first & 0xFC000000) == 0x14000000) // B, excluding BL
            return AddRelative(entry, (long)((int)(first << 6) >> 4), InstructionSet.Arm64);
        if ((first & 0xFF000000) != 0x58000000 || (first & 31) is not (16 or 17))
            return null;

        int register = (int)(first & 31);
        uint branch = 0xD61F0000u | (uint)(register << 5);
        uint second = BinaryPrimitives.ReadUInt32LittleEndian(memory.Read(entry + 4, 4));
        int literalOffset = ((int)(first << 8) >> 13) << 2;
        nint literal = AddRelative(entry, literalOffset, InstructionSet.Arm64);
        if (second == branch)
            return ReadArm64Pointer(memory, literal);

        // Only accept the exact LDR Xt,[Xt,#uimm12*8]; BR Xt form. An arbitrary
        // middle instruction could change the computed target or have side effects.
        uint registerLoad = 0xF9400000u | (uint)(register << 5) | (uint)register;
        if ((second & 0xFFC003FF) != registerLoad)
            return null;
        uint third = BinaryPrimitives.ReadUInt32LittleEndian(memory.Read(entry + 8, 4));
        if (third != branch)
            return null;
        nint slot = AddRelative(ReadArm64Pointer(memory, literal), ((second >> 10) & 0xFFF) * 8L, InstructionSet.Arm64);
        return ReadArm64Pointer(memory, slot);
    }

    private static nint ReadArm64Pointer(NativeMemory memory, nint address) =>
        unchecked((nint)BinaryPrimitives.ReadInt64LittleEndian(memory.Read(address, 8)));

    private static nint AddRelative(nint address, long offset, InstructionSet architecture)
    {
        if (architecture == InstructionSet.X86)
            return unchecked((nint)(nuint)((uint)address + (uint)offset));
        Int128 result = (Int128)(long)address + offset;
        if (result < 0 || result > long.MaxValue || (IntPtr.Size == 4 && result > uint.MaxValue))
            throw new NotSupportedException("A native thunk target overflows this process's address space.");
        return unchecked((nint)(long)result);
    }

    private static nint ReadPointer(NativeMemory memory, nint address)
    {
        var bytes = memory.Read(address, IntPtr.Size);
        nint pointer = IntPtr.Size == 8 ? (nint)BinaryPrimitives.ReadInt64LittleEndian(bytes)
            : (nint)BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (pointer == 0)
            throw new NotSupportedException("The managed method entry has not been resolved to executable code.");
        return pointer;
    }
}
