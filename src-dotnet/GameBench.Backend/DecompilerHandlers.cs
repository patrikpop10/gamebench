using System.Globalization;
using System.Text.Json.Nodes;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal static class DecompilerHandlers
{
    public static void Register(BridgeRouter router, DecompilerService decompiler, PatchService patch)
    {
        router
            .On("decompiler.discover", p => BinaryDiscovery.Discover(RequireInt(p, "pid")))
            .On("decompiler.load", p => decompiler.Load(RequireString(p, "path")))
            .On("decompiler.types", p => decompiler.Types(
                assemblyId: RequireString(p, "assemblyId"),
                filter: OptionalString(p, "filter"),
                offset: Math.Max(0, OptionalInt(p, "offset") ?? 0),
                limit: Math.Clamp(OptionalInt(p, "limit") ?? 200, 1, 500)))
            .On("decompiler.search", p => decompiler.Search(
                assemblyId: RequireString(p, "assemblyId"),
                query: RequireString(p, "query"),
                limit: Math.Clamp(OptionalInt(p, "limit") ?? 200, 1, 500)))
            .On("decompiler.type", p => decompiler.TypeDetail(
                assemblyId: RequireString(p, "assemblyId"),
                typeToken: RequireToken(p, "typeToken")))
            .On("decompiler.decompile", p => decompiler.Decompile(
                assemblyId: RequireString(p, "assemblyId"),
                methodToken: RequireToken(p, "methodToken")))
            .On("decompiler.xrefs", p => decompiler.Xrefs(
                assemblyId: RequireString(p, "assemblyId"),
                token: RequireToken(p, "token")))
            .On("decompiler.previewCompile", p => patch.PreviewCompile(
                assemblyId: RequireString(p, "assemblyId"),
                methodToken: RequireToken(p, "methodToken"),
                source: RequireString(p, "source")))
            .On("decompiler.applyPatch", p => patch.ApplyPatch(
                assemblyId: RequireString(p, "assemblyId"),
                methodToken: RequireToken(p, "methodToken"),
                source: RequireString(p, "source"),
                note: OptionalString(p, "note")))
            .On("decompiler.patches", p => patch.ListPatches(OptionalString(p, "assemblyId")))
            .On("decompiler.revertPatch", p => patch.RevertPatch(RequireString(p, "patchId")))
            .On("decompiler.close", p => decompiler.Close(RequireString(p, "assemblyId")));
    }

    private static int RequireInt(JsonNode? parameters, string name)
    {
        if (OptionalInt(parameters, name) is int value)
            return value;
        throw new BridgeException($"Missing or invalid integer parameter '{name}'.");
    }

    private static int? OptionalInt(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonValue value)
            throw new BridgeException($"Parameter '{name}' must be an integer.");
        try
        {
            return value.GetValue<int>();
        }
        catch (Exception)
        {
            throw new BridgeException($"Parameter '{name}' must be an integer.");
        }
    }

    private static string RequireString(JsonNode? parameters, string name)
    {
        string? value = OptionalString(parameters, name);
        if (string.IsNullOrEmpty(value))
            throw new BridgeException($"Missing or invalid string parameter '{name}'.");
        return value;
    }

    private static string? OptionalString(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonValue value)
            throw new BridgeException($"Parameter '{name}' must be a string.");
        try
        {
            return value.GetValue<string>();
        }
        catch (Exception)
        {
            throw new BridgeException($"Parameter '{name}' must be a string.");
        }
    }

    private static int RequireToken(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            throw new BridgeException($"Missing token parameter '{name}'.");

        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out int numeric))
                return numeric;

            if (value.TryGetValue<string>(out string? text))
            {
                string clean = text.Trim();
                bool hex = clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                if (hex)
                    clean = clean[2..];
                if (clean.Length == 0 ||
                    !long.TryParse(clean, hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out long parsed) ||
                    parsed < 0 || parsed > int.MaxValue)
                {
                    throw new BridgeException($"Invalid token '{text}' for '{name}'.");
                }
                return unchecked((int)parsed);
            }
        }

        throw new BridgeException($"Parameter '{name}' must be a token string or number.");
    }
}
