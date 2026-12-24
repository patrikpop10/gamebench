using System.Globalization;
using System.Text.Json.Nodes;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal static class NativeHandlers
{
    public static void Register(BridgeRouter router, NativeService native)
    {
        router
            .On("native.load", p => native.Load(RequireString(p, "path")))
            .On("native.functions", p => native.Functions(
                binaryId: RequireString(p, "binaryId"),
                filter: OptionalString(p, "filter"),
                offset: Math.Max(0, OptionalInt(p, "offset") ?? 0),
                limit: Math.Clamp(OptionalInt(p, "limit") ?? 200, 1, 500)))
            .On("native.function", p => native.Function(
                binaryId: RequireString(p, "binaryId"),
                address: RequireAddress(p, "address")))
            .On("native.strings", p => native.Strings(
                binaryId: RequireString(p, "binaryId"),
                filter: OptionalString(p, "filter"),
                offset: Math.Max(0, OptionalInt(p, "offset") ?? 0),
                limit: Math.Clamp(OptionalInt(p, "limit") ?? 200, 1, 1000)))
            .On("native.close", p => native.Close(RequireString(p, "binaryId")));
    }

    private static ulong RequireAddress(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            throw new BridgeException($"Missing address parameter '{name}'.");
        if (node is JsonValue value)
        {
            if (value.TryGetValue<ulong>(out ulong numeric))
                return numeric;
            if (value.TryGetValue<string>(out string? text))
            {
                string clean = text.Trim();
                bool hex = clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                if (hex) clean = clean[2..];
                if (clean.Length > 0 && ulong.TryParse(clean, hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out ulong parsed))
                {
                    return parsed;
                }
                throw new BridgeException($"Invalid address '{text}' for '{name}'.");
            }
        }
        throw new BridgeException($"Address parameter '{name}' must be a number or hex string.");
    }

    private static int? OptionalInt(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonValue value)
            throw new BridgeException($"Parameter '{name}' must be an integer.");
        try { return value.GetValue<int>(); }
        catch { throw new BridgeException($"Parameter '{name}' must be an integer."); }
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
        try { return value.GetValue<string>(); }
        catch { throw new BridgeException($"Parameter '{name}' must be a string."); }
    }
}
