using System.Buffers.Binary;
using System.Globalization;

namespace GameBench.Engine;

public sealed record AssemblyResult(bool Success, byte[] Bytes, string Error);

/// <summary>
/// Tiny deterministic x86-64 byte-patch assembler for common patch sequences, labels,
/// relative jumps/calls and absolute jump trampolines. This is intentionally not a full
/// assembler: unknown syntax returns an explicit error instead of guessing.
/// </summary>
public static class X64Assembler
{
    private sealed record Line(int Index, string Text, string? Label, string Mnemonic, string Operands, int Offset, int Size);

    public static AssemblyResult Assemble(string source, ulong baseAddress = 0)
    {
        if (string.IsNullOrWhiteSpace(source))
            return new AssemblyResult(false, [], "Assembly source is empty.");

        var parsed = new List<(int Index, string? Label, string Mnemonic, string Operands)>();
        string[] rawLines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < rawLines.Length; i++)
        {
            string line = rawLines[i];
            int comment = line.IndexOfAny([';', '#']);
            if (comment >= 0)
                line = line[..comment];
            // Strip // comments only when not part of syntax (our subset has none).
            int slash = line.IndexOf("//", StringComparison.Ordinal);
            if (slash >= 0)
                line = line[..slash];
            line = line.Trim();
            if (line.Length == 0)
                continue;

            string? label = null;
            int colon = line.IndexOf(':');
            if (colon > 0 && IsIdentifier(line[..colon].Trim()))
            {
                label = line[..colon].Trim();
                line = line[(colon + 1)..].Trim();
            }
            if (line.Length == 0)
            {
                parsed.Add((i + 1, label, "", ""));
                continue;
            }
            int split = line.IndexOfAny([' ', '\t']);
            string mnemonic = split < 0 ? line : line[..split];
            string operands = split < 0 ? "" : line[(split + 1)..].Trim();
            parsed.Add((i + 1, label, mnemonic.ToLowerInvariant(), operands));
        }

        var labels = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<Line>();
        int offset = 0;
        foreach ((int index, string? label, string mnemonic, string operands) in parsed)
        {
            if (label is not null)
            {
                if (!labels.TryAdd(label, baseAddress + (ulong)offset))
                    return new AssemblyResult(false, [], $"Line {index}: duplicate label '{label}'.");
            }
            if (mnemonic.Length == 0)
                continue;
            if (!EstimateSize(mnemonic, operands, out int size, out string? error))
                return new AssemblyResult(false, [], $"Line {index}: {error}");
            lines.Add(new Line(index, rawLines[index - 1], label, mnemonic, operands, offset, size));
            offset += size;
        }

        byte[] output = new byte[offset];
        int cursor = 0;
        foreach (Line line in lines)
        {
            try
            {
                cursor = Encode(line, labels, baseAddress, output, cursor);
            }
            catch (ArgumentException ex)
            {
                return new AssemblyResult(false, [], $"Line {line.Index}: {ex.Message}");
            }
        }
        return new AssemblyResult(true, output, "");
    }

    public static byte[] BuildAbsoluteJump(ulong target)
    {
        byte[] bytes = new byte[14];
        bytes[0] = 0xFF; // jmp qword ptr [rip + 0]
        bytes[1] = 0x25;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(6), target);
        return bytes;
    }

    public static byte[] BuildRelativeJump(ulong fromAddress, ulong target)
    {
        long displacement = unchecked((long)target - (long)(fromAddress + 5));
        if (displacement < int.MinValue || displacement > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(target), "Target is outside the ±2 GiB rel32 range; use BuildAbsoluteJump.");
        byte[] bytes = new byte[5];
        bytes[0] = 0xE9;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), (int)displacement);
        return bytes;
    }

    public static bool TryParseHexBytes(string text, out byte[] bytes, out string error)
    {
        var result = new List<byte>();
        string cleaned = text.Replace("0x", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" ", "").Replace("\t", "").Replace("\n", "").Replace("\r", "")
            .Replace(",", "").Replace("_", "");
        if (cleaned.Length == 0 || cleaned.Length % 2 != 0)
        {
            bytes = [];
            error = "Hex byte string must contain an even non-zero number of hex digits (e.g. 'B8 2A 00 00 00 C3').";
            return false;
        }
        for (int i = 0; i < cleaned.Length; i += 2)
        {
            if (!byte.TryParse(cleaned.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value))
            {
                bytes = [];
                error = $"Invalid hex byte near '{cleaned.Substring(i, 2)}'.";
                return false;
            }
            result.Add(value);
        }
        bytes = result.ToArray();
        error = "";
        return true;
    }

    private static bool EstimateSize(string mnemonic, string operands, out int size, out string? error)
    {
        size = 0;
        error = null;
        switch (mnemonic)
        {
            case "nop":
            case "ret":
            case "int3":
            case "leave":
            case "hlt":
            case "push" when IsRegisterOnly(operands, "rbp") || IsRegisterOnly(operands, "rax"):
            case "pop" when IsRegisterOnly(operands, "rbp") || IsRegisterOnly(operands, "rax"):
                size = 1;
                return true;
            case "xor":
            case "inc":
            case "dec":
            case "jmp" when IsRegisterOnly(operands, "rax") || IsRegisterOnly(operands, "rdi"):
            case "call" when IsRegisterOnly(operands, "rax") || IsRegisterOnly(operands, "rdi"):
                size = 2;
                return true;
            case "db":
            case "hex":
            {
                if (!TryParseDbOperands(operands, out byte[] data, out error))
                    return false;
                size = data.Length;
                return true;
            }
            case "jmp":
            case "call":
            case "je":
            case "jz":
            case "jne":
            case "jnz":
            case "jl":
            case "jle":
            case "jg":
            case "jge":
            case "jb":
            case "jae":
            case "ja":
            case "jbe":
                if (mnemonic is "jmp" or "call")
                {
                    size = 5;
                }
                else
                {
                    size = 6;
                }
                return true;
            case "push":
                if (TryParseImmediate(operands, out _, out error))
                {
                    size = 5;
                    return true;
                }
                return false;
            case "mov":
            case "add":
            case "sub":
                return EstimateMovAluSize(mnemonic, operands, out size, out error);
            default:
                error = $"unsupported mnemonic '{mnemonic}'";
                return false;
        }
    }

    private static bool EstimateMovAluSize(string mnemonic, string operands, out int size, out string? error)
    {
        size = 0; error = null;
        string[] parts = SplitOperands(operands);
        if (parts.Length != 2)
        {
            error = $"'{mnemonic}' expects two operands";
            return false;
        }
        string dst = parts[0].Trim().ToLowerInvariant();
        if (mnemonic == "mov")
        {
            if (dst is "eax" or "ecx" or "edx" or "ebx" or "esi" or "edi" or "r8d" or "r9d" or "r10d" or "r11d" or "r12d" or "r13d" or "r14d" or "r15d")
            {
                if (TryParseImmediate(parts[1], out _, out _)) { size = 5; return true; }
            }
            if (dst is "rax" or "rcx" or "rdx" or "rbx" or "rsi" or "rdi" or "r8" or "r9" or "r10" or "r11" or "r12" or "r13" or "r14" or "r15")
            {
                if (TryParseImmediate(parts[1], out _, out _)) { size = 10; return true; }
            }
            error = $"unsupported mov pattern '{operands}'";
            return false;
        }
        if (mnemonic is "add" or "sub" or "push")
        {
            if (mnemonic == "push" && dst.Length > 0 && TryParseImmediate(parts[0], out _, out _))
            {
                // push imm32 with a single operand
            }
            if (mnemonic != "push" && dst == "eax" && TryParseImmediate(parts[1], out _, out _)) { size = 5; return true; }
            if (mnemonic == "push" && TryParseImmediate(parts[0], out _, out _)) { size = 5; return true; }
            error = $"unsupported {mnemonic} pattern '{operands}'";
            return false;
        }
        error = $"unsupported {mnemonic} pattern";
        return false;
    }

    private static int Encode(Line line, Dictionary<string, ulong> labels, ulong baseAddress, byte[] output, int cursor)
    {
        string operands = line.Operands;
        switch (line.Mnemonic)
        {
            case "nop": output[cursor++] = 0x90; break;
            case "ret": output[cursor++] = 0xC3; break;
            case "int3": output[cursor++] = 0xCC; break;
            case "leave": output[cursor++] = 0xC9; break;
            case "hlt": output[cursor++] = 0xF4; break;
            case "push":
            {
                if (TryParseImmediate(operands, out ulong value, out _))
                {
                    output[cursor++] = 0x68;
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(cursor), unchecked((int)value));
                    cursor += 4;
                }
                else if (IsRegisterOnly(operands, "rbp")) output[cursor++] = 0x55;
                else if (IsRegisterOnly(operands, "rax")) output[cursor++] = 0x50;
                else throw new ArgumentException("supported push forms: push rbp, push rax, push imm32");
                break;
            }
            case "pop":
                if (IsRegisterOnly(operands, "rbp")) output[cursor++] = 0x5D;
                else if (IsRegisterOnly(operands, "rax")) output[cursor++] = 0x58;
                else throw new ArgumentException("supported pop forms: pop rbp, pop rax");
                break;
            case "mov":
            {
                string[] parts = SplitOperands(operands);
                if (parts.Length != 2)
                    throw new ArgumentException("mov expects two operands");
                string dst = parts[0].Trim().ToLowerInvariant();
                if (!TryParseImmediate(parts[1], out ulong value, out string? parseError))
                    throw new ArgumentException(parseError ?? "unsupported mov source");
                int? reg32 = dst switch
                {
                    "eax" => 0, "ecx" => 1, "edx" => 2, "ebx" => 3, "esi" => 6, "edi" => 7,
                    "r8d" => 8, "r9d" => 9, "r10d" => 10, "r11d" => 11, "r12d" => 12, "r13d" => 13, "r14d" => 14, "r15d" => 15,
                    _ => null,
                };
                if (reg32 is int r32)
                {
                    output[cursor++] = (byte)(0xB8 + r32);
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(cursor), unchecked((int)value));
                    cursor += 4;
                    break;
                }
                int? reg64 = dst switch
                {
                    "rax" => 0, "rcx" => 1, "rdx" => 2, "rbx" => 3, "rsi" => 6, "rdi" => 7,
                    "r8" => 8, "r9" => 9, "r10" => 10, "r11" => 11, "r12" => 12, "r13" => 13, "r14" => 14, "r15" => 15,
                    _ => null,
                };
                if (reg64 is int r64)
                {
                    output[cursor++] = (byte)((r64 >= 8 ? 0x49 : 0x48));
                    output[cursor++] = (byte)(0xB8 + (r64 & 7));
                    BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(cursor), value);
                    cursor += 8;
                    break;
                }
                throw new ArgumentException($"unsupported mov destination '{dst}'");
            }
            case "xor":
            {
                string[] parts = SplitOperands(operands);
                if (parts.Length != 2 || !parts[0].Trim().Equals(parts[1].Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("only xor reg,reg zeroing is supported");
                string reg = parts[0].Trim().ToLowerInvariant();
                switch (reg)
                {
                    case "eax": output[cursor++] = 0x31; output[cursor++] = 0xC0; break;
                    case "ecx": output[cursor++] = 0x31; output[cursor++] = 0xC9; break;
                    case "edx": output[cursor++] = 0x31; output[cursor++] = 0xD2; break;
                    case "ebx": output[cursor++] = 0x31; output[cursor++] = 0xDB; break;
                    case "esi": output[cursor++] = 0x31; output[cursor++] = 0xF6; break;
                    case "edi": output[cursor++] = 0x31; output[cursor++] = 0xFF; break;
                    case "rax": output[cursor++] = 0x48; output[cursor++] = 0x31; output[cursor++] = 0xC0; break;
                    case "rdi": output[cursor++] = 0x48; output[cursor++] = 0x31; output[cursor++] = 0xFF; break;
                    default: throw new ArgumentException($"unsupported xor register '{reg}'");
                }
                break;
            }
            case "inc":
                if (IsRegisterOnly(operands, "eax")) { output[cursor++] = 0xFF; output[cursor++] = 0xC0; }
                else throw new ArgumentException("supported inc form: inc eax");
                break;
            case "dec":
                if (IsRegisterOnly(operands, "eax")) { output[cursor++] = 0xFF; output[cursor++] = 0xC8; }
                else throw new ArgumentException("supported dec form: dec eax");
                break;
            case "add":
            case "sub":
            {
                string[] parts = SplitOperands(operands);
                string? parseError = null;
                if (parts.Length != 2 || !parts[0].Trim().Equals("eax", StringComparison.OrdinalIgnoreCase) ||
                    !TryParseImmediate(parts[1], out ulong value, out parseError))
                    throw new ArgumentException(parseError ?? $"supported {line.Mnemonic} form: {line.Mnemonic} eax, imm32");
                output[cursor++] = line.Mnemonic == "add" ? (byte)0x05 : (byte)0x2D;
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(cursor), unchecked((int)value));
                cursor += 4;
                break;
            }
            case "jmp":
            case "call":
            case "je":
            case "jz":
            case "jne":
            case "jnz":
            case "jl":
            case "jle":
            case "jg":
            case "jge":
            case "jb":
            case "jae":
            case "ja":
            case "jbe":
            {
                if (line.Mnemonic is "jmp" or "call" && IsRegisterOnly(operands, "rax"))
                {
                    output[cursor++] = 0xFF;
                    output[cursor++] = line.Mnemonic == "jmp" ? (byte)0xE0 : (byte)0xD0;
                    break;
                }
                if (line.Mnemonic is "jmp" or "call" && IsRegisterOnly(operands, "rdi"))
                {
                    output[cursor++] = 0xFF;
                    output[cursor++] = line.Mnemonic == "jmp" ? (byte)0xE7 : (byte)0xD7;
                    break;
                }
                ulong target = ResolveTarget(operands, labels, baseAddress);
                long displacement = unchecked((long)target - (long)(baseAddress + (ulong)line.Offset + (ulong)line.Size));
                if (displacement < int.MinValue || displacement > int.MaxValue)
                    throw new ArgumentException("branch target is outside the relative 32-bit range; use an absolute trampoline");
                if (line.Mnemonic is "jmp" or "call")
                {
                    output[cursor++] = line.Mnemonic == "jmp" ? (byte)0xE9 : (byte)0xE8;
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(cursor), (int)displacement);
                    cursor += 4;
                }
                else
                {
                    byte condition = line.Mnemonic switch
                    {
                        "je" or "jz" => 0x84,
                        "jne" or "jnz" => 0x85,
                        "jb" => 0x82,
                        "jae" => 0x83,
                        "jbe" => 0x86,
                        "ja" => 0x87,
                        "jl" => 0x8C,
                        "jge" => 0x8D,
                        "jle" => 0x8E,
                        "jg" => 0x8F,
                        _ => 0x84,
                    };
                    output[cursor++] = 0x0F;
                    output[cursor++] = condition;
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(cursor), (int)displacement);
                    cursor += 4;
                }
                break;
            }
            case "db":
            case "hex":
            {
                if (!TryParseDbOperands(operands, out byte[] data, out string? error))
                    throw new ArgumentException(error ?? "invalid db bytes");
                data.CopyTo(output, cursor);
                cursor += data.Length;
                break;
            }
            default:
                throw new ArgumentException($"unsupported mnemonic '{line.Mnemonic}'");
        }
        return cursor;
    }

    private static ulong ResolveTarget(string text, Dictionary<string, ulong> labels, ulong baseAddress)
    {
        string target = text.Trim();
        if (labels.TryGetValue(target, out ulong address))
            return address;
        if (TryParseImmediate(target, out ulong value, out string? error))
            return value;
        throw new ArgumentException(error ?? $"unknown label/target '{target}'");
    }

    private static bool TryParseImmediate(string text, out ulong value, out string? error)
    {
        error = null;
        string token = text.Trim().ToLowerInvariant();
        if (token.StartsWith("0x", StringComparison.Ordinal))
        {
            if (ulong.TryParse(token[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                return true;
            error = $"invalid hex immediate '{text}'";
            return false;
        }
        if (token.StartsWith("-0x", StringComparison.Ordinal))
        {
            if (long.TryParse(token[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long signedHex))
            {
                value = unchecked((ulong)signedHex);
                return true;
            }
        }
        if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed))
        {
            value = unchecked((ulong)signed);
            return true;
        }
        value = 0;
        error = $"invalid immediate '{text}'";
        return false;
    }

    private static bool TryParseDbOperands(string operands, out byte[] data, out string? error)
    {
        error = null;
        data = [];
        string[] tokens = operands.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var bytes = new List<byte>();
        foreach (string token in tokens)
        {
            string t = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token;
            if (t.Length == 1 && byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b1))
                bytes.Add(b1);
            else if (t.Length == 2 && byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b2))
                bytes.Add(b2);
            else if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dec) && dec is >= 0 and <= 255)
                bytes.Add((byte)dec);
            else
            {
                error = $"invalid db/hex byte '{token}'";
                return false;
            }
        }
        if (bytes.Count == 0)
        {
            error = "db/hex expects at least one byte";
            return false;
        }
        data = bytes.ToArray();
        return true;
    }

    private static string[] SplitOperands(string operands) =>
        operands.Split(',', StringSplitOptions.TrimEntries);

    private static bool IsRegisterOnly(string operands, string register) =>
        operands.Trim().Equals(register, StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentifier(string text)
    {
        if (text.Length == 0 || !(char.IsLetter(text[0]) || text[0] == '_'))
            return false;
        return text.Skip(1).All(c => char.IsLetterOrDigit(c) || c == '_');
    }
}
