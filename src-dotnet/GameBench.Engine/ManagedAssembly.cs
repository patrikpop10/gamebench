using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Anvil.IO;

namespace GameBench.Engine;

/// <summary>
/// Local managed .NET assembly reader: maps the assembly file with Anvil MemoryMap, reads
/// ECMA-335 metadata/IL via System.Reflection.Metadata (zero package deps), decodes IL with
/// Anvil BinReader (IlDecoder), exposes types/methods/fields, decompiles a subset to C-like
/// pseudocode and finds intra-assembly callers.
/// </summary>
public sealed class ManagedAssembly : IDisposable
{
    private readonly MemoryMap _map;
    private readonly PEReader _pe;
    private readonly MetadataReader _md;
    private readonly Dictionary<TypeDefinitionHandle, string> _typeNames = [];
    private readonly List<ManagedTypeSummary> _types = [];
    private readonly Dictionary<int, ResolvedMethod?> _methodCache = [];
    private bool _disposed;

    public ManagedAssemblyInfo Info { get; }

    internal MetadataReader Metadata => _md;
    internal PEReader PeReader => _pe;

    private ManagedAssembly(string path, MemoryMap map, PEReader pe, MetadataReader md)
    {
        _map = map;
        _pe = pe;
        _md = md;

        if (!md.IsAssembly)
            throw new InvalidDataException("The file contains CLI metadata but is not a managed assembly.");

        AssemblyDefinition assembly = md.GetAssemblyDefinition();
        string name = md.GetString(assembly.Name);
        string version = assembly.Version.ToString();
        string moduleName = md.GetString(md.GetModuleDefinition().Name);
        int entryToken = pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;

        int methodCount = 0;
        int fieldCount = 0;
        foreach (TypeDefinitionHandle handle in md.TypeDefinitions)
        {
            TypeDefinition definition = md.GetTypeDefinition(handle);
            string typeName = md.GetString(definition.Name);
            if (typeName == "<Module>")
                continue;

            string fullName = GetTypeDefFullName(handle);
            string ns = md.GetString(definition.Namespace);
            string baseName = GetTypeName(definition.BaseType);
            string kind = GetTypeKind(definition.Attributes, baseName);
            int methods = definition.GetMethods().Count;
            int fields = definition.GetFields().Count;
            methodCount += methods;
            fieldCount += fields;

            _types.Add(new ManagedTypeSummary(
                TokenOf(handle),
                ns,
                typeName,
                fullName,
                kind,
                baseName,
                methods,
                fields,
                !definition.GetDeclaringType().IsNil));
        }

        _types.Sort(static (left, right) => string.Compare(left.FullName, right.FullName, StringComparison.Ordinal));
        Info = new ManagedAssemblyInfo(path, name, version, moduleName, _types.Count, methodCount, fieldCount, entryToken);
    }

    public static ManagedAssembly Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Assembly path is required.", nameof(path));

        MemoryMap? map = null;
        PEReader? pe = null;
        try
        {
            map = MemoryMap.OpenRead(path);
            long length64 = (long)map.Length;
            if (length64 < 64 || length64 > int.MaxValue)
                throw new InvalidDataException("File is too small or too large to be a managed assembly.");

            int length = (int)length64;
            unsafe
            {
                Span<byte> span = map.AsSpan();
                fixed (byte* pointer = span)
                {
                    pe = new PEReader(pointer, length);
                }
            }

            if (!pe.HasMetadata)
                throw new InvalidDataException("File does not contain CLI metadata (not a managed .NET assembly).");

            MetadataReader md = pe.GetMetadataReader();
            return new ManagedAssembly(Path.GetFullPath(path), map, pe, md);
        }
        catch
        {
            pe?.Dispose();
            map?.Dispose();
            throw;
        }
    }

    public ManagedTypePage GetTypes(string? filter, int offset, int limit)
    {
        ThrowIfDisposed();
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 500);

        IEnumerable<ManagedTypeSummary> query = _types;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            string needle = filter.Trim();
            query = query.Where(type =>
                type.FullName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                type.Namespace.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                type.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        List<ManagedTypeSummary> all = query.ToList();
        List<ManagedTypeSummary> page = all.Skip(offset).Take(limit).ToList();
        return new ManagedTypePage(all.Count, page);
    }

    public ManagedSearchResult Search(string query, int limit = 200)
    {
        ThrowIfDisposed();
        limit = Math.Clamp(limit, 1, 500);
        string needle = (query ?? "").Trim();
        if (needle.Length == 0)
            return new ManagedSearchResult([], []);

        var typeHits = new List<ManagedTypeSummary>();
        var methodHits = new List<ManagedMethodSearchHit>();

        foreach (ManagedTypeSummary summary in _types)
        {
            if (typeHits.Count < limit &&
                (summary.FullName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                 summary.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)))
            {
                typeHits.Add(summary);
            }

            if (methodHits.Count >= limit)
                continue;

            TypeDefinitionHandle typeHandle = TypeDefinitionHandleFromToken(summary.Token);
            TypeDefinition definition = _md.GetTypeDefinition(typeHandle);
            foreach (MethodDefinitionHandle methodHandle in definition.GetMethods())
            {
                if (methodHits.Count >= limit)
                    break;
                MethodDefinition method = _md.GetMethodDefinition(methodHandle);
                string name = _md.GetString(method.Name);
                if (!name.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    continue;

                ManagedMethodInfo info = GetMethodInfo(methodHandle);
                methodHits.Add(new ManagedMethodSearchHit(
                    summary.Token,
                    summary.FullName,
                    info.Token,
                    info.Name,
                    info.Signature));
            }
        }

        return new ManagedSearchResult(typeHits, methodHits);
    }

    public ManagedTypeDetail GetTypeDetail(int typeToken)
    {
        ThrowIfDisposed();
        TypeDefinitionHandle handle = TypeDefinitionHandleFromToken(typeToken);
        TypeDefinition definition;
        try
        {
            definition = _md.GetTypeDefinition(handle);
        }
        catch (Exception)
        {
            throw new InvalidOperationException($"Unknown type token 0x{typeToken:X8}.");
        }

        string fullName = GetTypeDefFullName(handle);
        var fields = new List<ManagedFieldInfo>();
        foreach (FieldDefinitionHandle fieldHandle in definition.GetFields())
            fields.Add(GetFieldInfo(fieldHandle));

        var methods = new List<ManagedMethodInfo>();
        foreach (MethodDefinitionHandle methodHandle in definition.GetMethods())
            methods.Add(GetMethodInfo(methodHandle));

        string baseName = GetTypeName(definition.BaseType);
        return new ManagedTypeDetail(
            TokenOf(handle),
            _md.GetString(definition.Namespace),
            _md.GetString(definition.Name),
            fullName,
            GetTypeKind(definition.Attributes, baseName),
            baseName,
            fields,
            methods);
    }

    public DecompiledMethod DecompileMethod(int methodToken)
    {
        ThrowIfDisposed();
        MethodDefinitionHandle handle = MethodDefinitionHandleFromToken(methodToken);
        MethodDefinition method;
        try
        {
            method = _md.GetMethodDefinition(handle);
        }
        catch (Exception)
        {
            throw new InvalidOperationException($"Unknown method token 0x{methodToken:X8}.");
        }

        ManagedMethodInfo info = GetMethodInfo(handle);
        List<IlInstruction> instructions = DecodeMethodBody(handle);
        ResolveOperands(instructions);
        IReadOnlyList<string> localTypes = GetLocalTypes(handle);

        int maxLocalIndex = -1;
        foreach (IlInstruction instruction in instructions)
        {
            if (instruction.OpCode.StartsWith("ldloc", StringComparison.Ordinal) ||
                instruction.OpCode.StartsWith("stloc", StringComparison.Ordinal) ||
                instruction.OpCode == "ldloca" || instruction.OpCode == "ldloca.s")
            {
                int index = ExtractVariableIndex(instruction);
                if (index > maxLocalIndex)
                    maxLocalIndex = index;
            }
        }

        int localCount = Math.Max(localTypes.Count, maxLocalIndex + 1);
        (string source, bool fullySupported, int unsupported) = CSharpDecompiler.Decompile(this, handle, info, instructions, localTypes, localCount);
        return new DecompiledMethod(info.Token, info.Signature, source, instructions, localCount, localTypes, fullySupported, unsupported);
    }

    public IReadOnlyList<MethodXref> FindXrefs(int targetToken)
    {
        ThrowIfDisposed();
        var refs = new List<MethodXref>();
        foreach (TypeDefinitionHandle typeHandle in _md.TypeDefinitions)
        {
            TypeDefinition type = _md.GetTypeDefinition(typeHandle);
            string typeName = _md.GetString(type.Name);
            if (typeName == "<Module>")
                continue;

            string typeFullName = GetTypeDefFullName(typeHandle);
            int typeToken = TokenOf(typeHandle);

            foreach (MethodDefinitionHandle methodHandle in type.GetMethods())
            {
                List<IlInstruction> instructions = DecodeMethodBody(methodHandle);
                if (instructions.Count == 0)
                    continue;

                bool matched = false;
                int firstOffset = 0;
                string firstOpCode = "";
                foreach (IlInstruction instruction in instructions)
                {
                    if (instruction.Token == targetToken)
                    {
                        matched = true;
                        firstOffset = instruction.Offset;
                        firstOpCode = instruction.OpCode;
                        break;
                    }
                }

                if (!matched)
                    continue;

                MethodDefinition method = _md.GetMethodDefinition(methodHandle);
                ManagedMethodInfo info = GetMethodInfo(methodHandle);
                refs.Add(new MethodXref(
                    typeToken,
                    typeFullName,
                    info.Token,
                    info.Name,
                    info.Signature,
                    firstOffset,
                    firstOpCode));
            }
        }

        refs.Sort(static (left, right) =>
        {
            int byType = string.Compare(left.CallerType, right.CallerType, StringComparison.Ordinal);
            return byType != 0 ? byType : left.CallerMethodToken.CompareTo(right.CallerMethodToken);
        });
        return refs;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _pe.Dispose();
        _map.Dispose();
    }

    internal ManagedMethodInfo GetMethodInfo(MethodDefinitionHandle handle)
    {
        MethodDefinition method = _md.GetMethodDefinition(handle);
        string name = _md.GetString(method.Name);
        MethodSignature<string> signature = default;
        bool signatureOk = true;
        try
        {
            signature = method.DecodeSignature(TypeNameProvider.Instance, null);
        }
        catch
        {
            signatureOk = false;
        }

        string returnType = signatureOk ? signature.ReturnType : "?";
        ImmutableArray<string> parameterTypes = !signatureOk || signature.ParameterTypes.IsDefault
            ? ImmutableArray<string>.Empty
            : signature.ParameterTypes;

        var parameterNames = new string[parameterTypes.Length];
        var namesBySequence = new Dictionary<int, string>();
        foreach (ParameterHandle parameterHandle in method.GetParameters())
        {
            Parameter parameter = _md.GetParameter(parameterHandle);
            if (parameter.SequenceNumber > 0)
                namesBySequence[parameter.SequenceNumber] = _md.GetString(parameter.Name);
        }
        for (int i = 0; i < parameterNames.Length; i++)
            parameterNames[i] = namesBySequence.TryGetValue(i + 1, out string? paramName) && !string.IsNullOrEmpty(paramName)
                ? paramName
                : $"arg{i}";

        string signatureText = $"{returnType} {name}({FormatParameters(parameterTypes, parameterNames)})";
        MethodAttributes attributes = method.Attributes;
        bool isStatic = (attributes & MethodAttributes.Static) != 0;
        bool isAbstract = (attributes & MethodAttributes.Abstract) != 0;
        bool isVirtual = (attributes & MethodAttributes.Virtual) != 0;
        bool isCtor = name is ".ctor" or ".cctor";
        bool isGeneric = method.GetGenericParameters().Count > 0;

        int ilSize = 0;
        if (method.RelativeVirtualAddress > 0)
        {
            try
            {
                MethodBodyBlock? body = _pe.GetMethodBody(method.RelativeVirtualAddress);
                if (body is not null)
                    ilSize = body.GetILBytes()?.Length ?? 0;
            }
            catch
            {
                // malformed method body -> 0
            }
        }

        return new ManagedMethodInfo(
            TokenOf(handle),
            name,
            signatureText,
            returnType,
            AccessibilityOf(attributes),
            isStatic,
            isAbstract,
            isVirtual,
            isCtor,
            isGeneric,
            ilSize,
            parameterTypes.ToList(),
            parameterNames);
    }

    public int GetDeclaringTypeToken(int methodToken)
    {
        ThrowIfDisposed();
        MethodDefinitionHandle handle = MethodDefinitionHandleFromToken(methodToken);
        MethodDefinition method;
        try
        {
            method = _md.GetMethodDefinition(handle);
        }
        catch (Exception)
        {
            throw new InvalidOperationException($"Unknown method token 0x{methodToken:X8}.");
        }
        return TokenOf(method.GetDeclaringType());
    }

    public ManagedMethodInfo GetMethodInfoByToken(int methodToken)
    {
        ThrowIfDisposed();
        MethodDefinitionHandle handle = MethodDefinitionHandleFromToken(methodToken);
        try
        {
            _ = _md.GetMethodDefinition(handle);
        }
        catch (Exception)
        {
            throw new InvalidOperationException($"Unknown method token 0x{methodToken:X8}.");
        }
        return GetMethodInfo(handle);
    }

    public ManagedFieldInfo GetFieldInfo(FieldDefinitionHandle handle)
    {
        FieldDefinition field = _md.GetFieldDefinition(handle);
        string name = _md.GetString(field.Name);
        string typeName;
        try
        {
            typeName = field.DecodeSignature(TypeNameProvider.Instance, null);
        }
        catch
        {
            typeName = "?";
        }

        FieldAttributes attributes = field.Attributes;
        return new ManagedFieldInfo(
            TokenOf(handle),
            name,
            typeName,
            AccessibilityOf(attributes),
            (attributes & FieldAttributes.Static) != 0,
            (attributes & FieldAttributes.Literal) != 0);
    }

    internal ResolvedMethod? ResolveMethodToken(int token)
    {
        if (_methodCache.TryGetValue(token, out ResolvedMethod? cached))
            return cached;

        ResolvedMethod? resolved = null;
        try
        {
            int table = (token >> 24) & 0xFF;
            int row = token & 0x00FFFFFF;
            switch (table)
            {
                case 0x06: // MethodDef
                {
                    MethodDefinitionHandle handle = MetadataTokens.MethodDefinitionHandle(row);
                    MethodDefinition method = _md.GetMethodDefinition(handle);
                    MethodSignature<string> signature = default;
                    bool ok = true;
                    try
                    {
                        signature = method.DecodeSignature(TypeNameProvider.Instance, null);
                    }
                    catch
                    {
                        ok = false;
                    }
                    resolved = new ResolvedMethod(
                        GetTypeDefFullName(method.GetDeclaringType()),
                        _md.GetString(method.Name),
                        ok && signature.Header.IsInstance,
                        ok ? signature.ReturnType : "?",
                        ok && !signature.ParameterTypes.IsDefault ? signature.ParameterTypes : ImmutableArray<string>.Empty);
                    break;
                }
                case 0x0A: // MemberRef
                {
                    MemberReference reference = _md.GetMemberReference(MetadataTokens.MemberReferenceHandle(row));
                    string? declType = GetMemberRefParentName(reference.Parent);
                    string name = _md.GetString(reference.Name);
                    if (!IsMethodMemberRef(reference))
                    {
                        resolved = null;
                        break;
                    }

                    MethodSignature<string> signature = default;
                    bool ok = true;
                    try
                    {
                        signature = reference.DecodeMethodSignature(TypeNameProvider.Instance, null);
                    }
                    catch
                    {
                        ok = false;
                    }
                    resolved = new ResolvedMethod(
                        declType ?? "?",
                        name,
                        ok && signature.Header.IsInstance,
                        ok ? signature.ReturnType : "?",
                        ok && !signature.ParameterTypes.IsDefault ? signature.ParameterTypes : ImmutableArray<string>.Empty);
                    break;
                }
                case 0x2B: // MethodSpec
                {
                    MethodSpecification spec = _md.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row));
                    int underlying = HandleToken(spec.Method);
                    resolved = ResolveMethodToken(underlying);
                    break;
                }
            }
        }
        catch
        {
            resolved = null;
        }

        _methodCache[token] = resolved;
        return resolved;
    }

    internal ResolvedField? ResolveFieldToken(int token)
    {
        try
        {
            int table = (token >> 24) & 0xFF;
            int row = token & 0x00FFFFFF;
            switch (table)
            {
                case 0x04: // FieldDef
                {
                    FieldDefinitionHandle handle = MetadataTokens.FieldDefinitionHandle(row);
                    FieldDefinition field = _md.GetFieldDefinition(handle);
                    string typeName;
                    try
                    {
                        typeName = field.DecodeSignature(TypeNameProvider.Instance, null);
                    }
                    catch
                    {
                        typeName = "?";
                    }
                    return new ResolvedField(
                        GetTypeDefFullName(field.GetDeclaringType()),
                        _md.GetString(field.Name),
                        typeName,
                        (field.Attributes & FieldAttributes.Static) != 0);
                }
                case 0x0A: // MemberRef
                {
                    MemberReference reference = _md.GetMemberReference(MetadataTokens.MemberReferenceHandle(row));
                    string? declType = GetMemberRefParentName(reference.Parent);
                    string name = _md.GetString(reference.Name);
                    if (IsMethodMemberRef(reference))
                        return null;
                    string typeName;
                    try
                    {
                        typeName = reference.DecodeFieldSignature(TypeNameProvider.Instance, null);
                    }
                    catch
                    {
                        typeName = "?";
                    }
                    return new ResolvedField(declType, name, typeName, null);
                }
            }
        }
        catch
        {
            // fall through
        }

        return null;
    }

    internal string ResolveTypeToken(int token)
    {
        try
        {
            if ((token >> 24) == 0x70)
                return QuoteString(GetUserString(token));
            EntityHandle handle = MetadataTokens.EntityHandle(token);
            string name = GetTypeName(handle);
            return string.IsNullOrEmpty(name) ? $"token:0x{token:X8}" : name;
        }
        catch
        {
            return $"token:0x{token:X8}";
        }
    }

    internal string GetUserString(int token)
    {
        int offset = token & 0x00FFFFFF;
        try
        {
            return _md.GetUserString(MetadataTokens.UserStringHandle(offset));
        }
        catch
        {
            return $"0x{token:X8}";
        }
    }

    internal IReadOnlyList<string> GetLocalTypes(MethodDefinitionHandle handle)
    {
        try
        {
            MethodDefinition method = _md.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress <= 0)
                return [];
            MethodBodyBlock? body = _pe.GetMethodBody(method.RelativeVirtualAddress);
            if (body is null || body.LocalSignature.IsNil)
                return [];
            StandaloneSignature sig = _md.GetStandaloneSignature(body.LocalSignature);
            return sig.DecodeLocalSignature(TypeNameProvider.Instance, null).ToList();
        }
        catch
        {
            return [];
        }
    }

    internal List<IlInstruction> DecodeMethodBody(MethodDefinitionHandle handle)
    {
        try
        {
            MethodDefinition method = _md.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress <= 0)
                return [];
            MethodBodyBlock? body = _pe.GetMethodBody(method.RelativeVirtualAddress);
            if (body is null)
                return [];
            byte[]? bytes = body.GetILBytes();
            if (bytes is null || bytes.Length == 0)
                return [];
            return IlDecoder.Decode(bytes);
        }
        catch
        {
            return [];
        }
    }

    private void ResolveOperands(List<IlInstruction> instructions)
    {
        foreach (IlInstruction instruction in instructions)
        {
            switch (instruction.OperandType)
            {
                case IlOperandType.InlineString:
                    instruction.Operand = QuoteString(GetUserString(instruction.Token));
                    instruction.Resolved = instruction.Operand;
                    break;
                case IlOperandType.InlineMethod:
                {
                    ResolvedMethod? method = ResolveMethodToken(instruction.Token);
                    instruction.Operand = method is null
                        ? $"method 0x{instruction.Token:X8}"
                        : $"{method.DeclaringType}::{method.Name}";
                    instruction.Resolved = instruction.Operand;
                    break;
                }
                case IlOperandType.InlineField:
                {
                    ResolvedField? field = ResolveFieldToken(instruction.Token);
                    instruction.Operand = field is null
                        ? $"field 0x{instruction.Token:X8}"
                        : $"{field.DeclaringType}::{field.Name}";
                    instruction.Resolved = instruction.Operand;
                    break;
                }
                case IlOperandType.InlineType:
                    instruction.Operand = ResolveTypeToken(instruction.Token);
                    instruction.Resolved = instruction.Operand;
                    break;
                case IlOperandType.InlineTok:
                {
                    int table = (instruction.Token >> 24) & 0xFF;
                    instruction.Operand = table switch
                    {
                        0x01 or 0x02 or 0x1B => ResolveTypeToken(instruction.Token),
                        0x06 or 0x0A or 0x2B => ResolveMethodToken(instruction.Token) is ResolvedMethod m
                            ? $"{m.DeclaringType}::{m.Name}"
                            : $"0x{instruction.Token:X8}",
                        0x04 => ResolveFieldToken(instruction.Token) is ResolvedField f
                            ? $"{f.DeclaringType}::{f.Name}"
                            : $"0x{instruction.Token:X8}",
                        _ => $"0x{instruction.Token:X8}",
                    };
                    instruction.Resolved = instruction.Operand;
                    break;
                }
                case IlOperandType.InlineSig:
                    instruction.Operand = $"sig 0x{instruction.Token:X8}";
                    instruction.Resolved = instruction.Operand;
                    break;
            }
        }
    }

    internal static string QuoteString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\0': builder.Append("\\0"); break;
                default:
                    if (char.IsControl(c))
                        builder.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        builder.Append(c);
                    break;
            }
        }
        builder.Append('"');
        return builder.ToString();
    }

    internal string GetTypeName(EntityHandle handle)
    {
        if (handle.IsNil)
            return "";
        try
        {
            return handle.Kind switch
            {
                HandleKind.TypeDefinition => GetTypeDefFullName((TypeDefinitionHandle)handle),
                HandleKind.TypeReference => TypeNameProvider.Instance.GetTypeFromReference(
                    _md, (TypeReferenceHandle)handle, 0),
                HandleKind.TypeSpecification => TypeNameProvider.Instance.GetTypeFromSpecification(
                    _md, null, (TypeSpecificationHandle)handle, 0),
                HandleKind.AssemblyReference => _md.GetString(
                    _md.GetAssemblyReference((AssemblyReferenceHandle)handle).Name),
                _ => "",
            };
        }
        catch
        {
            return "";
        }
    }

    internal string GetTypeDefFullName(TypeDefinitionHandle handle)
    {
        if (_typeNames.TryGetValue(handle, out string? existing))
            return existing;
        if (handle.IsNil)
            return "";

        TypeDefinition definition = _md.GetTypeDefinition(handle);
        string name = _md.GetString(definition.Name);
        TypeDefinitionHandle declaring = definition.GetDeclaringType();
        string fullName;
        if (!declaring.IsNil)
        {
            string outer = GetTypeDefFullName(declaring);
            fullName = outer + "." + name;
        }
        else
        {
            string ns = _md.GetString(definition.Namespace);
            fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }
        _typeNames[handle] = fullName;
        return fullName;
    }

    private string? GetMemberRefParentName(EntityHandle parent)
    {
        if (parent.IsNil)
            return null;
        return parent.Kind switch
        {
            HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification =>
                GetTypeName(parent),
            HandleKind.MethodDefinition => GetTypeDefFullName(
                _md.GetMethodDefinition((MethodDefinitionHandle)parent).GetDeclaringType()),
            HandleKind.ModuleReference => _md.GetString(
                _md.GetModuleReference((ModuleReferenceHandle)parent).Name),
            _ => null,
        };
    }

    private bool IsMethodMemberRef(MemberReference reference)
    {
        // Signature blob first byte is the calling convention; high nibble 0x2/0x3/etc means method,
        // 0x06 means field. DecodeMethodSignature throws for fields, so use the blob header byte.
        BlobReader reader = _md.GetBlobReader(reference.Signature);
        return reader.RemainingBytes > 0 && (reader.ReadByte() & 0x06) == 0;
    }

    internal static string FormatParameters(ImmutableArray<string> types, IReadOnlyList<string> names)
    {
        var parts = new List<string>(types.Length);
        for (int i = 0; i < types.Length; i++)
        {
            string name = i < names.Count ? names[i] : $"arg{i}";
            parts.Add($"{types[i]} {name}");
        }
        return string.Join(", ", parts);
    }

    internal static string AccessibilityOf(MethodAttributes attributes) => (attributes & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Public => "public",
        MethodAttributes.Private => "private",
        MethodAttributes.Family => "protected",
        MethodAttributes.Assembly => "internal",
        MethodAttributes.FamORAssem => "protected internal",
        MethodAttributes.FamANDAssem => "private protected",
        MethodAttributes.PrivateScope => "private",
        _ => "internal",
    };

    internal static string AccessibilityOf(FieldAttributes attributes) => (attributes & FieldAttributes.FieldAccessMask) switch
    {
        FieldAttributes.Public => "public",
        FieldAttributes.Private => "private",
        FieldAttributes.Family => "protected",
        FieldAttributes.Assembly => "internal",
        FieldAttributes.FamORAssem => "protected internal",
        FieldAttributes.FamANDAssem => "private protected",
        FieldAttributes.PrivateScope => "private",
        _ => "internal",
    };

    private static string GetTypeKind(TypeAttributes attributes, string baseTypeName)
    {
        if ((attributes & TypeAttributes.Interface) != 0)
            return "interface";
        if (baseTypeName == "System.Enum")
            return "enum";
        if (baseTypeName == "System.ValueType")
            return "struct";
        if (baseTypeName is "System.MulticastDelegate" or "System.Delegate")
            return "delegate";
        return "class";
    }

    private static int TokenOf(EntityHandle handle) => MetadataTokens.GetToken(handle);

    private static TypeDefinitionHandle TypeDefinitionHandleFromToken(int token)
    {
        if ((token >> 24) != 0x02)
            throw new InvalidOperationException($"Token 0x{token:X8} is not a type definition token.");
        return MetadataTokens.TypeDefinitionHandle(token & 0x00FFFFFF);
    }

    private static MethodDefinitionHandle MethodDefinitionHandleFromToken(int token)
    {
        if ((token >> 24) != 0x06)
            throw new InvalidOperationException($"Token 0x{token:X8} is not a method definition token.");
        return MetadataTokens.MethodDefinitionHandle(token & 0x00FFFFFF);
    }

    private static int HandleToken(EntityHandle handle) => MetadataTokens.GetToken(handle);

    public static int ExtractVariableIndex(IlInstruction instruction)
    {
        if (instruction.OpCode is "ldloc.0" or "stloc.0" or "ldloc.1" or "stloc.1" or
            "ldloc.2" or "stloc.2" or "ldloc.3" or "stloc.3")
        {
            char digit = instruction.OpCode[^1];
            return digit - '0';
        }
        return (int)instruction.IntValue;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    internal sealed record ResolvedMethod(
        string DeclaringType,
        string Name,
        bool IsInstance,
        string ReturnType,
        ImmutableArray<string> ParameterTypes);

    internal sealed record ResolvedField(
        string? DeclaringType,
        string Name,
        string TypeName,
        bool? IsStatic);
}

public sealed record ManagedTypePage(int Total, IReadOnlyList<ManagedTypeSummary> Types);
