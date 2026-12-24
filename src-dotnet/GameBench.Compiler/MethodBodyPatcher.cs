using GameBench.Engine;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace GameBench.Compiler;

/// <summary>
/// Copies a compiled method body from the temporary Roslyn assembly into the target assembly's
/// matching method (by metadata token), remapping types, fields, methods, locals, parameters,
/// branches and exception handlers, then writes the patched assembly bytes.
/// </summary>
public static class MethodBodyPatcher
{
    public static byte[] Patch(
        byte[] targetAssemblyBytes,
        ManagedAssembly assembly,
        int methodToken,
        byte[] compiledAssemblyBytes)
    {
        ArgumentNullException.ThrowIfNull(targetAssemblyBytes);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(compiledAssemblyBytes);

        int typeToken = assembly.GetDeclaringTypeToken(methodToken);
        ManagedTypeDetail detail = assembly.GetTypeDetail(typeToken);
        ManagedMethodInfo methodInfo = assembly.GetMethodInfoByToken(methodToken);

        using var targetStream = new MemoryStream(targetAssemblyBytes, writable: false);
        using AssemblyDefinition targetAssembly = AssemblyDefinition.ReadAssembly(
            targetStream,
            new ReaderParameters { InMemory = true, ReadSymbols = false });
        ModuleDefinition targetModule = targetAssembly.MainModule;

        TypeDefinition targetType = CSharpMethodCompiler.FindType(targetModule, detail.FullName)
            ?? throw new InvalidOperationException($"Target type '{detail.FullName}' not found in assembly.");
        MethodDefinition targetMethod = targetType.Methods.FirstOrDefault(
                method => method.MetadataToken.ToInt32() == methodToken)
            ?? throw new InvalidOperationException($"Target method token 0x{methodToken:X8} not found in '{detail.FullName}'.");

        using var compiledStream = new MemoryStream(compiledAssemblyBytes, writable: false);
        using AssemblyDefinition compiledAssembly = AssemblyDefinition.ReadAssembly(compiledStream);
        TypeDefinition compiledType = CSharpMethodCompiler.FindType(compiledAssembly.MainModule, detail.FullName)
            ?? throw new InvalidOperationException("Edited source did not define the target type.");
        MethodDefinition compiledMethod = CSharpMethodCompiler.FindCompiledMethod(
                compiledAssembly.MainModule,
                detail.FullName,
                methodInfo,
                isInstance: !methodInfo.IsStatic)
            ?? throw new InvalidOperationException("Edited source did not produce a matching method body.");
        MethodBody? compiledBody = compiledMethod.Body;
        if (compiledBody is null)
            throw new InvalidOperationException("Edited source produced an abstract/extern method without a body.");

        var newBody = new MethodBody(targetMethod)
        {
            InitLocals = compiledBody.InitLocals,
            MaxStackSize = compiledBody.MaxStackSize,
        };

        var variableMap = new Dictionary<VariableDefinition, VariableDefinition>();
        foreach (VariableDefinition variable in compiledBody.Variables)
        {
            var mapped = new VariableDefinition(MapType(variable.VariableType));
            newBody.Variables.Add(mapped);
            variableMap[variable] = mapped;
        }

        ILProcessor processor = newBody.GetILProcessor();
        var instructionMap = new Dictionary<Instruction, Instruction>();
        foreach (Instruction oldInstruction in compiledBody.Instructions)
        {
            Instruction newInstruction = Instruction.Create(OpCodes.Nop);
            newInstruction.OpCode = oldInstruction.OpCode;
            instructionMap[oldInstruction] = newInstruction;
            processor.Append(newInstruction);
        }

        foreach (Instruction oldInstruction in compiledBody.Instructions)
        {
            Instruction newInstruction = instructionMap[oldInstruction];
            newInstruction.Operand = MapOperand(oldInstruction.Operand);
        }

        foreach (ExceptionHandler handler in compiledBody.ExceptionHandlers)
        {
            var mapped = new ExceptionHandler(handler.HandlerType)
            {
                TryStart = MapInstruction(handler.TryStart),
                TryEnd = MapInstruction(handler.TryEnd),
                FilterStart = MapInstruction(handler.FilterStart),
                HandlerStart = MapInstruction(handler.HandlerStart),
                HandlerEnd = MapInstruction(handler.HandlerEnd),
                CatchType = handler.CatchType is null ? null : MapType(handler.CatchType),
            };
            newBody.ExceptionHandlers.Add(mapped);
        }

        targetMethod.Body = newBody;
        try
        {
            targetMethod.DebugInformation.SequencePoints.Clear();
        }
        catch
        {
            // debug info is best-effort; no PDB symbols are loaded
        }

        using var output = new MemoryStream();
        targetAssembly.Write(output);
        return output.ToArray();

        Instruction? MapInstruction(Instruction? instruction) =>
            instruction is null ? null : instructionMap[instruction];

        object? MapOperand(object? operand) => operand switch
        {
            null => null,
            Instruction instruction => instructionMap[instruction],
            Instruction[] instructions => instructions.Select(i => instructionMap[i]).ToArray(),
            VariableDefinition variable => variableMap[variable],
            ParameterDefinition parameter => MapParameter(parameter),
            TypeReference type => MapType(type),
            MethodReference method => MapMethodReference(method),
            FieldReference field => MapFieldReference(field),
            CallSite => throw new NotSupportedException("calli/function-pointer IL is not supported in patched methods."),
            _ => throw new NotSupportedException($"Unsupported IL operand '{operand.GetType().Name}' in patched method."),
        };

        ParameterDefinition MapParameter(ParameterDefinition parameter)
        {
            if (ReferenceEquals(parameter, compiledBody.ThisParameter) ||
                (compiledMethod.HasThis && parameter.Sequence == 0))
            {
                return newBody.ThisParameter ?? throw new InvalidOperationException("Target method has no 'this' parameter.");
            }

            int index = compiledMethod.Parameters.IndexOf(parameter);
            if (index < 0)
                index = parameter.Index - (compiledMethod.HasThis ? 1 : 0);
            if (index < 0 || index >= targetMethod.Parameters.Count)
                throw new InvalidOperationException($"Parameter mapping failed for '{parameter.Name}' in patched method.");
            return targetMethod.Parameters[index];
        }

        TypeReference MapType(TypeReference type)
        {
            switch (type)
            {
                case GenericParameter:
                    throw new NotSupportedException("Generic parameters are not supported in patched methods yet.");
                case ByReferenceType byRef:
                    return new ByReferenceType(MapType(byRef.ElementType));
                case PointerType pointer:
                    return new PointerType(MapType(pointer.ElementType));
                case ArrayType array:
                    return array.IsVector
                        ? new ArrayType(MapType(array.ElementType))
                        : new ArrayType(MapType(array.ElementType), array.Rank);
                case GenericInstanceType genericInstance:
                {
                    var mapped = new GenericInstanceType(MapType(genericInstance.ElementType));
                    foreach (TypeReference argument in genericInstance.GenericArguments)
                        mapped.GenericArguments.Add(MapType(argument));
                    return mapped;
                }
                case OptionalModifierType optional:
                    return new OptionalModifierType(MapType(optional.ModifierType), MapType(optional.ElementType));
                case RequiredModifierType required:
                    return new RequiredModifierType(MapType(required.ModifierType), MapType(required.ElementType));
                case FunctionPointerType:
                    throw new NotSupportedException("Function pointer types are not supported in patched methods yet.");
            }

            if (type.FullName == compiledType.FullName)
                return targetType;

            TypeDefinition? existing = CSharpMethodCompiler.FindType(targetModule, type.FullName);
            if (existing is not null)
                return existing;

            if (type.Scope is AssemblyNameReference reference &&
                reference.Name == compiledAssembly.Name.Name)
            {
                throw new InvalidOperationException(
                    $"Edited source references unmapped generated type '{type.FullName}'.");
            }

            return targetModule.ImportReference(type);
        }

        MethodReference MapMethodReference(MethodReference methodReference)
        {
            if (methodReference is GenericInstanceMethod genericMethod)
            {
                MethodReference element = MapMethodReference(genericMethod.ElementMethod);
                var mappedGeneric = new GenericInstanceMethod(element);
                foreach (TypeReference argument in genericMethod.GenericArguments)
                    mappedGeneric.GenericArguments.Add(MapType(argument));
                return mappedGeneric;
            }

            TypeReference declaringType = MapType(methodReference.DeclaringType);
            bool isStub = methodReference.DeclaringType.FullName == compiledType.FullName;
            TypeDefinition? declaringDefinition = declaringType as TypeDefinition
                ?? CSharpMethodCompiler.FindType(targetModule, declaringType.FullName)
                ?? (declaringType is GenericInstanceType gim
                    ? CSharpMethodCompiler.FindType(targetModule, gim.ElementType.FullName)
                    : null);

            if (isStub || declaringDefinition is not null)
            {
                if (declaringDefinition is null)
                    throw new InvalidOperationException($"Could not map declaring type '{methodReference.DeclaringType.FullName}'.");

                List<MethodDefinition> candidates = declaringDefinition.Methods
                    .Where(m => m.Name == methodReference.Name &&
                                m.Parameters.Count == methodReference.Parameters.Count)
                    .ToList();
                MethodDefinition? match = candidates.FirstOrDefault(
                    m => m.IsStatic == !methodReference.HasThis)
                    ?? candidates.FirstOrDefault(m => !m.IsConstructor);

                if (match is not null && declaringType is TypeDefinition)
                    return match;

                if (isStub)
                {
                    throw new InvalidOperationException(
                        $"Edited method references unknown member '{methodReference.DeclaringType.FullName}.{methodReference.Name}'.");
                }
            }

            if (declaringType is TypeDefinition targetDefinition &&
                methodReference.DeclaringType.FullName != targetDefinition.FullName)
            {
                // Build a mapped reference when the declaring type changed (e.g., generic instance).
                var rebuilt = new MethodReference(methodReference.Name, MapType(methodReference.ReturnType), declaringType)
                {
                    HasThis = methodReference.HasThis,
                    ExplicitThis = methodReference.ExplicitThis,
                    CallingConvention = methodReference.CallingConvention,
                };
                foreach (ParameterDefinition parameter in methodReference.Parameters)
                    rebuilt.Parameters.Add(new ParameterDefinition(MapType(parameter.ParameterType)));
                return targetModule.ImportReference(rebuilt);
            }

            if (isStub)
                throw new InvalidOperationException($"Edited method calls unmapped member '{methodReference.FullName}'.");

            return targetModule.ImportReference(methodReference);
        }

        FieldReference MapFieldReference(FieldReference fieldReference)
        {
            TypeReference declaringType = MapType(fieldReference.DeclaringType);
            bool isStub = fieldReference.DeclaringType.FullName == compiledType.FullName;
            TypeDefinition? definition = declaringType as TypeDefinition
                ?? CSharpMethodCompiler.FindType(targetModule, declaringType.FullName);

            if (definition is not null)
            {
                FieldDefinition? match = definition.Fields.FirstOrDefault(field => field.Name == fieldReference.Name);
                if (match is not null && declaringType is TypeDefinition)
                    return match;
            }

            if (isStub)
                throw new InvalidOperationException(
                    $"Edited method references unknown field '{fieldReference.DeclaringType.FullName}.{fieldReference.Name}'.");

            return targetModule.ImportReference(fieldReference);
        }
    }
}
