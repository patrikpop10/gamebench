using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

/// <summary>Loaded managed assemblies (M3 decompiler workbench) with JSON shaping.</summary>
internal sealed class DecompilerService
{
    private sealed record LoadedAssembly(string Id, ManagedAssembly Assembly);

    private readonly object _gate = new();
    private readonly Dictionary<string, LoadedAssembly> _assemblies = new(StringComparer.Ordinal);
    private int _nextId;

    public JsonObject Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new BridgeException("Assembly path is required.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BridgeException($"Invalid assembly path: {ex.Message}");
        }

        if (Directory.Exists(fullPath))
            throw new BridgeException("Path is a directory; select a managed .dll/.exe file.");
        if (!File.Exists(fullPath))
            throw new BridgeException($"Assembly file not found: {fullPath}");

        ManagedAssembly assembly;
        try
        {
            assembly = ManagedAssembly.Open(fullPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException)
        {
            throw new BridgeException($"Could not open managed assembly: {ex.Message}");
        }

        string id;
        lock (_gate)
        {
            _nextId++;
            id = $"asm-{_nextId}";
            _assemblies[id] = new LoadedAssembly(id, assembly);
        }

        ManagedAssemblyInfo info = assembly.Info;
        return new JsonObject
        {
            ["assemblyId"] = id,
            ["info"] = new JsonObject
            {
                ["path"] = info.Path,
                ["name"] = info.Name,
                ["version"] = info.Version,
                ["moduleName"] = info.ModuleName,
                ["typeCount"] = info.TypeCount,
                ["methodCount"] = info.MethodCount,
                ["fieldCount"] = info.FieldCount,
                ["entryPointToken"] = $"0x{info.EntryPointToken:X8}",
            },
        };
    }

    public JsonObject Types(string assemblyId, string? filter, int offset, int limit)
    {
        lock (_gate)
        {
            ManagedAssembly assembly = GetAssembly(assemblyId);
            ManagedTypePage page = assembly.GetTypes(filter, offset, limit);
            var types = new JsonArray();
            foreach (ManagedTypeSummary type in page.Types)
                types.Add(TypeSummaryJson(type));

            return new JsonObject
            {
                ["total"] = page.Total,
                ["offset"] = offset,
                ["limit"] = limit,
                ["types"] = types,
            };
        }
    }

    public JsonObject Search(string assemblyId, string query, int limit)
    {
        lock (_gate)
        {
            ManagedAssembly assembly = GetAssembly(assemblyId);
            ManagedSearchResult result = assembly.Search(query, limit);

            var types = new JsonArray();
            foreach (ManagedTypeSummary type in result.Types)
                types.Add(TypeSummaryJson(type));

            var methods = new JsonArray();
            foreach (ManagedMethodSearchHit hit in result.Methods)
            {
                methods.Add(new JsonObject
                {
                    ["typeToken"] = $"0x{hit.TypeToken:X8}",
                    ["typeFullName"] = hit.TypeFullName,
                    ["methodToken"] = $"0x{hit.MethodToken:X8}",
                    ["name"] = hit.Name,
                    ["signature"] = hit.Signature,
                });
            }

            return new JsonObject { ["types"] = types, ["methods"] = methods };
        }
    }

    public JsonObject TypeDetail(string assemblyId, int typeToken)
    {
        lock (_gate)
        {
            ManagedAssembly assembly = GetAssembly(assemblyId);
            ManagedTypeDetail detail;
            try
            {
                detail = assembly.GetTypeDetail(typeToken);
            }
            catch (Exception ex)
            {
                throw new BridgeException($"Unknown type token 0x{typeToken:X8}: {ex.Message}");
            }

            var fields = new JsonArray();
            foreach (ManagedFieldInfo field in detail.Fields)
            {
                fields.Add(new JsonObject
                {
                    ["token"] = $"0x{field.Token:X8}",
                    ["name"] = field.Name,
                    ["typeName"] = field.TypeName,
                    ["accessibility"] = field.Accessibility,
                    ["isStatic"] = field.IsStatic,
                    ["isLiteral"] = field.IsLiteral,
                });
            }

            var methods = new JsonArray();
            foreach (ManagedMethodInfo method in detail.Methods)
                methods.Add(MethodJson(method));

            return new JsonObject
            {
                ["token"] = $"0x{detail.Token:X8}",
                ["namespace"] = detail.Namespace,
                ["name"] = detail.Name,
                ["fullName"] = detail.FullName,
                ["kind"] = detail.Kind,
                ["baseType"] = detail.BaseType,
                ["fields"] = fields,
                ["methods"] = methods,
            };
        }
    }

    public JsonObject Decompile(string assemblyId, int methodToken)
    {
        lock (_gate)
        {
            ManagedAssembly assembly = GetAssembly(assemblyId);
            DecompiledMethod decompiled;
            ManagedTypeDetail typeDetail;
            ManagedMethodInfo methodInfo;
            try
            {
                int typeToken = assembly.GetDeclaringTypeToken(methodToken);
                typeDetail = assembly.GetTypeDetail(typeToken);
                methodInfo = assembly.GetMethodInfoByToken(methodToken);
                decompiled = assembly.DecompileMethod(methodToken);
            }
            catch (Exception ex)
            {
                throw new BridgeException($"Unknown method token 0x{methodToken:X8}: {ex.Message}");
            }

            var instructions = new JsonArray();
            foreach (IlInstruction instruction in decompiled.Instructions)
            {
                instructions.Add(new JsonObject
                {
                    ["offset"] = instruction.Offset,
                    ["offsetHex"] = $"IL_{instruction.Offset:X4}",
                    ["opCode"] = instruction.OpCode,
                    ["operand"] = instruction.Operand,
                });
            }

            var localTypes = new JsonArray();
            foreach (string localType in decompiled.LocalTypes)
                localTypes.Add(localType);

            return new JsonObject
            {
                ["methodToken"] = $"0x{decompiled.MethodToken:X8}",
                ["typeToken"] = $"0x{typeDetail.Token:X8}",
                ["declaringType"] = typeDetail.FullName,
                ["signature"] = decompiled.Signature,
                ["returnType"] = methodInfo.ReturnType,
                ["isStatic"] = methodInfo.IsStatic,
                ["isConstructor"] = methodInfo.IsConstructor,
                ["isGeneric"] = methodInfo.IsGeneric,
                ["isAbstract"] = methodInfo.IsAbstract,
                ["source"] = decompiled.Source,
                ["editTemplate"] = BuildEditTemplate(typeDetail, methodInfo, decompiled),
                ["fullySupported"] = decompiled.FullySupported,
                ["unsupportedCount"] = decompiled.UnsupportedCount,
                ["localCount"] = decompiled.LocalCount,
                ["localTypes"] = localTypes,
                ["instructions"] = instructions,
            };
        }
    }

    private static string BuildEditTemplate(
        ManagedTypeDetail typeDetail,
        ManagedMethodInfo method,
        DecompiledMethod decompiled)
    {
        var parameterParts = new List<string>(method.ParameterTypes.Count);
        for (int i = 0; i < method.ParameterTypes.Count; i++)
        {
            string type = method.ParameterTypes[i] == "?" ? "object" : method.ParameterTypes[i];
            string name = i < method.ParameterNames.Count && !string.IsNullOrWhiteSpace(method.ParameterNames[i])
                ? method.ParameterNames[i]
                : $"arg{i}";
            parameterParts.Add($"{type} {name}");
        }
        string parameters = string.Join(", ", parameterParts);
        string modifiers = method.Accessibility;
        if (method.Name == ".cctor")
            modifiers = "static";
        else if (!method.IsConstructor && method.IsStatic)
            modifiers += " static";
        else if (!method.IsConstructor && method.IsVirtual && !method.IsAbstract)
            modifiers += " virtual";

        string header = method.IsConstructor
            ? $"{modifiers} {typeDetail.Name}({parameters})"
            : $"{modifiers} {method.ReturnType} {method.Name}({parameters})";

        if (!decompiled.FullySupported)
        {
            return header + "\n{\n    throw new System.NotImplementedException();\n}";
        }

        string normalized = decompiled.Source.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        int openIndex = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "{")
            {
                openIndex = i;
                break;
            }
        }
        int closeIndex = -1;
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            if (lines[i].Trim() == "}")
            {
                closeIndex = i;
                break;
            }
        }
        if (openIndex < 0 || closeIndex <= openIndex)
            return header + "\n{\n    throw new System.NotImplementedException();\n}";

        var body = new List<string>();
        for (int i = openIndex + 1; i < closeIndex; i++)
        {
            string line = lines[i];
            if (line.StartsWith("    ", StringComparison.Ordinal))
                line = line[4..];
            body.Add(line);
        }
        while (body.Count > 0 && string.IsNullOrWhiteSpace(body[0]))
            body.RemoveAt(0);
        while (body.Count > 0 && string.IsNullOrWhiteSpace(body[^1]))
            body.RemoveAt(body.Count - 1);
        if (body.Count == 0)
            body.Add("    throw new System.NotImplementedException();");

        return header + "\n{\n" + string.Join("\n", body) + "\n}";
    }

    public JsonObject Xrefs(string assemblyId, int token)
    {
        lock (_gate)
        {
            ManagedAssembly assembly = GetAssembly(assemblyId);
            IReadOnlyList<MethodXref> refs = assembly.FindXrefs(token);
            var array = new JsonArray();
            foreach (MethodXref xref in refs)
            {
                array.Add(new JsonObject
                {
                    ["callerTypeToken"] = $"0x{xref.CallerTypeToken:X8}",
                    ["callerType"] = xref.CallerType,
                    ["callerMethodToken"] = $"0x{xref.CallerMethodToken:X8}",
                    ["callerMethod"] = xref.CallerMethod,
                    ["signature"] = xref.CallerSignature,
                    ["offset"] = xref.IlOffset,
                    ["opCode"] = xref.OpCode,
                });
            }

            return new JsonObject
            {
                ["token"] = $"0x{token:X8}",
                ["count"] = refs.Count,
                ["xrefs"] = array,
            };
        }
    }

    public bool ReloadAssembly(string assemblyId)
    {
        ManagedAssembly pathSource;
        lock (_gate)
        {
            if (!_assemblies.TryGetValue(assemblyId, out LoadedAssembly? loaded))
                return false;
            pathSource = loaded.Assembly;
        }

        ManagedAssembly reopened = ManagedAssembly.Open(pathSource.Info.Path);
        LoadedAssembly? old;
        lock (_gate)
        {
            if (!_assemblies.TryGetValue(assemblyId, out old))
            {
                reopened.Dispose();
                return false;
            }
            _assemblies[assemblyId] = new LoadedAssembly(assemblyId, reopened);
        }

        old.Assembly.Dispose();
        return true;
    }

    internal ManagedAssembly GetAssemblyForPatch(string assemblyId)
    {
        lock (_gate)
        {
            return GetAssembly(assemblyId);
        }
    }

    internal IReadOnlyList<string> ReloadAssembliesForPath(string path)
    {
        var ids = new List<string>();
        lock (_gate)
        {
            foreach (KeyValuePair<string, LoadedAssembly> pair in _assemblies)
            {
                if (string.Equals(pair.Value.Assembly.Info.Path, path, StringComparison.Ordinal))
                    ids.Add(pair.Key);
            }
        }

        foreach (string id in ids)
            ReloadAssembly(id);
        return ids;
    }

    internal string? GetAssemblyPath(string assemblyId)
    {
        lock (_gate)
        {
            return _assemblies.TryGetValue(assemblyId, out LoadedAssembly? loaded)
                ? loaded.Assembly.Info.Path
                : null;
        }
    }

    public JsonObject Close(string assemblyId)
    {
        LoadedAssembly? removed;
        lock (_gate)
        {
            if (_assemblies.Remove(assemblyId, out removed))
            {
                // dispose outside lock below
            }
        }

        if (removed is null)
            return new JsonObject { ["closed"] = false };

        removed.Assembly.Dispose();
        return new JsonObject { ["closed"] = true };
    }

    private ManagedAssembly GetAssembly(string assemblyId)
    {
        if (_assemblies.TryGetValue(assemblyId, out LoadedAssembly? loaded))
            return loaded.Assembly;
        throw new BridgeException($"Unknown assembly id '{assemblyId}'.");
    }

    private static JsonObject TypeSummaryJson(ManagedTypeSummary type) => new()
    {
        ["token"] = $"0x{type.Token:X8}",
        ["namespace"] = type.Namespace,
        ["name"] = type.Name,
        ["fullName"] = type.FullName,
        ["kind"] = type.Kind,
        ["baseType"] = type.BaseType,
        ["methodCount"] = type.MethodCount,
        ["fieldCount"] = type.FieldCount,
        ["isNested"] = type.IsNested,
    };

    private static JsonObject MethodJson(ManagedMethodInfo method)
    {
        var parameterTypes = new JsonArray();
        foreach (string type in method.ParameterTypes)
            parameterTypes.Add(type);
        var parameterNames = new JsonArray();
        foreach (string name in method.ParameterNames)
            parameterNames.Add(name);

        return new JsonObject
        {
            ["token"] = $"0x{method.Token:X8}",
            ["name"] = method.Name,
            ["signature"] = method.Signature,
            ["returnType"] = method.ReturnType,
            ["accessibility"] = method.Accessibility,
            ["isStatic"] = method.IsStatic,
            ["isAbstract"] = method.IsAbstract,
            ["isVirtual"] = method.IsVirtual,
            ["isConstructor"] = method.IsConstructor,
            ["isGeneric"] = method.IsGeneric,
            ["ilSize"] = method.IlSize,
            ["parameterTypes"] = parameterTypes,
            ["parameterNames"] = parameterNames,
        };
    }
}
