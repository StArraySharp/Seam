using System.Buffers.Binary;

namespace SeamCore;

internal static class HookRoute
{
    public const int TrampolineOffset = 128;

    public static byte[] Relay(nint address, nint slot, InstructionSet architecture)
    {
        if (architecture == InstructionSet.Arm64)
        {
            byte[] code = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(code, 0xD50324DF); // bti jc
            BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(4), 0x58000070); // ldr x16, .+12
            BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(8), 0xC8DFFE11); // ldar x17, [x16]
            BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(12), 0xD61F0220); // br x17
            BinaryPrimitives.WriteUInt64LittleEndian(code.AsSpan(16), (ulong)(nuint)slot);
            return code;
        }

        byte[] relay = [0xF3, 0x0F, 0x1E,
            architecture == InstructionSet.X64 ? (byte)0xFA : (byte)0xFB,
            0xFF, 0x25, 0, 0, 0, 0];
        long operand = architecture == InstructionSet.X64 ? (long)slot - (long)address - relay.Length : (long)(nuint)slot;
        if (architecture == InstructionSet.X64 && operand is < int.MinValue or > int.MaxValue)
            throw new NotSupportedException("The relay pointer slot is outside RIP-relative range.");
        BinaryPrimitives.WriteUInt32LittleEndian(relay.AsSpan(6), unchecked((uint)operand));
        return relay;
    }

    public static byte[] Entry(nint from, nint relay, InstructionSet architecture, bool implicitBti)
    {
        if (architecture != InstructionSet.Arm64)
            return X86Architecture.CreateRelativeJump(from, relay, architecture);
        nint branchAddress = implicitBti ? from + 4 : from;
        long distance = (long)relay - (long)branchAddress;
        if (((long)from & 3) != 0 || (distance & 3) != 0 || distance < -(1L << 27) || distance >= (1L << 27))
            throw new NotSupportedException("The ARM64 entry relay is outside aligned direct-branch range.");
        byte[] code = new byte[implicitBti ? 8 : 4];
        if (implicitBti)
            BinaryPrimitives.WriteUInt32LittleEndian(code, 0xD50324DF);
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(implicitBti ? 4 : 0),
            0x14000000u | ((uint)(distance >> 2) & 0x03FFFFFF));
        return code;
    }
}
