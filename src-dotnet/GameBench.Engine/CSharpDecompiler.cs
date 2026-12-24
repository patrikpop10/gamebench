using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Metadata;
using System.Text;

namespace GameBench.Engine;

/// <summary>
/// Subset C#-like decompiler: lifts IL into symbolic stack expressions and emits statements.
/// Branch/loop control flow is emitted as labels + goto (valid C-like pseudocode); methods with
/// only straight-line/expression IL (getters, setters, arithmetic, field access, calls) come out
/// as plain assignment/return statements. Unsupported opcodes are annotated and counted.
/// </summary>
internal static class CSharpDecompiler
{
    public static (string Source, bool FullySupported, int Unsupported) Decompile(
        ManagedAssembly assembly,
        MethodDefinitionHandle methodHandle,
        ManagedMethodInfo info,
        List<IlInstruction> instructions,
        IReadOnlyList<string> localTypes,
        int localCount)
    {
        string declaringType = assembly.GetTypeName(assembly.Metadata.GetMethodDefinition(methodHandle).GetDeclaringType());
        string simpleType = declaringType.Contains('.')
            ? declaringType[(declaringType.LastIndexOf('.') + 1)..]
            : declaringType;
        string methodName = info.IsConstructor ? (info.Name == ".cctor" ? "static " + simpleType : simpleType) : info.Name;

        var targetOffsets = new HashSet<int>();
        foreach (IlInstruction instruction in instructions)
        {
            if (instruction.TargetOffset is int target)
                targetOffsets.Add(target);
            foreach (int switchTarget in instruction.Targets)
                targetOffsets.Add(switchTarget);
        }

        var lines = new List<string>();
        var stack = new List<string>();
        var emittedLabels = new HashSet<int>();
        int unsupported = 0;

        string ArgName(int index)
        {
            if (!info.IsStatic && index == 0)
                return "this";
            int paramIndex = index - (info.IsStatic ? 0 : 1);
            return paramIndex >= 0 && paramIndex < info.ParameterNames.Count
                ? info.ParameterNames[paramIndex]
                : $"arg{index}";
        }

        string LocalName(int index) => $"v{index}";

        string Pop()
        {
            if (stack.Count == 0)
            {
                unsupported++;
                return "/*?*/";
            }
            string value = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return value;
        }

        void Emit(string statement) => lines.Add("    " + statement);

        string FormatMethodCall(ManagedAssembly.ResolvedMethod? method, int token)
        {
            if (method is null)
            {
                unsupported++;
                return $"call_0x{token:X8}";
            }

            var args = new string[method.ParameterTypes.Length];
            for (int i = args.Length - 1; i >= 0; i--)
                args[i] = Pop();
            string? receiver = method.IsInstance ? Pop() : null;
            string argText = string.Join(", ", args);

            if (method.Name == ".ctor")
            {
                if (receiver == "this")
                    return $"this({argText})";
                if (receiver == "base")
                    return $"base({argText})";
                if (receiver is not null)
                    return $"{receiver}.{method.DeclaringType[(method.DeclaringType.LastIndexOf('.') + 1)..]}({argText})";
                return $"{method.DeclaringType}({argText})";
            }

            return receiver is null
                ? $"{method.DeclaringType}.{method.Name}({argText})"
                : $"{receiver}.{method.Name}({argText})";
        }

        foreach (IlInstruction instruction in instructions)
        {
            if (targetOffsets.Contains(instruction.Offset) && emittedLabels.Add(instruction.Offset))
            {
                if (stack.Count > 0)
                {
                    lines.Add($"    // [decompiler: stack values across label IL_{instruction.Offset:X4} not modeled]");
                    stack.Clear();
                    unsupported++;
                }
                lines.Add($"IL_{instruction.Offset:X4}:");
            }

            string op = instruction.OpCode;
            switch (op)
            {
                case "nop":
                case "break":
                case "constrained.":
                case "readonly.":
                case "tail.":
                case "volatile.":
                case "unaligned.":
                case "no.":
                    break;

                case "ldarg.0":
                case "ldarg.1":
                case "ldarg.2":
                case "ldarg.3":
                    stack.Add(ArgName(op[^1] - '0'));
                    break;
                case "ldarg.s":
                case "ldarg":
                    stack.Add(ArgName((int)instruction.IntValue));
                    break;
                case "ldarga.s":
                case "ldarga":
                    stack.Add("&" + ArgName((int)instruction.IntValue));
                    break;
                case "starg.s":
                case "starg":
                {
                    string name = ArgName((int)instruction.IntValue);
                    Emit($"{name} = {Pop()};");
                    break;
                }

                case "ldloc.0":
                case "ldloc.1":
                case "ldloc.2":
                case "ldloc.3":
                    stack.Add(LocalName(op[^1] - '0'));
                    break;
                case "ldloc.s":
                case "ldloc":
                    stack.Add(LocalName((int)instruction.IntValue));
                    break;
                case "ldloca.s":
                case "ldloca":
                    stack.Add("&" + LocalName((int)instruction.IntValue));
                    break;
                case "stloc.0":
                case "stloc.1":
                case "stloc.2":
                case "stloc.3":
                case "stloc.s":
                case "stloc":
                {
                    int index = ManagedAssembly.ExtractVariableIndex(instruction);
                    Emit($"{LocalName(index)} = {Pop()};");
                    break;
                }

                case "ldnull":
                    stack.Add("null");
                    break;
                case "ldc.i4.m1":
                    stack.Add("-1");
                    break;
                case "ldc.i4.0":
                case "ldc.i4.1":
                case "ldc.i4.2":
                case "ldc.i4.3":
                case "ldc.i4.4":
                case "ldc.i4.5":
                case "ldc.i4.6":
                case "ldc.i4.7":
                case "ldc.i4.8":
                    stack.Add((op[^1] - '0').ToString(CultureInfo.InvariantCulture));
                    break;
                case "ldc.i4.s":
                case "ldc.i4":
                    stack.Add(((int)instruction.IntValue).ToString(CultureInfo.InvariantCulture));
                    break;
                case "ldc.i8":
                    stack.Add(instruction.IntValue.ToString(CultureInfo.InvariantCulture) + "L");
                    break;
                case "ldc.r4":
                    stack.Add(instruction.FloatValue.ToString("R", CultureInfo.InvariantCulture) + "f");
                    break;
                case "ldc.r8":
                    stack.Add(instruction.FloatValue.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case "ldstr":
                    stack.Add(instruction.Operand);
                    break;

                case "dup":
                    if (stack.Count > 0)
                        stack.Add(stack[^1]);
                    else
                        unsupported++;
                    break;
                case "pop":
                {
                    string value = Pop();
                    Emit($"_ = {value};");
                    break;
                }

                case "ldsfld":
                {
                    ManagedAssembly.ResolvedField? field = assembly.ResolveFieldToken(instruction.Token);
                    stack.Add(field is null
                        ? $"field_0x{instruction.Token:X8}"
                        : $"{field.DeclaringType}.{field.Name}");
                    break;
                }
                case "ldsflda":
                {
                    ManagedAssembly.ResolvedField? field = assembly.ResolveFieldToken(instruction.Token);
                    stack.Add("&" + (field is null
                        ? $"field_0x{instruction.Token:X8}"
                        : $"{field.DeclaringType}.{field.Name}"));
                    break;
                }
                case "stsfld":
                {
                    ManagedAssembly.ResolvedField? field = assembly.ResolveFieldToken(instruction.Token);
                    string target = field is null
                        ? $"field_0x{instruction.Token:X8}"
                        : $"{field.DeclaringType}.{field.Name}";
                    Emit($"{target} = {Pop()};");
                    break;
                }
                case "ldfld":
                {
                    string obj = Pop();
                    ManagedAssembly.ResolvedField? field = assembly.ResolveFieldToken(instruction.Token);
                    stack.Add($"{obj}.{field?.Name ?? $"field_0x{instruction.Token:X8}"}");
                    break;
                }
                case "ldflda":
                {
                    string obj = Pop();
                    ManagedAssembly.ResolvedField? field = assembly.ResolveFieldToken(instruction.Token);
                    stack.Add($"&{obj}.{field?.Name ?? $"field_0x{instruction.Token:X8}"}");
                    break;
                }
                case "stfld":
                {
                    string value = Pop();
                    string obj = Pop();
                    ManagedAssembly.ResolvedField? field = assembly.ResolveFieldToken(instruction.Token);
                    Emit($"{obj}.{field?.Name ?? $"field_0x{instruction.Token:X8}"} = {value};");
                    break;
                }

                case "call":
                case "callvirt":
                {
                    ManagedAssembly.ResolvedMethod? method = assembly.ResolveMethodToken(instruction.Token);
                    string call = FormatMethodCall(method, instruction.Token);
                    if (method is not null && (method.ReturnType == "void" || method.Name == ".ctor"))
                        Emit(call + ";");
                    else
                        stack.Add(call);
                    break;
                }
                case "newobj":
                {
                    ManagedAssembly.ResolvedMethod? method = assembly.ResolveMethodToken(instruction.Token);
                    if (method is null)
                    {
                        unsupported++;
                        stack.Add($"new_0x{instruction.Token:X8}()");
                        break;
                    }

                    var args = new string[method.ParameterTypes.Length];
                    for (int i = args.Length - 1; i >= 0; i--)
                        args[i] = Pop();
                    stack.Add($"new {method.DeclaringType}({string.Join(", ", args)})");
                    break;
                }
                case "calli":
                    unsupported++;
                    Emit($"// unsupported calli 0x{instruction.Token:X8}");
                    break;

                case "add":
                case "add.ovf":
                case "add.ovf.un":
                case "sub":
                case "sub.ovf":
                case "sub.ovf.un":
                case "mul":
                case "mul.ovf":
                case "mul.ovf.un":
                case "div":
                case "div.un":
                case "rem":
                case "rem.un":
                case "and":
                case "or":
                case "xor":
                case "shl":
                case "shr":
                case "shr.un":
                {
                    string right = Pop();
                    string left = Pop();
                    string symbol = op switch
                    {
                        "sub" or "sub.ovf" or "sub.ovf.un" => "-",
                        "mul" or "mul.ovf" or "mul.ovf.un" => "*",
                        "div" or "div.un" => "/",
                        "rem" or "rem.un" => "%",
                        "and" => "&",
                        "or" => "|",
                        "xor" => "^",
                        "shl" => "<<",
                        "shr" or "shr.un" => ">>",
                        _ => "+",
                    };
                    stack.Add($"({left} {symbol} {right})");
                    break;
                }
                case "neg":
                    stack.Add($"(-{Pop()})");
                    break;
                case "not":
                    stack.Add($"(~{Pop()})");
                    break;
                case "ceq":
                    stack.Add($"({PopEqual()})");
                    break;
                case "cgt":
                case "cgt.un":
                case "clt":
                case "clt.un":
                {
                    string right = Pop();
                    string left = Pop();
                    stack.Add($"({left} {(op.StartsWith("cgt", StringComparison.Ordinal) ? ">" : "<")} {right})");
                    break;
                }

                case "box":
                case "unbox":
                case "unbox.any":
                case "castclass":
                case "isinst":
                {
                    string value = Pop();
                    string typeName = assembly.ResolveTypeToken(instruction.Token);
                    stack.Add(op switch
                    {
                        "box" => $"(object){value}",
                        "isinst" => $"({value} is {typeName})",
                        _ => $"(({typeName}){value})",
                    });
                    break;
                }
                case "ldftn":
                case "ldvirtftn":
                {
                    ManagedAssembly.ResolvedMethod? method = assembly.ResolveMethodToken(instruction.Token);
                    if (op == "ldvirtftn")
                        _ = Pop();
                    stack.Add(method is null
                        ? $"&method_0x{instruction.Token:X8}"
                        : $"&{method.DeclaringType}.{method.Name}");
                    break;
                }

                case "conv.i1":
                case "conv.i2":
                case "conv.i4":
                case "conv.i8":
                case "conv.r4":
                case "conv.r8":
                case "conv.u4":
                case "conv.u8":
                case "conv.r.un":
                case "conv.ovf.i1":
                case "conv.ovf.i1.un":
                case "conv.ovf.i2":
                case "conv.ovf.i2.un":
                case "conv.ovf.i4":
                case "conv.ovf.i4.un":
                case "conv.ovf.i8":
                case "conv.ovf.i8.un":
                case "conv.ovf.u1":
                case "conv.ovf.u1.un":
                case "conv.ovf.u2":
                case "conv.ovf.u2.un":
                case "conv.ovf.u4":
                case "conv.ovf.u4.un":
                case "conv.ovf.u8":
                case "conv.ovf.u8.un":
                {
                    string value = Pop();
                    string cast = op.Contains(".i1", StringComparison.Ordinal) ? "sbyte"
                        : op.Contains(".i2", StringComparison.Ordinal) ? "short"
                        : op.Contains(".i4", StringComparison.Ordinal) ? "int"
                        : op.Contains(".i8", StringComparison.Ordinal) ? "long"
                        : op.Contains(".u1", StringComparison.Ordinal) ? "byte"
                        : op.Contains(".u2", StringComparison.Ordinal) ? "ushort"
                        : op.Contains(".u4", StringComparison.Ordinal) ? "uint"
                        : op.Contains(".u8", StringComparison.Ordinal) ? "ulong"
                        : op.Contains(".r4", StringComparison.Ordinal) ? "float"
                        : "double";
                    stack.Add($"(({cast}){value})");
                    break;
                }

                case "br.s":
                case "br":
                case "leave.s":
                case "leave":
                    if (instruction.TargetOffset is int jumpTarget)
                    {
                        stack.Clear();
                        Emit($"goto IL_{jumpTarget:X4};");
                    }
                    break;

                case "brtrue.s":
                case "brtrue":
                case "brfalse.s":
                case "brfalse":
                {
                    string condition = Pop();
                    if (instruction.TargetOffset is int branchTarget)
                    {
                        bool negate = op.StartsWith("brfalse", StringComparison.Ordinal);
                        Emit($"if ({(negate ? $"!({condition})" : condition)}) goto IL_{branchTarget:X4};");
                    }
                    break;
                }

                case "beq":
                case "beq.s":
                case "bne.un":
                case "bne.un.s":
                case "bge":
                case "bge.s":
                case "bge.un":
                case "bge.un.s":
                case "bgt":
                case "bgt.s":
                case "bgt.un":
                case "bgt.un.s":
                case "ble":
                case "ble.s":
                case "ble.un":
                case "ble.un.s":
                case "blt":
                case "blt.s":
                case "blt.un":
                case "blt.un.s":
                {
                    string right = Pop();
                    string left = Pop();
                    string baseOp = op.EndsWith(".s", StringComparison.Ordinal) ? op[..^2] : op;
                    string symbol = baseOp switch
                    {
                        "beq" => "==",
                        "bne.un" => "!=",
                        "bge" or "bge.un" => ">=",
                        "bgt" or "bgt.un" => ">",
                        "ble" or "ble.un" => "<=",
                        "blt" or "blt.un" => "<",
                        _ => "==",
                    };
                    if (instruction.TargetOffset is int branchTarget)
                        Emit($"if ({left} {symbol} {right}) goto IL_{branchTarget:X4};");
                    break;
                }

                case "switch":
                {
                    string value = Pop();
                    Emit($"switch ({value})");
                    EmitLine("{");
                    for (int i = 0; i < instruction.Targets.Length; i++)
                        EmitLine($"    case {i}: goto IL_{instruction.Targets[i]:X4};");
                    EmitLine("}");
                    break;
                }

                case "ret":
                {
                    if (stack.Count > 0)
                        Emit($"return {Pop()};");
                    else
                        Emit("return;");
                    stack.Clear();
                    break;
                }
                case "throw":
                    Emit($"throw {Pop()};");
                    stack.Clear();
                    break;
                case "rethrow":
                    Emit("throw;");
                    break;
                case "endfinally":
                    Emit("// endfinally");
                    break;

                default:
                    unsupported++;
                    Emit($"// unsupported IL_{instruction.Offset:X4}: {op} {instruction.Operand}");
                    break;
            }
        }

        foreach (int remainingTarget in targetOffsets.Where(offset => !emittedLabels.Contains(offset)).OrderBy(offset => offset))
            lines.Add($"IL_{remainingTarget:X4}:");

        string header = BuildHeader(info, declaringType.Replace('.', '.').Split('.').Last(), simpleType, methodName, localTypes, localCount);
        var builder = new StringBuilder();
        builder.AppendLine(header);
        builder.AppendLine("{");
        if (localCount > 0)
        {
            var localParts = new List<string>();
            for (int i = 0; i < localCount; i++)
            {
                string type = i < localTypes.Count ? localTypes[i] : "var";
                localParts.Add($"{type} v{i}");
            }
            builder.AppendLine("    // locals: " + string.Join(", ", localParts));
        }
        foreach (string line in lines)
            builder.AppendLine(line);
        if (unsupported > 0)
            builder.AppendLine($"    // {unsupported} unsupported/approximated instruction(s)");
        builder.AppendLine("}");
        return (builder.ToString(), unsupported == 0, unsupported);

        string PopEqual()
        {
            string right = Pop();
            string left = Pop();
            return $"{left} == {right}";
        }

        void EmitLine(string raw) => lines.Add(raw);
    }

    private static string BuildHeader(
        ManagedMethodInfo info,
        string ignored,
        string simpleType,
        string methodName,
        IReadOnlyList<string> localTypes,
        int localCount)
    {
        _ = ignored;
        _ = localTypes;
        _ = localCount;
        string modifiers = info.Accessibility;
        if (info.IsStatic)
            modifiers += " static";
        if (info.IsAbstract)
            modifiers += " abstract";
        if (info.IsVirtual && !info.IsAbstract)
            modifiers += " virtual";

        string parameters = ManagedAssembly.FormatParameters(
            info.ParameterTypes.ToImmutableArray(),
            info.ParameterNames);
        string returnType = info.IsConstructor ? "" : info.ReturnType + " ";
        return $"{modifiers} {returnType}{methodName}({parameters})";
    }
}
