using System.Buffers.Binary;

namespace SeamCore;

internal static class EntryPoint
{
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
