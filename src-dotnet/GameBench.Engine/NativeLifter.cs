using System.Globalization;
using System.Text;

namespace GameBench.Engine;

internal sealed class NativeBlock
{
    public required ulong Start { get; init; }
    public required ulong End { get; set; }
    public required List<X64Instruction> Instructions { get; init; }
    public required List<ulong> Successors { get; init; }
    public required bool IsReturn { get; init; }
    public bool HasUnsupported { get; set; }
}

internal sealed record NativeLiftResult(string Source, int UnsupportedCount, int Calls, IReadOnlyList<string> CallNames);

/// <summary>
/// Small deterministic x86-64 -> C-like lifter for common compiled code shapes
/// (moves, arithmetic, compare/test + branches, calls, returns). It tracks symbolic register
/// expressions and stack locals; unsupported instructions are emitted as explicit comments
/// and counted, never silently guessed.
/// </summary>
internal static class NativeLifter
{
    private static readonly string[] AbiArgRegisters = ["rdi", "rsi", "rdx", "rcx", "r8", "r9"];
    private static readonly string[] CallerSaved = ["rax", "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11"];

    public static NativeLiftResult Lift(
        ElfBinary elf,
        string functionName,
        ulong functionAddress,
        IReadOnlyList<NativeBlock> blocks)
    {
        var regs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rdi"] = "arg0",
            ["rsi"] = "arg1",
            ["rdx"] = "arg2",
            ["rcx"] = "arg3",
            ["r8"] = "arg4",
            ["r9"] = "arg5",
            ["rbp"] = "rbp",
            ["rsp"] = "rsp",
        };
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var stack = new List<string>();
        var lines = new List<string>();
        var callNames = new List<string>();
        int unsupported = 0;
        int calls = 0;
        int tempCounter = 0;
        (string Kind, string Left, string Right)? lastCompare = null;

        HashSet<ulong> blockStarts = blocks.Select(block => block.Start).ToHashSet();
        var sortedBlocks = blocks.OrderBy(block => block.Start).ToList();

        string RegExpr(string? name)
        {
            if (string.IsNullOrEmpty(name))
                return "?";
            string canonical = CanonicalRegister(name);
            return regs.TryGetValue(canonical, out string? value) ? value : canonical;
        }

        string WriteRegister(string? name, string expression)
        {
            if (string.IsNullOrEmpty(name))
                return "";
            string canonical = CanonicalRegister(name);
            regs[canonical] = expression;
            assigned.Add(canonical);
            return canonical;
        }

        string MemoryExpr(X64Operand operand)
        {
            X64MemoryOperand memory = operand.Memory!;
            string width = memory.SizeBits switch
            {
                8 => "u8",
                16 => "u16",
                32 => "u32",
                _ => "u64",
            };
            if (memory.RipRelative)
            {
                ulong target = unchecked(operandTextTarget(operand));
                if (elf.TryGetNearestString(target, out NativeStringInfo found))
                    return $"\"{EscapeString(found.Value)}\"";
                string? symbol = elf.ResolveName(target);
                if (!string.IsNullOrEmpty(symbol))
                    return symbol;
                return $"data_{target:X}";
            }

            string? baseName = memory.BaseRegister;
            if (baseName == "rbp")
            {
                long offset = memory.Displacement;
                if (offset < 0)
                    return $"local_{(-offset):X}";
                if (offset > 0)
                    return $"frame_{offset:X}";
                return "local_0";
            }
            if (baseName == "rsp")
                return $"stack_{Math.Abs(memory.Displacement):X}";

            string baseExpr = RegExpr(baseName);
            if (memory.Displacement == 0 && string.IsNullOrEmpty(memory.IndexRegister))
                return $"*({width} *)({baseExpr})";
            var inside = new List<string> { baseExpr };
            if (!string.IsNullOrEmpty(memory.IndexRegister))
            {
                string idx = RegExpr(memory.IndexRegister);
                inside.Add(memory.Scale > 1 ? $"{idx} * {memory.Scale}" : idx);
            }
            if (memory.Displacement > 0)
                inside.Add($"0x{memory.Displacement:X}");
            else if (memory.Displacement < 0)
                inside.Add($"-0x{(-memory.Displacement):X}");
            return $"*({width} *)({string.Join(" + ", inside)})";
        }

        ulong operandTextTarget(X64Operand operand)
        {
            X64MemoryOperand memory = operand.Memory!;
            // Decoder stores the resolved target on the instruction; this fallback should not be reached.
            return unchecked((ulong)memory.Displacement);
        }

        string Expr(X64Operand operand, X64Instruction instruction)
        {
            return operand.Kind switch
            {
                X64OperandKind.Register => RegExpr(operand.Register),
                X64OperandKind.Immediate => operand.Text,
                X64OperandKind.Memory => MemoryForInstruction(operand, instruction),
                _ => "?",
            };
        }

        string MemoryForInstruction(X64Operand operand, X64Instruction instruction)
        {
            X64MemoryOperand memory = operand.Memory!;
            if (memory.RipRelative && instruction.RipTarget is ulong target)
            {
                if (elf.TryGetNearestString(target, out NativeStringInfo found))
                    return $"\"{EscapeString(found.Value)}\"";
                string? symbol = elf.ResolveName(target);
                if (!string.IsNullOrEmpty(symbol))
                    return symbol;
                return $"data_{target:X}";
            }
            return MemoryExpr(operand);
        }

        string LValue(X64Operand operand, X64Instruction instruction) =>
            operand.Kind == X64OperandKind.Memory ? MemoryForInstruction(operand, instruction) : RegExpr(operand.Register);

        void Emit(string text) => lines.Add("    " + text);

        string ResolveCallName(ulong target)
        {
            string? imported = elf.ResolveImportName(target);
            if (!string.IsNullOrEmpty(imported))
                return imported;
            string? symbol = elf.ResolveName(target);
            if (!string.IsNullOrEmpty(symbol))
                return symbol;
            return $"sub_{target:X}";
        }

        string CallArgs()
        {
            var args = new List<string>();
            foreach (string register in AbiArgRegisters)
            {
                if (!assigned.Contains(register))
                    break;
                args.Add(RegExpr(register));
            }
            return string.Join(", ", args);
        }

        string? ConditionFor(string mnemonic)
        {
            if (lastCompare is null)
                return null;
            (string kind, string left, string right) = lastCompare.Value;
            bool test = kind == "test";
            string term = test ? $"({left} & {right})" : left;
            string other = test ? "0" : right;
            return mnemonic switch
            {
                "je" or "jz" => test ? $"{term} == 0" : $"{left} == {right}",
                "jne" or "jnz" => test ? $"{term} != 0" : $"{left} != {right}",
                "jl" or "jnge" => $"{term} < {other}",
                "jle" or "jng" => $"{term} <= {other}",
                "jg" or "jnle" => $"{term} > {other}",
                "jge" or "jnl" => $"{term} >= {other}",
                "jb" or "jnae" or "jc" => $"(u64){term} < (u64){other}",
                "jbe" or "jna" => $"(u64){term} <= (u64){other}",
                "ja" or "jnbe" => $"(u64){term} > (u64){other}",
                "jae" or "jnb" or "jnc" => $"(u64){term} >= (u64){other}",
                _ => null,
            };
        }

        static string AliasName(string mnemonic) => mnemonic switch
        {
            "add" or "add.ovf" => "+",
            "sub" => "-",
            "imul" or "mul" => "*",
            "and" => "&",
            "or" => "|",
            "xor" => "^",
            "shl" or "sal" => "<<",
            "shr" => ">>",
            "sar" => ">>",
            _ => mnemonic,
        };

        Emit($"// pseudo-C lifted for {functionName} @ 0x{functionAddress:X} (best effort subset)");
        Emit($"{SafeFunctionName(functionName)}() {{");

        foreach (NativeBlock block in sortedBlocks)
        {
            lines.Add($"L_{block.Start:X}:");
            foreach (X64Instruction instruction in block.Instructions)
            {
                string mnemonic = instruction.Mnemonic;
                if (instruction.IsUnsupported)
                {
                    unsupported++;
                    Emit($"// unsupported: {instruction.Text} ({instruction.UnsupportedReason})");
                    continue;
                }
                IReadOnlyList<X64Operand> ops = instruction.Operands;
                switch (mnemonic)
                {
                    case "nop":
                    case "endbr64":
                    case "endbr32":
                    case "leave":
                    case "cdqe":
                    case "cwde":
                    case "cqo":
                    case "cdq":
                    case "int3":
                        break;
                    case "syscall":
                        Emit("syscall();");
                        break;
                    case "ud2":
                        Emit("__builtin_trap();");
                        break;
                    case "push":
                        if (ops.Count == 1)
                            stack.Add(Expr(ops[0], instruction));
                        break;
                    case "pop":
                        if (ops.Count == 1)
                        {
                            string popped = stack.Count > 0 ? stack[^1] : "stack_value";
                            if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                            WriteRegister(ops[0].Register, popped);
                        }
                        break;
                    case "mov":
                    case "movsxd":
                    case "movzx":
                    case "movsx":
                    case "movabs":
                        if (ops.Count == 2)
                        {
                            string source = Expr(ops[1], instruction);
                            if (mnemonic is "movzx" or "movsx" or "movsxd")
                                source = $"({mnemonic} {source})";
                            if (ops[0].Kind == X64OperandKind.Memory)
                                Emit($"{MemoryForInstruction(ops[0], instruction)} = {source};");
                            else
                                WriteRegister(ops[0].Register, source);
                        }
                        break;
                    case "lea":
                        if (ops.Count == 2 && ops[0].Kind == X64OperandKind.Register)
                        {
                            if (ops[1].Kind == X64OperandKind.Memory)
                            {
                                X64MemoryOperand memory = ops[1].Memory!;
                                if (memory.RipRelative && instruction.RipTarget is ulong ripTarget)
                                {
                                    if (elf.TryGetNearestString(ripTarget, out NativeStringInfo found))
                                        WriteRegister(ops[0].Register, $"\"{EscapeString(found.Value)}\"");
                                    else
                                        WriteRegister(ops[0].Register, $"&{(elf.ResolveName(ripTarget) ?? $"data_{ripTarget:X}")}");
                                }
                                else if (memory.BaseRegister == "rbp" && memory.Displacement < 0)
                                {
                                    WriteRegister(ops[0].Register, $"&local_{(-memory.Displacement):X}");
                                }
                                else
                                {
                                    WriteRegister(ops[0].Register, $"&{MemoryForInstruction(ops[1], instruction)}");
                                }
                            }
                        }
                        break;
                    case "xor":
                    case "sub":
                    case "add":
                    case "and":
                    case "or":
                    case "imul":
                    case "shl":
                    case "shr":
                    case "sar":
                    case "sal":
                    case "adc":
                    case "sbb":
                    {
                        if (ops.Count == 3)
                        {
                            string left = Expr(ops[1], instruction);
                            string right = Expr(ops[2], instruction);
                            string expression = $"({left} {AliasName(mnemonic)} {right})";
                            if (ops[0].Kind == X64OperandKind.Memory)
                                Emit($"{LValue(ops[0], instruction)} = {expression};");
                            else
                                WriteRegister(ops[0].Register, expression);
                            break;
                        }
                        if (ops.Count != 2)
                        {
                            unsupported++;
                            Emit($"// unsupported: {instruction.Text}");
                            break;
                        }
                        string dst = LValue(ops[0], instruction);
                        string src = Expr(ops[1], instruction);
                        if (ops[0].Kind == X64OperandKind.Register &&
                            ops[1].Kind == X64OperandKind.Register &&
                            ops[0].Register == ops[1].Register &&
                            mnemonic is "xor" or "sub")
                        {
                            WriteRegister(ops[0].Register, "0");
                            break;
                        }
                        string combined = mnemonic == "imul"
                            ? $"({dst} * {src})"
                            : $"({dst} {AliasName(mnemonic)} {src})";
                        if (ops[0].Kind == X64OperandKind.Memory)
                            Emit($"{dst} = {combined};");
                        else
                            WriteRegister(ops[0].Register, combined);
                        break;
                    }
                    case "not":
                    case "neg":
                        if (ops.Count == 1)
                        {
                            string op = Expr(ops[0], instruction);
                            string expression = mnemonic == "not" ? $"(~{op})" : $"(-{op})";
                            if (ops[0].Kind == X64OperandKind.Memory)
                                Emit($"{LValue(ops[0], instruction)} = {expression};");
                            else
                                WriteRegister(ops[0].Register, expression);
                        }
                        break;
                    case "inc":
                    case "dec":
                        if (ops.Count == 1)
                        {
                            string op = Expr(ops[0], instruction);
                            string expression = mnemonic == "inc" ? $"({op} + 1)" : $"({op} - 1)";
                            if (ops[0].Kind == X64OperandKind.Memory)
                                Emit($"{LValue(ops[0], instruction)} = {expression};");
                            else
                                WriteRegister(ops[0].Register, expression);
                        }
                        break;
                    case "cmp":
                    case "test":
                        if (ops.Count == 2)
                            lastCompare = (mnemonic, Expr(ops[0], instruction), Expr(ops[1], instruction));
                        break;
                    case "call":
                    {
                        calls++;
                        string args = CallArgs();
                        if (instruction.DirectTarget is ulong target)
                        {
                            string name = ResolveCallName(target);
                            callNames.Add(name);
                            string result = $"call_{++tempCounter}";
                            Emit($"u64 {result} = {name}({args});");
                            WriteRegister("rax", result);
                        }
                        else if (ops.Count == 1)
                        {
                            string targetExpr = Expr(ops[0], instruction);
                            Emit($"u64 call_{++tempCounter} = (*{targetExpr})({args});");
                            WriteRegister("rax", $"call_{tempCounter}");
                        }
                        foreach (string callerSaved in CallerSaved)
                        {
                            if (callerSaved != "rax")
                                assigned.Remove(callerSaved);
                        }
                        break;
                    }
                    case "jmp":
                        if (instruction.DirectTarget is ulong jumpTarget && blockStarts.Contains(jumpTarget))
                            Emit($"goto L_{jumpTarget:X};");
                        else if (instruction.DirectTarget is ulong tailTarget)
                            Emit($"/* tail jump */ goto 0x{tailTarget:X};");
                        else
                        {
                            unsupported++;
                            Emit($"// unsupported indirect jump: {instruction.Text}");
                        }
                        break;
                    case "ret":
                        if (regs.TryGetValue("rax", out string? retValue) &&
                            (assigned.Contains("rax") || retValue != "rax"))
                        {
                            Emit($"return {retValue};");
                        }
                        else
                        {
                            Emit("return;");
                        }
                        break;
                    case "je":
                    case "jne":
                    case "jz":
                    case "jnz":
                    case "jl":
                    case "jnge":
                    case "jle":
                    case "jng":
                    case "jg":
                    case "jnle":
                    case "jge":
                    case "jnl":
                    case "jb":
                    case "jnae":
                    case "jc":
                    case "jbe":
                    case "jna":
                    case "ja":
                    case "jnbe":
                    case "jae":
                    case "jnb":
                    case "jnc":
                    {
                        string? condition = ConditionFor(mnemonic);
                        if (condition is null)
                        {
                            unsupported++;
                            Emit($"// unsupported branch without compare: {instruction.Text}");
                        }
                        else if (instruction.DirectTarget is ulong branchTarget && blockStarts.Contains(branchTarget))
                        {
                            Emit($"if ({condition}) goto L_{branchTarget:X};");
                        }
                        break;
                    }
                    case "sete":
                    case "setne":
                    case "setl":
                    case "setle":
                    case "setg":
                    case "setge":
                    case "setb":
                    case "setbe":
                    case "seta":
                    case "setae":
                    {
                        if (ops.Count == 1 && ops[0].Kind == X64OperandKind.Register)
                        {
                            string branchMnemonic = "j" + mnemonic[3..];
                            string? condition = ConditionFor(branchMnemonic);
                            WriteRegister(ops[0].Register, condition is null ? "/*setcc*/" : $"({condition})");
                            if (condition is null)
                            {
                                unsupported++;
                                Emit($"// unsupported setcc: {instruction.Text}");
                            }
                        }
                        break;
                    }
                    default:
                        if (mnemonic.StartsWith("cmov", StringComparison.Ordinal))
                        {
                            unsupported++;
                            Emit($"// unsupported conditional move: {instruction.Text}");
                        }
                        else if (mnemonic.StartsWith("mov", StringComparison.Ordinal) ||
                                 mnemonic.StartsWith("add", StringComparison.Ordinal) ||
                                 mnemonic.StartsWith("xor", StringComparison.Ordinal))
                        {
                            unsupported++;
                            Emit($"// unsupported SSE/vector op: {instruction.Text}");
                        }
                        else
                        {
                            unsupported++;
                            Emit($"// unsupported: {instruction.Text}");
                        }
                        break;
                }
            }
        }

        Emit("}");
        return new NativeLiftResult(string.Join("\n", lines), unsupported, calls, callNames);
    }

    private static string CanonicalRegister(string name)
    {
        return name switch
        {
            "al" or "ah" or "ax" or "eax" or "rax" => "rax",
            "bl" or "bh" or "bx" or "ebx" or "rbx" => "rbx",
            "cl" or "ch" or "cx" or "ecx" or "rcx" => "rcx",
            "dl" or "dh" or "dx" or "edx" or "rdx" => "rdx",
            "sil" or "si" or "esi" or "rsi" => "rsi",
            "dil" or "di" or "edi" or "rdi" => "rdi",
            "bpl" or "bp" or "ebp" or "rbp" => "rbp",
            "spl" or "sp" or "esp" or "rsp" => "rsp",
            _ => name,
        };
    }

    private static string EscapeString(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string SafeFunctionName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return "sub";
        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
            builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        if (builder.Length == 0 || !(char.IsLetter(builder[0]) || builder[0] == '_'))
            builder.Insert(0, '_');
        return builder.ToString();
    }
}
