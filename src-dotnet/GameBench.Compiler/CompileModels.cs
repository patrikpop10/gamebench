namespace GameBench.Compiler;

public sealed record CompileDiagnostic(string Severity, string Id, string Message, int Line, int Column);

public sealed record CompilationResult(
    bool Success,
    IReadOnlyList<CompileDiagnostic> Diagnostics,
    byte[]? CompiledAssembly);
