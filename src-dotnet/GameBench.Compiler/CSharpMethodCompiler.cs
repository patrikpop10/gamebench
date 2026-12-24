using System.Globalization;
using System.Text;
using GameBench.Engine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Mono.Cecil;

namespace GameBench.Compiler;

/// <summary>
/// Compiles a user-edited C# method body against a generated stub of the target type using Roslyn.
/// Returns diagnostics and the compiled temporary assembly bytes (which MethodBodyPatcher copies
/// into the target assembly's method body with token/type remapping).
/// </summary>
public static class CSharpMethodCompiler
{
    public static CompilationResult Compile(
        ManagedAssembly assembly,
        int methodToken,
        string editedSource,
        IEnumerable<string>? extraReferences = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (string.IsNullOrWhiteSpace(editedSource))
            return Failure("GBPATCH003", "Edited C# source is empty.");

        int typeToken;
        ManagedTypeDetail typeDetail;
        ManagedMethodInfo targetMethod;
        try
        {
            typeToken = assembly.GetDeclaringTypeToken(methodToken);
            typeDetail = assembly.GetTypeDetail(typeToken);
            targetMethod = assembly.GetMethodInfoByToken(methodToken);
        }
        catch (Exception ex)
        {
            return Failure("GBPATCH004", $"Could not read method metadata: {ex.Message}");
        }

        string? unsupported = ValidateEditable(typeDetail, targetMethod);
        if (unsupported is not null)
            return Failure("GBPATCH002", unsupported);

        string typeFullName = typeDetail.FullName;
        bool isInstance = !targetMethod.IsStatic;
        string simpleTypeName = typeDetail.Name;
        GenerateStubSource(typeDetail, targetMethod, editedSource, out string source, out int userStartLine);

        List<string> referencePaths = CollectReferencePaths(assembly.Info.Path, extraReferences);
        if (referencePaths.Count == 0)
            return Failure("GBPATCH005", "No assembly references available for compilation.");

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, parseOptions, path: "GameBenchPatch.cs");
        var references = new List<MetadataReference>(referencePaths.Count);
        foreach (string path in referencePaths)
        {
            try
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
            catch
            {
                // skip unreadable/non-assembly reference candidates
            }
        }

        if (references.Count == 0)
            return Failure("GBPATCH005", "No valid metadata references could be loaded.");

        var compilation = CSharpCompilation.Create(
            "GameBenchPatch_" + Guid.NewGuid().ToString("N")[..8],
            [tree],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Disable,
                concurrentBuild: true,
                deterministic: true));

        var diagnostics = new List<CompileDiagnostic>();
        bool hasErrors = false;
        foreach (Diagnostic diagnostic in compilation.GetDiagnostics())
        {
            if (diagnostic.Severity == DiagnosticSeverity.Hidden)
                continue;
            CompileDiagnostic mapped = MapDiagnostic(diagnostic, userStartLine);
            diagnostics.Add(mapped);
            if (diagnostic.Severity == DiagnosticSeverity.Error)
                hasErrors = true;
            if (diagnostics.Count >= 100)
                break;
        }

        if (hasErrors)
            return new CompilationResult(false, diagnostics.OrderBy(d => d.Line).ToList(), null);

        using var stream = new MemoryStream();
        EmitResult emit = compilation.Emit(stream);
        if (!emit.Success)
        {
            foreach (Diagnostic diagnostic in emit.Diagnostics)
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                    continue;
                diagnostics.Add(MapDiagnostic(diagnostic, userStartLine));
            }
            return new CompilationResult(false, diagnostics, null);
        }

        byte[] bytes = stream.ToArray();

        // Validate that the edited source really defines the target method with the same name/signature shape.
        try
        {
            using var compiledStream = new MemoryStream(bytes);
            using AssemblyDefinition compiledAssembly = AssemblyDefinition.ReadAssembly(compiledStream);
            MethodDefinition? compiledMethod = FindCompiledMethod(
                compiledAssembly.MainModule,
                typeFullName,
                targetMethod,
                isInstance);
            if (compiledMethod is null)
            {
                diagnostics.Add(new CompileDiagnostic(
                    "Error",
                    "GBPATCH001",
                    $"Edited source must define method '{targetMethod.Name}' with {targetMethod.ParameterTypes.Count} parameter(s) " +
                    $"and match the original static/instance shape (in type '{typeFullName}').",
                    1,
                    1));
                return new CompilationResult(false, diagnostics, null);
            }
        }
        catch (Exception ex)
        {
            diagnostics.Add(new CompileDiagnostic("Error", "GBPATCH006", $"Compiled assembly could not be inspected: {ex.Message}", 0, 0));
            return new CompilationResult(false, diagnostics, null);
        }

        return new CompilationResult(
            true,
            diagnostics.OrderBy(d => d.Line).ToList(),
            bytes);
    }

    internal static MethodDefinition? FindCompiledMethod(
        ModuleDefinition module,
        string typeFullName,
        ManagedMethodInfo targetMethod,
        bool isInstance)
    {
        TypeDefinition? type = FindType(module, typeFullName);
        if (type is null)
            return null;

        foreach (MethodDefinition method in type.Methods)
        {
            if (method.Name != targetMethod.Name)
                continue;
            if (method.Parameters.Count != targetMethod.ParameterTypes.Count)
                continue;
            if (method.IsStatic == isInstance)
                continue;
            if (method.IsConstructor != targetMethod.IsConstructor)
                continue;
            return method;
        }

        return null;
    }

    internal static TypeDefinition? FindType(ModuleDefinition module, string fullName)
    {
        foreach (TypeDefinition type in module.Types)
        {
            TypeDefinition? found = FindTypeRecursive(type, fullName);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static TypeDefinition? FindTypeRecursive(TypeDefinition type, string fullName)
    {
        if (type.FullName == fullName || type.FullName.Replace('/', '.') == fullName)
            return type;
        foreach (TypeDefinition nested in type.NestedTypes)
        {
            TypeDefinition? found = FindTypeRecursive(nested, fullName);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static string? ValidateEditable(ManagedTypeDetail typeDetail, ManagedMethodInfo targetMethod)
    {
        if (typeDetail.Kind is not ("class" or "struct"))
            return $"Editing {typeDetail.Kind} types is not supported yet (only class/struct).";
        if (typeDetail.IsNestedForEditing())
            return "Editing nested types is not supported yet.";
        if (typeDetail.Name.Contains('`'))
            return "Editing generic types is not supported yet.";
        if (targetMethod.IsGeneric)
            return "Editing generic methods is not supported yet.";
        if (targetMethod.IsAbstract)
            return "Cannot edit an abstract method (no IL body).";
        if (typeDetail.Methods.Any(m => m.IsGeneric))
            return "Type has generic methods; stub generation does not support generics yet.";
        if (typeDetail.Methods.Any(m => m.IsAbstract) || typeDetail.Kind == "interface")
            return "Editing types with abstract members/interface types is not supported yet.";
        if (targetMethod.ParameterTypes.Any(p => p == "?") || targetMethod.ReturnType == "?")
            return "Method signature contains unsupported/unknown types.";
        return null;
    }

    private static void GenerateStubSource(
        ManagedTypeDetail typeDetail,
        ManagedMethodInfo targetMethod,
        string editedSource,
        out string source,
        out int userStartLine)
    {
        var lines = new List<string>();
        lines.Add("// <auto-generated> GameBench edit stub </auto-generated>");
        lines.Add("#nullable disable");
        lines.Add("using System;");
        lines.Add("using System.Collections.Generic;");
        lines.Add("using System.Linq;");
        lines.Add("using System.Text;");
        lines.Add("using System.Threading.Tasks;");
        lines.Add("");

        string indent = "";
        if (!string.IsNullOrWhiteSpace(typeDetail.Namespace))
        {
            lines.Add($"namespace {typeDetail.Namespace}");
            lines.Add("{");
            indent = "    ";
        }

        string baseClause = "";
        string baseType = typeDetail.BaseType;
        if (typeDetail.Kind == "class" &&
            !string.IsNullOrWhiteSpace(baseType) &&
            baseType is not ("System.Object" or "System.ValueType" or "System.Enum"))
        {
            baseClause = " : " + baseType;
        }

        lines.Add($"{indent}public {typeDetail.Kind} {EscapeIdentifier(typeDetail.Name)}{baseClause}");
        lines.Add($"{indent}{{");
        string memberIndent = indent + "    ";

        foreach (ManagedFieldInfo field in typeDetail.Fields)
        {
            // Compiler-generated names such as "<Property>k__BackingField" are not valid C# identifiers.
            if (!IsValidIdentifier(field.Name))
                continue;
            string modifiers = field.Accessibility;
            if (field.IsLiteral)
                modifiers += " const";
            else if (field.IsStatic)
                modifiers += " static";
            string typeName = field.TypeName == "?" ? "object" : field.TypeName;
            string initializer = field.IsLiteral ? " = default" : "";
            lines.Add($"{memberIndent}{modifiers} {typeName} {EscapeIdentifier(field.Name)}{initializer};");
        }

        foreach (ManagedMethodInfo method in typeDetail.Methods)
        {
            if (method.Token == targetMethod.Token)
                continue;
            if (method.Name is not (".ctor" or ".cctor") && !IsValidIdentifier(method.Name))
                continue;
            if (method.IsConstructor)
            {
                string ctorName = typeDetail.Name;
                if (method.Name == ".cctor")
                {
                    lines.Add($"{memberIndent}static {ctorName}() {{ }}");
                }
                else
                {
                    string parameters = ManageParameters(method);
                    lines.Add($"{memberIndent}{method.Accessibility} {ctorName}({parameters}) {{ throw new System.NotImplementedException(); }}");
                }
                continue;
            }

            string methodModifiers = method.Accessibility;
            if (method.IsStatic)
                methodModifiers += " static";
            else if (method.IsVirtual && !method.IsAbstract)
                methodModifiers += " virtual";
            string returnType = method.ReturnType == "?" ? "void" : method.ReturnType;
            string paramText = ManageParameters(method);
            lines.Add($"{memberIndent}{methodModifiers} {returnType} {EscapeIdentifier(method.Name)}({paramText}) {{ throw new System.NotImplementedException(); }}");
        }

        lines.Add("");
        userStartLine = lines.Count + 1;
        string[] userLines = editedSource.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (string userLine in userLines)
            lines.Add(memberIndent + userLine);

        lines.Add($"{indent}}}");
        if (!string.IsNullOrWhiteSpace(typeDetail.Namespace))
            lines.Add("}");

        source = string.Join("\n", lines) + "\n";
    }

    private static string ManageParameters(ManagedMethodInfo method)
    {
        var parts = new List<string>(method.ParameterTypes.Count);
        for (int i = 0; i < method.ParameterTypes.Count; i++)
        {
            string type = method.ParameterTypes[i] == "?" ? "object" : method.ParameterTypes[i];
            string name = i < method.ParameterNames.Count && !string.IsNullOrWhiteSpace(method.ParameterNames[i])
                ? method.ParameterNames[i]
                : $"arg{i}";
            if (!IsValidIdentifier(name))
                name = $"arg{i}";
            parts.Add($"{type} {EscapeIdentifier(name)}");
        }
        return string.Join(", ", parts);
    }

    private static bool IsValidIdentifier(string name) =>
        !string.IsNullOrEmpty(name) &&
        (char.IsLetter(name[0]) || name[0] == '_') &&
        name.Skip(1).All(c => char.IsLetterOrDigit(c) || c == '_');

    private static string EscapeIdentifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static List<string> CollectReferencePaths(string targetPath, IEnumerable<string>? extraReferences)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                string full = Path.GetFullPath(path);
                if (File.Exists(full))
                    paths.Add(full);
            }
            catch
            {
                // ignore invalid path
            }
        }

        string? tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            foreach (string part in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                Add(part);
        }

        Add(targetPath);
        string? directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            foreach (string dll in Directory.EnumerateFiles(directory, "*.dll"))
                Add(dll);
        }

        if (extraReferences is not null)
        {
            foreach (string reference in extraReferences)
                Add(reference);
        }

        return paths.OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    private static CompileDiagnostic MapDiagnostic(Diagnostic diagnostic, int userStartLine)
    {
        int line = 0;
        int column = 0;
        if (diagnostic.Location.IsInSource)
        {
            FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
            int rawLine = span.StartLinePosition.Line + 1;
            column = span.StartLinePosition.Character + 1;
            line = rawLine >= userStartLine ? rawLine - (userStartLine - 1) : rawLine;
        }

        string message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        return new CompileDiagnostic(
            diagnostic.Severity.ToString(),
            diagnostic.Id,
            message,
            line,
            column);
    }

    private static CompilationResult Failure(string id, string message) =>
        new(false, [new CompileDiagnostic("Error", id, message, 0, 0)], null);
}

internal static class ManagedTypeDetailExtensions
{
    public static bool IsNestedForEditing(this ManagedTypeDetail detail)
    {
        string expected = string.IsNullOrWhiteSpace(detail.Namespace)
            ? detail.Name
            : detail.Namespace + "." + detail.Name;
        return !string.Equals(detail.FullName, expected, StringComparison.Ordinal);
    }
}
