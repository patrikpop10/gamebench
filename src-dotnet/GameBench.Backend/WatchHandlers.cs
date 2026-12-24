using System.Globalization;
using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal static class WatchHandlers
{
    public static void Register(BridgeRouter router, WatchService watch)
    {
        router
            .On("watch.list", _ => watch.List())
            .On("watch.add", p => watch.Add(
                pid: RequireInt(p, "pid"),
                address: ParseAddress(RequireString(p, "address")),
                valueType: ParseEnum<ScanValueType>(RequireString(p, "valueType"), "valueType"),
                notes: OptionalString(p, "notes")))
            .On("watch.setValue", p => watch.SetValue(
                id: RequireString(p, "id"),
                valueText: RequireString(p, "value")))
            .On("watch.setNotes", p => watch.SetNotes(
                id: RequireString(p, "id"),
                notes: OptionalString(p, "notes")))
            .On("watch.freeze", p => watch.Freeze(
                id: RequireString(p, "id"),
                enabled: RequireBool(p, "enabled"),
                valueText: OptionalString(p, "value")))
            .On("watch.undo", p => watch.Undo(OptionalString(p, "id")))
            .On("watch.remove", p => watch.Remove(RequireString(p, "id")))
            .On("watch.clear", _ => watch.Clear())
            .On("watch.linkMethod", p => watch.LinkMethod(
                id: RequireString(p, "id"),
                assemblyName: RequireString(p, "assemblyName"),
                assemblyPath: OptionalString(p, "assemblyPath"),
                typeName: RequireString(p, "typeName"),
                typeToken: RequireString(p, "typeToken"),
                methodToken: RequireString(p, "methodToken"),
                signature: RequireString(p, "signature")))
            .On("watch.unlinkMethod", p => watch.UnlinkMethod(RequireString(p, "id")))
            .On("tables.list", _ => watch.ListTables())
            .On("tables.save", p => watch.SaveTable(RequireString(p, "name")))
            .On("tables.load", p => watch.LoadTable(
                name: RequireString(p, "name"),
                pidOverride: OptionalInt(p, "pid")))
            .On("tables.delete", p => watch.DeleteTable(RequireString(p, "name")));
    }

    private static long ParseAddress(string text)
    {
        string value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            value = value[2..];
        if (value.Length == 0 ||
            !long.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long address) ||
            address <= 0)
        {
            throw new BridgeException($"Invalid hex address '{text}'.");
        }
        return address;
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

    private static bool RequireBool(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is not JsonValue value)
            throw new BridgeException($"Missing or invalid boolean parameter '{name}'.");
        try
        {
            return value.GetValue<bool>();
        }
        catch (Exception)
        {
            throw new BridgeException($"Parameter '{name}' must be a boolean.");
        }
    }

    private static TEnum ParseEnum<TEnum>(string text, string name)
        where TEnum : struct, Enum
    {
        if (Enum.TryParse(text, ignoreCase: true, out TEnum value) && Enum.IsDefined(value))
            return value;
        throw new BridgeException(
            $"Invalid {name} '{text}'. Valid values: {string.Join(", ", Enum.GetNames<TEnum>())}.");
    }
}
