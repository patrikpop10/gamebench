namespace GameBench.Engine;

public sealed record ManagedAssemblyInfo(
    string Path,
    string Name,
    string Version,
    string ModuleName,
    int TypeCount,
    int MethodCount,
    int FieldCount,
    int EntryPointToken);

public sealed record ManagedTypeSummary(
    int Token,
    string Namespace,
    string Name,
    string FullName,
    string Kind,
    string BaseType,
    int MethodCount,
    int FieldCount,
    bool IsNested);

public sealed record ManagedFieldInfo(
    int Token,
    string Name,
    string TypeName,
    string Accessibility,
    bool IsStatic,
    bool IsLiteral);

public sealed record ManagedMethodInfo(
    int Token,
    string Name,
    string Signature,
    string ReturnType,
    string Accessibility,
    bool IsStatic,
    bool IsAbstract,
    bool IsVirtual,
    bool IsConstructor,
    bool IsGeneric,
    int IlSize,
    IReadOnlyList<string> ParameterTypes,
    IReadOnlyList<string> ParameterNames);

public sealed record ManagedTypeDetail(
    int Token,
    string Namespace,
    string Name,
    string FullName,
    string Kind,
    string BaseType,
    IReadOnlyList<ManagedFieldInfo> Fields,
    IReadOnlyList<ManagedMethodInfo> Methods);

public sealed record DecompiledMethod(
    int MethodToken,
    string Signature,
    string Source,
    IReadOnlyList<IlInstruction> Instructions,
    int LocalCount,
    IReadOnlyList<string> LocalTypes,
    bool FullySupported,
    int UnsupportedCount);

public sealed record MethodXref(
    int CallerTypeToken,
    string CallerType,
    int CallerMethodToken,
    string CallerMethod,
    string CallerSignature,
    int IlOffset,
    string OpCode);

public sealed record ManagedMethodSearchHit(
    int TypeToken,
    string TypeFullName,
    int MethodToken,
    string Name,
    string Signature);

public sealed record ManagedSearchResult(
    IReadOnlyList<ManagedTypeSummary> Types,
    IReadOnlyList<ManagedMethodSearchHit> Methods);
