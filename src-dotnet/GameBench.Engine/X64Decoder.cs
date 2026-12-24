using System.Buffers.Binary;
using System.Globalization;

namespace GameBench.Engine;

public enum X64OperandKind
{
    Register,
    Immediate,
    Memory,
}

public sealed record X64MemoryOperand(
    string? BaseRegister,
    string? IndexRegister,
    int Scale,
    long Displacement,
    int SizeBits,
    bool RipRelative);

public sealed record X64Operand(
    X64OperandKind Kind,
    string Text,
    string? Register,
    long Immediate,
    X64MemoryOperand? Memory,
    int SizeBits);

public enum X64Flow
{
    Next,
    Call,
    Jump,
    Branch,
    Return,
    Stop,
}

public sealed class X64Instruction
{
    public ulong Address { get; init; }
    public int Length { get; init; }
    public byte[] Bytes { get; init; } = [];
    public string Mnemonic { get; init; } = "";
    public IReadOnlyList<X64Operand> Operands { get; init; } = [];
    public string OperandsText { get; init; } = "";
    public string Text => string.IsNullOrEmpty(OperandsText) ? Mnemonic : $"{Mnemonic} {OperandsText}";
    public bool IsUnsupported { get; init; }
    public string? UnsupportedReason { get; init; }
    public X64Flow Flow { get; init; } = X64Flow.Next;
    public ulong? DirectTarget { get; init; }
    public ulong? RipTarget { get; init; }
    public bool IsIndirectCall { get; init; }
    public string Condition { get; init; } = "";
}

/// <summary>
/// Hand-written x86-64 decoder subset. It covers common SysV/compiler output (moves, ALU ops,
/// compares/tests, branches, calls, stack ops, lea, movzx/sign-extend, shifts, groups) and
/// falls back to an explicit unsupported `db` row for unknown encodings instead of guessing.
/// </summary>
public static class X64Decoder
{
    private static readonly string[] Reg64 = ["rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15"];
    private static readonly string[] Reg32 = ["eax", "ecx", "edx", "ebx", "esp", "ebp", "esi", "edi", "r8d", "r9d", "r10d", "r11d", "r12d", "r13d", "r14d", "r15d"];
    private static readonly string[] Reg16 = ["ax", "cx", "dx", "bx", "sp", "bp", "si", "di", "r8w", "r9w", "r10w", "r11w", "r12w", "r13w", "r14w", "r15w"];
    private static readonly string[] Reg8NoRex = ["al", "cl", "dl", "bl", "ah", "ch", "dh", "bh"];
    private static readonly string[] Reg8Rex = ["al", "cl", "dl", "bl", "spl", "bpl", "sil", "dil", "r8b", "r9b", "r10b", "r11b", "r12b", "r13b", "r14b", "r15b"];
    private static readonly string[] ConditionNames =
    [
        "jo", "jno", "jb", "jae", "je", "jne", "jbe", "ja",
        "js", "jns", "jp", "jnp", "jl", "jge", "jle", "jg",
    ];
    private static readonly string[] AluNames = ["add", "or", "adc", "sbb", "and", "sub", "xor", "cmp"];
    private static readonly string[] ShiftNames = ["rol", "ror", "rcl", "rcr", "shl", "shr", "sal", "sar"];

    private sealed class DecodeState
    {
        public required byte[] Data;
        public required ulong Address;
        public int Pos;
        public bool HasRex;
        public int Rex;
        public bool Prefix66;
        public bool RepPrefix;
        public int RexW => (Rex & 0x08) != 0 ? 1 : 0;
        public bool RexR => (Rex & 0x04) != 0;
        public bool RexX => (Rex & 0x02) != 0;
        public bool RexB => (Rex & 0x01) != 0;
        public int DefaultBits => RexW == 1 ? 64 : Prefix66 ? 16 : 32;
    }

    public static X64Instruction Decode(byte[] data, ulong address)
    {
        if (data.Length == 0)
            return Unsupported(address, [], "empty input");

        var state = new DecodeState { Data = data, Address = address };
        while (state.Pos < data.Length && TryConsumePrefix(data[state.Pos], state))
            state.Pos++;

        if (state.Pos >= data.Length)
            return Unsupported(address, data, "truncated prefix");

        // CET endbr64 (f3 0f 1e fa) / endbr32 (f3 0f 1e fb) are compiler-emitted no-ops.
        if (state.RepPrefix && state.Pos + 3 < data.Length &&
            data[state.Pos] == 0x0F && data[state.Pos + 1] == 0x1E &&
            data[state.Pos + 2] is 0xFA or 0xFB)
        {
            state.Pos += 3;
            return Finish(state, "nop", [], null);
        }

        byte opcode = data[state.Pos++];
        if (opcode == 0x0F)
            return DecodeTwoByte(state);

        return DecodeOneByte(state, opcode);
    }

    private static bool TryConsumePrefix(byte b, DecodeState s)
    {
        switch (b)
        {
            case 0x66:
                s.Prefix66 = true;
                return true;
            case 0x67:
            case 0xF0:
            case 0x2E:
            case 0x36:
            case 0x3E:
            case 0x26:
            case 0x64:
            case 0x65:
                return true;
            case 0xF2:
            case 0xF3:
                s.RepPrefix = true;
                return true;
        }
        if (b >= 0x40 && b <= 0x4F)
        {
            s.HasRex = true;
            s.Rex = b;
            return true;
        }
        return false;
    }

    private static X64Instruction DecodeOneByte(DecodeState s, byte opcode)
    {
        byte[] data = s.Data;
        int bits = s.DefaultBits;

        // ALU group: add/or/adc/sbb/and/sub/xor/cmp 0x00..0x3D
        if (opcode < 0x40 && (opcode & 0x07) <= 5 && opcode is not (0x0F or 0x26 or 0x2E or 0x36 or 0x3E))
        {
            int alu = opcode >> 3;
            if (alu < 0 || alu >= AluNames.Length)
                return Unsupported(s, [], $"opcode 0x{opcode:X2}");
            string mnemonic = AluNames[alu];
            int form = opcode & 0x07;
            bool isByte = form is 0 or 2 or 4;
            int operandBits = isByte ? 8 : bits;
            switch (form)
            {
                case 0:
                case 1:
                {
                    if (!TryModRm(s, operandBits, isByte, out X64Operand rm, out int regField, out _))
                        return Unsupported(s, [], "truncated ModRM");
                    var operands = new List<X64Operand> { rm, Reg(regField, operandBits, s.HasRex) };
                    if (form == 1 && rm.Kind == X64OperandKind.Register && operands[0].Register == operands[1].Register && alu is 0 or 1 or 4 or 5 or 6)
                        return Finish(s, mnemonic, operands, null);
                    return Finish(s, mnemonic, operands, null);
                }
                case 2:
                case 3:
                {
                    if (!TryModRm(s, operandBits, isByte, out X64Operand rm, out int regField, out _))
                        return Unsupported(s, [], "truncated ModRM");
                    return Finish(s, mnemonic, [Reg(regField, operandBits, s.HasRex), rm], null);
                }
                case 4:
                    if (!TryImm(s, 1, out long imm8))
                        return Unsupported(s, [], "truncated immediate");
                    return Finish(s, mnemonic, [Reg(0, 8, s.HasRex), Imm(imm8, 8)], null);
                case 5:
                {
                    int immSize = bits == 16 ? 2 : 4;
                    if (!TryImm(s, immSize, out long imm))
                        return Unsupported(s, [], "truncated immediate");
                    return Finish(s, mnemonic, [Reg(0, bits, s.HasRex), Imm(imm, immSize * 8)], null);
                }
            }
        }

        switch (opcode)
        {
            case 0x50:
            case 0x51:
            case 0x52:
            case 0x53:
            case 0x54:
            case 0x55:
            case 0x56:
            case 0x57:
                return Finish(s, "push", [Reg((opcode - 0x50) | (s.RexB ? 8 : 0), 64, true)], null);
            case 0x58:
            case 0x59:
            case 0x5A:
            case 0x5B:
            case 0x5C:
            case 0x5D:
            case 0x5E:
            case 0x5F:
                return Finish(s, "pop", [Reg((opcode - 0x58) | (s.RexB ? 8 : 0), 64, true)], null);
            case 0x63:
            {
                if (!TryModRm(s, 32, false, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                return Finish(s, "movsxd", [Reg(regField, s.RexW == 1 ? 64 : 32, s.HasRex), rm], null);
            }
            case 0x68:
                if (!TryImm(s, 4, out long immPush))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "push", [Imm(immPush, 32)], null);
            case 0x6A:
                if (!TryImm(s, 1, out long immPush8))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "push", [Imm(immPush8, 8)], null);
            case 0x69:
            case 0x6B:
            {
                if (!TryModRm(s, bits, false, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                int immSize = opcode == 0x6B ? 1 : (bits == 16 ? 2 : 4);
                if (!TryImm(s, immSize, out long immMul))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "imul", [Reg(regField, bits, s.HasRex), rm, Imm(immMul, immSize * 8)], null);
            }
            case >= 0x70 and <= 0x7F:
                return DecodeJcc(s, opcode & 0x0F, relativeBits: 8);
            case 0x80:
            case 0x81:
            case 0x83:
            {
                bool isByte = opcode == 0x80;
                int operandBits = isByte ? 8 : bits;
                if (!TryModRm(s, operandBits, isByte, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                int immSize = opcode == 0x81 ? (bits == 16 ? 2 : 4) : 1;
                if (!TryImm(s, immSize, out long immVal))
                    return Unsupported(s, [], "truncated immediate");
                string mnemonic = AluNames[regField & 7];
                if (regField >= 8)
                    return Unsupported(s, [], "unsupported group1 /reg");
                return Finish(s, mnemonic, [rm, Imm(immVal, immSize * 8)], null);
            }
            case 0x84:
            case 0x85:
            {
                int operandBits = opcode == 0x84 ? 8 : bits;
                if (!TryModRm(s, operandBits, opcode == 0x84, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                return Finish(s, "test", [rm, Reg(regField, operandBits, s.HasRex)], null);
            }
            case 0x86:
            case 0x87:
            {
                int operandBits = opcode == 0x86 ? 8 : bits;
                if (!TryModRm(s, operandBits, opcode == 0x86, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                return Finish(s, "xchg", [rm, Reg(regField, operandBits, s.HasRex)], null);
            }
            case 0x88:
            case 0x89:
            case 0x8A:
            case 0x8B:
            {
                bool isByte = opcode is 0x88 or 0x8A;
                int operandBits = isByte ? 8 : bits;
                if (!TryModRm(s, operandBits, isByte, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                X64Operand reg = Reg(regField, operandBits, s.HasRex);
                return opcode is 0x88 or 0x89
                    ? Finish(s, "mov", [rm, reg], null)
                    : Finish(s, "mov", [reg, rm], null);
            }
            case 0x8D:
            {
                if (!TryModRm(s, bits, false, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                if (rm.Kind != X64OperandKind.Memory)
                    return Unsupported(s, [], "lea requires memory operand");
                return Finish(s, "lea", [Reg(regField, bits, s.HasRex), rm], null);
            }
            case 0x8F:
            {
                if (!TryModRm(s, 64, false, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                if (regField != 0)
                    return Unsupported(s, [], "unsupported /reg in 0x8F");
                return Finish(s, "pop", [rm], null);
            }
            case 0x90:
                return Finish(s, "nop", s.RexB ? [Reg(8, 64, true)] : [], null);
            case >= 0x91 and <= 0x97:
                return Finish(s, "xchg", [Reg(0, bits, s.HasRex), Reg((opcode - 0x90) | (s.RexB ? 8 : 0), bits, s.HasRex)], null);
            case 0x98:
                return Finish(s, s.RexW == 1 ? "cdqe" : "cwde", [], null);
            case 0x99:
                return Finish(s, s.RexW == 1 ? "cqo" : "cdq", [], null);
            case 0x9C:
                return Finish(s, "pushfq", [], null);
            case 0x9D:
                return Finish(s, "popfq", [], null);
            case 0xA8:
                if (!TryImm(s, 1, out long testAl))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "test", [Reg(0, 8, s.HasRex), Imm(testAl, 8)], null);
            case 0xA9:
            {
                int immSize = bits == 16 ? 2 : 4;
                if (!TryImm(s, immSize, out long testAx))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "test", [Reg(0, bits, s.HasRex), Imm(testAx, immSize * 8)], null);
            }
            case >= 0xB0 and <= 0xB7:
                if (!TryImm(s, 1, out long movR8))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "mov", [Reg((opcode - 0xB0) | (s.RexB ? 8 : 0), 8, s.HasRex), Imm(movR8, 8)], null);
            case >= 0xB8 and <= 0xBF:
            {
                int immSize = s.RexW == 1 ? 8 : (bits == 16 ? 2 : 4);
                if (!TryImm(s, immSize, out long movR))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "mov", [Reg((opcode - 0xB8) | (s.RexB ? 8 : 0), bits, s.HasRex), Imm(movR, immSize * 8)], null);
            }
            case 0xC0:
            case 0xC1:
            {
                int operandBits = opcode == 0xC0 ? 8 : bits;
                if (!TryModRm(s, operandBits, opcode == 0xC0, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                if (!TryImm(s, 1, out long count))
                    return Unsupported(s, [], "truncated immediate");
                if (regField >= ShiftNames.Length)
                    return Unsupported(s, [], "unsupported shift /reg");
                return Finish(s, ShiftNames[regField], [rm, Imm(count, 8)], null);
            }
            case 0xC2:
                if (!TryImm(s, 2, out long retImm))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "ret", [Imm(retImm, 16)], X64Flow.Return);
            case 0xC3:
                return Finish(s, "ret", [], X64Flow.Return);
            case 0xC6:
            case 0xC7:
            {
                bool isByte = opcode == 0xC6;
                int operandBits = isByte ? 8 : bits;
                if (!TryModRm(s, operandBits, isByte, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                if (regField != 0)
                    return Unsupported(s, [], "unsupported mov /reg");
                int immSize = isByte ? 1 : (bits == 16 ? 2 : 4);
                if (!TryImm(s, immSize, out long immVal))
                    return Unsupported(s, [], "truncated immediate");
                return Finish(s, "mov", [rm, Imm(immVal, immSize * 8)], null);
            }
            case 0xC9:
                return Finish(s, "leave", [], null);
            case 0xCC:
                return Finish(s, "int3", [], X64Flow.Stop);
            case 0xD0:
            case 0xD1:
            case 0xD2:
            case 0xD3:
            {
                bool byCl = opcode is 0xD2 or 0xD3;
                int operandBits = opcode is 0xD0 or 0xD2 ? 8 : bits;
                if (!TryModRm(s, operandBits, opcode is 0xD0 or 0xD2, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                if (regField >= ShiftNames.Length)
                    return Unsupported(s, [], "unsupported shift /reg");
                X64Operand countOp = byCl ? Reg(1, 8, false) : Imm(1, 8);
                return Finish(s, ShiftNames[regField], [rm, countOp], null);
            }
            case 0xE8:
            {
                if (!TryImm(s, 4, out long rel))
                    return Unsupported(s, [], "truncated call relative");
                ulong target = unchecked(s.Address + (ulong)s.Pos + (ulong)(long)rel);
                return Finish(s, "call", [RelativeText(target)], X64Flow.Call, target);
            }
            case 0xE9:
            {
                if (!TryImm(s, 4, out long rel))
                    return Unsupported(s, [], "truncated jmp relative");
                ulong target = unchecked(s.Address + (ulong)s.Pos + (ulong)(long)rel);
                return Finish(s, "jmp", [RelativeText(target)], X64Flow.Jump, target);
            }
            case 0xEB:
            {
                if (!TryImm(s, 1, out long rel))
                    return Unsupported(s, [], "truncated jmp short");
                ulong target = unchecked(s.Address + (ulong)s.Pos + (ulong)(long)rel);
                return Finish(s, "jmp", [RelativeText(target)], X64Flow.Jump, target);
            }
            case 0xF6:
            case 0xF7:
            {
                bool isByte = opcode == 0xF6;
                int operandBits = isByte ? 8 : bits;
                if (!TryModRm(s, operandBits, isByte, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                X64Operand? immOp = null;
                if ((regField & 7) is 0 or 1)
                {
                    int immSize = isByte ? 1 : (bits == 16 ? 2 : 4);
                    if (!TryImm(s, immSize, out long imm))
                        return Unsupported(s, [], "truncated immediate");
                    immOp = Imm(imm, immSize * 8);
                }
                string name = (regField & 7) switch
                {
                    0 or 1 => "test",
                    2 => "not",
                    3 => "neg",
                    4 => "mul",
                    5 => "imul",
                    6 => "div",
                    7 => "idiv",
                    _ => "group3",
                };
                if (regField >= 8)
                    return Unsupported(s, [], "unsupported group3 /reg");
                return Finish(s, name, immOp is null ? [rm] : [rm, immOp], null);
            }
            case 0xFE:
            {
                if (!TryModRm(s, 8, true, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                if ((regField & 7) > 1)
                    return Unsupported(s, [], "unsupported group4 /reg");
                return Finish(s, (regField & 7) == 0 ? "inc" : "dec", [rm], null);
            }
            case 0xFF:
            {
                if (!TryModRm(s, bits == 16 ? 16 : 64, false, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                return (regField & 7) switch
                {
                    0 => Finish(s, "inc", [rm], null),
                    1 => Finish(s, "dec", [rm], null),
                    2 => Finish(s, "call", [rm], X64Flow.Call),
                    4 => Finish(s, "jmp", [rm], X64Flow.Jump),
                    6 => Finish(s, "push", [rm], null),
                    _ => Unsupported(s, [], "unsupported group5 /reg"),
                };
            }
            default:
                return Unsupported(s, [], $"opcode 0x{opcode:X2}");
        }
    }

    private static X64Instruction DecodeTwoByte(DecodeState s)
    {
        if (s.Pos >= s.Data.Length)
            return Unsupported(s, [], "truncated 0F opcode");
        byte opcode = s.Data[s.Pos++];
        int bits = s.DefaultBits;

        if (opcode >= 0x80 && opcode <= 0x8F)
            return DecodeJcc(s, opcode & 0x0F, relativeBits: 32);

        switch (opcode)
        {
            case 0x05:
                return Finish(s, "syscall", [], X64Flow.Stop);
            case 0x0B:
                return Finish(s, "ud2", [], X64Flow.Stop);
            case 0x1F:
            {
                if (!TryModRm(s, 32, false, out _, out _, out _))
                    return Unsupported(s, [], "truncated nop ModRM");
                return Finish(s, "nop", [], null);
            }
            case 0x1E:
                if (s.Pos < s.Data.Length && s.Data[s.Pos] is 0xFA or 0xFB)
                {
                    s.Pos++;
                    return Finish(s, "nop", [], null);
                }
                return Unsupported(s, [], "unsupported 0F 1E");
            case 0x31:
                return Finish(s, "rdtsc", [], null);
            case 0xA2:
                return Finish(s, "cpuid", [], null);
            case 0xAF:
            {
                if (!TryModRm(s, bits, false, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                return Finish(s, "imul", [Reg(regField, bits, s.HasRex), rm], null);
            }
            case 0xB6:
            case 0xB7:
            case 0xBE:
            case 0xBF:
            {
                bool sourceByte = opcode is 0xB6 or 0xBE;
                int sourceBits = sourceByte ? 8 : 16;
                int destBits = opcode is 0xB6 or 0xBE ? (s.RexW == 1 ? 64 : 32) : bits;
                if (!TryModRm(s, sourceBits, sourceByte, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                string name = opcode is 0xB6 or 0xB7 ? "movzx" : "movsx";
                return Finish(s, name, [Reg(regField, destBits, s.HasRex), rm], null);
            }
            case >= 0x40 and <= 0x4F:
            {
                if (!TryModRm(s, bits, false, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                return Finish(s, "cmov" + ConditionNames[opcode & 0x0F], [Reg(regField, bits, s.HasRex), rm], null);
            }
            case >= 0x90 and <= 0x9F:
            {
                if (!TryModRm(s, 8, true, out X64Operand rm, out int regField, out _))
                    return Unsupported(s, [], "truncated ModRM");
                if (regField >= 8 || rm.Kind != X64OperandKind.Register)
                    return Unsupported(s, [], "unsupported setcc operand");
                return Finish(s, "set" + ConditionNames[opcode & 0x0F][1..], [rm], null);
            }
            case 0x10:
            case 0x11:
            case 0x28:
            case 0x29:
            case 0x57:
            case 0x58:
            case 0x6F:
            case 0x7F:
            {
                bool isStore = opcode is 0x11 or 0x29 or 0x7F;
                string mnemonic = opcode switch
                {
                    0x10 or 0x11 => s.RepPrefix && s.Prefix66 ? "movsd"
                        : s.RepPrefix ? "movss" : s.Prefix66 ? "movupd" : "movups",
                    0x28 or 0x29 => s.Prefix66 ? "movapd" : "movaps",
                    0x57 => s.Prefix66 ? "xorpd" : "xorps",
                    0x58 => s.Prefix66 ? "addpd" : "addps",
                    0x6F => s.RepPrefix ? "movdqu" : s.Prefix66 ? "movdqa" : "movq",
                    _ => s.RepPrefix ? "movdqu" : s.Prefix66 ? "movdqa" : "movq",
                };
                int memBits = opcode is 0x10 or 0x11 ? (s.RepPrefix ? (s.Prefix66 ? 64 : 32) : 128) : 128;
                if (!TryModRm(s, memBits, false, out X64Operand rm, out int regField, out _, xmmReg: true))
                    return Unsupported(s, [], "truncated SSE ModRM");
                X64Operand xmm = Xmm(regField);
                return Finish(s, mnemonic, isStore ? [rm, xmm] : [xmm, rm], null);
            }
            default:
                return Unsupported(s, [], $"opcode 0F {opcode:X2}");
        }
    }

    private static X64Instruction DecodeJcc(DecodeState s, int condition, int relativeBits)
    {
        int immSize = relativeBits / 8;
        if (!TryImm(s, immSize, out long rel))
            return Unsupported(s, [], "truncated branch displacement");
        ulong target = unchecked(s.Address + (ulong)s.Pos + (ulong)rel);
        string mnemonic = ConditionNames[condition & 0x0F];
        return Finish(s, mnemonic, [RelativeText(target)], X64Flow.Branch, target);
    }

    private static bool TryModRm(
        DecodeState s,
        int operandBits,
        bool isByte,
        out X64Operand rm,
        out int regField,
        out bool isMemory,
        bool xmmReg = false)
    {
        rm = default!;
        regField = 0;
        isMemory = false;
        if (s.Pos >= s.Data.Length)
            return false;

        byte modrm = s.Data[s.Pos++];
        int mod = modrm >> 6;
        regField = ((modrm >> 3) & 7) | (s.RexR ? 8 : 0);
        int rmLow = modrm & 7;
        int rmIndex = rmLow | (s.RexB ? 8 : 0);

        if (mod == 3)
        {
            rm = xmmReg ? Xmm(rmIndex) : Reg(rmIndex, operandBits, s.HasRex, isByte);
            return true;
        }

        isMemory = true;
        string? baseReg = null;
        string? indexReg = null;
        int scale = 1;
        long disp = 0;
        bool ripRelative = false;

        if (rmLow == 4)
        {
            if (s.Pos >= s.Data.Length)
                return false;
            byte sib = s.Data[s.Pos++];
            scale = 1 << ((sib >> 6) & 3);
            int indexLow = (sib >> 3) & 7;
            int indexFull = indexLow | (s.RexX ? 8 : 0);
            int baseLow = sib & 7;
            int baseFull = baseLow | (s.RexB ? 8 : 0);
            if (!(indexFull == 4 && !s.RexX))
                indexReg = Reg64Name(indexFull);
            if (mod == 0 && baseLow == 5)
            {
                if (!TryImm(s, 4, out long sibDisp))
                    return false;
                disp = sibDisp;
            }
            else
            {
                baseReg = Reg64Name(baseFull);
            }
        }
        else if (mod == 0 && rmLow == 5)
        {
            if (!TryImm(s, 4, out long ripDisp))
                return false;
            disp = ripDisp;
            ripRelative = true;
            baseReg = "rip";
        }
        else
        {
            baseReg = Reg64Name(rmIndex);
        }

        if (mod == 1)
        {
            if (!TryImm(s, 1, out long disp8))
                return false;
            disp += disp8;
        }
        else if (mod == 2)
        {
            if (!TryImm(s, 4, out long disp32))
                return false;
            disp += disp32;
        }

        var memory = new X64MemoryOperand(baseReg, indexReg, scale, disp, operandBits, ripRelative);
        rm = new X64Operand(X64OperandKind.Memory, FormatMemory(memory), null, 0, memory, operandBits);
        return true;
    }

    private static bool TryImm(DecodeState s, int size, out long value)
    {
        value = 0;
        if (s.Pos + size > s.Data.Length)
            return false;
        ReadOnlySpan<byte> slice = s.Data.AsSpan(s.Pos, size);
        s.Pos += size;
        value = size switch
        {
            1 => (sbyte)slice[0],
            2 => BinaryPrimitives.ReadInt16LittleEndian(slice),
            4 => BinaryPrimitives.ReadInt32LittleEndian(slice),
            8 => BinaryPrimitives.ReadInt64LittleEndian(slice),
            _ => 0,
        };
        return true;
    }

    private static X64Operand Reg(int index, int bits, bool rexPresent, bool isByte = false)
    {
        string name = bits switch
        {
            8 => isByte && !rexPresent && index is >= 4 and <= 7 ? Reg8NoRex[index] : Reg8Rex[index & 15],
            16 => Reg16[index & 15],
            32 => Reg32[index & 15],
            _ => Reg64[index & 15],
        };
        return new X64Operand(X64OperandKind.Register, name, name, 0, null, bits);
    }

    private static X64Operand Xmm(int index)
    {
        string name = $"xmm{index & 15}";
        return new X64Operand(X64OperandKind.Register, name, name, 0, null, 128);
    }

    private static X64Operand Imm(long value, int bits) =>
        new(X64OperandKind.Immediate, FormatImmediate(value, bits), null, value, null, bits);

    private static X64Operand RelativeText(ulong target) =>
        new(X64OperandKind.Immediate, $"0x{target:X}", null, unchecked((long)target), null, 64);

    private static string Reg64Name(int index) => Reg64[index & 15];

    private static string FormatImmediate(long value, int bits)
    {
        if (bits <= 32 && value < 0)
            return $"-0x{(-value):X}";
        return $"0x{unchecked((ulong)value):X}";
    }

    private static string FormatMemory(X64MemoryOperand memory)
    {
        string size = memory.SizeBits switch
        {
            8 => "byte ptr ",
            16 => "word ptr ",
            32 => "dword ptr ",
            64 => "qword ptr ",
            128 => "xmmword ptr ",
            _ => "",
        };
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(memory.BaseRegister))
            parts.Add(memory.BaseRegister);
        if (!string.IsNullOrEmpty(memory.IndexRegister))
        {
            string index = memory.Scale > 1 ? $"{memory.IndexRegister}*{memory.Scale}" : memory.IndexRegister;
            parts.Add(index);
        }
        string inside = string.Join(" + ", parts);
        if (memory.Displacement != 0)
        {
            if (memory.Displacement > 0)
                inside = inside.Length == 0 ? $"0x{memory.Displacement:X}" : $"{inside} + 0x{memory.Displacement:X}";
            else
                inside = inside.Length == 0 ? $"-0x{(-memory.Displacement):X}" : $"{inside} - 0x{(-memory.Displacement):X}";
        }
        else if (inside.Length == 0)
        {
            inside = "0x0";
        }
        return $"{size}[{inside}]";
    }

    private static X64Instruction Finish(
        DecodeState s,
        string mnemonic,
        IReadOnlyList<X64Operand> operands,
        X64Flow? flow,
        ulong? directTarget = null)
    {
        int length = s.Pos;
        byte[] bytes = s.Data[..length];
        ulong? ripTarget = null;
        foreach (X64Operand operand in operands)
        {
            if (operand.Memory is { RipRelative: true } memory)
            {
                ulong nextRip = s.Address + (ulong)length;
                ripTarget = unchecked(nextRip + (ulong)memory.Displacement);
                break;
            }
        }
        X64Flow effectiveFlow = flow ?? (mnemonic == "ret" || mnemonic == "retq" ? X64Flow.Return : X64Flow.Next);
        return new X64Instruction
        {
            Address = s.Address,
            Length = length,
            Bytes = bytes,
            Mnemonic = mnemonic,
            Operands = operands,
            OperandsText = string.Join(", ", operands.Select(operand => operand.Text)),
            Flow = effectiveFlow,
            DirectTarget = directTarget,
            RipTarget = ripTarget,
            Condition = mnemonic,
        };
    }

    private static X64Instruction Unsupported(DecodeState s, ReadOnlySpan<byte> _, string reason)
    {
        int length = Math.Max(1, Math.Min(s.Data.Length, Math.Max(s.Pos, 1)));
        // If the failure happened mid-instruction, consume up to what was already parsed so the
        // linear sweep can continue; malformed/unknown opcodes are shown with their raw byte.
        byte[] bytes = s.Data[..length];
        return new X64Instruction
        {
            Address = s.Address,
            Length = length,
            Bytes = bytes,
            Mnemonic = "db",
            OperandsText = string.Join(" ", bytes.Select(b => $"0x{b:X2}")),
            IsUnsupported = true,
            UnsupportedReason = reason,
            Flow = X64Flow.Next,
        };
    }

    private static X64Instruction Unsupported(ulong address, ReadOnlySpan<byte> data, string reason)
    {
        int length = Math.Max(1, Math.Min(data.Length, 1));
        byte[] bytes = data[..length].ToArray();
        return new X64Instruction
        {
            Address = address,
            Length = length,
            Bytes = bytes,
            Mnemonic = "db",
            OperandsText = $"0x{bytes[0]:X2}",
            IsUnsupported = true,
            UnsupportedReason = reason,
            Flow = X64Flow.Next,
        };
    }
}
