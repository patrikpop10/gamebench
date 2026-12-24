using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal static class ScannerHandlers
{
    public static void Register(BridgeRouter router, ScannerService scanner)
    {
        router
            .On("scanner.processes", _ => scanner.ListProcesses())
            .On("scanner.attach", p => scanner.DescribeProcess(RequireInt(p, "pid")))
            .On("scanner.scan", p => scanner.StartScan(
                pid: RequireInt(p, "pid"),
                valueType: ParseEnum<ScanValueType>(RequireString(p, "valueType"), "valueType"),
                valueText: RequireString(p, "value"),
                maxResults: Math.Clamp(OptionalInt(p, "maxResults") ?? 50_000, 1, 100_000),
                operationId: OptionalString(p, "operationId"),
                scope: ParseScope(OptionalString(p, "scope"))))
            .On("scanner.multiScan", p => scanner.MultiScan(
                pid: RequireInt(p, "pid"),
                candidates: ParseCandidates(p),
                maxResults: Math.Clamp(OptionalInt(p, "maxResults") ?? 50_000, 1, 100_000),
                operationId: OptionalString(p, "operationId"),
                scope: ParseScope(OptionalString(p, "scope"))))
            .On("scanner.refine", p => scanner.RefineScan(
                sessionId: RequireString(p, "sessionId"),
                compare: ParseEnum<ScanCompare>(RequireString(p, "compare"), "compare"),
                valueText: OptionalString(p, "value"),
                operationId: OptionalString(p, "operationId")))
            .On("scanner.refreshValues", p => scanner.RefreshValues(
                sessionId: RequireString(p, "sessionId"),
                operationId: OptionalString(p, "operationId")))
            .On("scanner.undoRefine", p => scanner.UndoRefine(RequireString(p, "sessionId")))
            .On("scanner.page", p => scanner.Page(
                sessionId: RequireString(p, "sessionId"),
                offset: OptionalInt(p, "offset") ?? 0,
                limit: Math.Clamp(OptionalInt(p, "limit") ?? 500, 1, 5000)))
            .On("scanner.pointerScan", p => scanner.PointerScan(
                pid: RequireInt(p, "pid"),
                targetAddressText: RequireString(p, "targetAddress"),
                maxDepth: Math.Clamp(OptionalInt(p, "maxDepth") ?? 3, 1, 8),
                maxResults: Math.Clamp(OptionalInt(p, "maxResults") ?? 50, 1, 500),
                operationId: OptionalString(p, "operationId")))
            .On("scanner.snapshot.save", p => scanner.SaveSnapshot(
                sessionId: RequireString(p, "sessionId"),
                label: OptionalString(p, "label")))
            .On("scanner.snapshot.list", _ => scanner.ListSnapshots())
            .On("scanner.snapshot.diff", p => scanner.DiffSnapshots(
                olderId: RequireString(p, "a"),
                newerId: RequireString(p, "b")))
            .On("scanner.snapshot.delete", p => scanner.DeleteSnapshot(RequireString(p, "id")))
            .On("scanner.cancel", p => scanner.Cancel(RequireString(p, "operationId")))
            .On("scanner.release", p => scanner.Release(RequireString(p, "sessionId")));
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

    private static List<SmartScanCandidate> ParseCandidates(JsonNode? parameters)
    {
        if (parameters is not JsonObject obj ||
            !obj.TryGetPropertyValue("candidates", out JsonNode? node) ||
            node is not JsonArray array ||
            array.Count == 0)
        {
            throw new BridgeException("Provide at least one scan candidate.");
        }
        if (array.Count > 16)
            throw new BridgeException("Too many scan candidates (max 16).");

        var candidates = new List<SmartScanCandidate>(array.Count);
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject item)
                throw new BridgeException($"Candidate {i} must be an object with label, valueType and value.");

            ScanValueType valueType = ParseEnum<ScanValueType>(RequireString(item, "valueType"), "valueType");
            string value = RequireString(item, "value");
            string label = OptionalString(item, "label") ?? $"{valueType} {value}";
            candidates.Add(new SmartScanCandidate(label.Trim(), valueType, value));
        }
        return candidates;
    }

    private static ScanScope ParseScope(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ScanScope.AllReadable;

        return text.Trim().ToLowerInvariant() switch
        {
            "all" or "allreadable" or "readable" or "readableonly" => ScanScope.AllReadable,
            "writable" or "writableonly" => ScanScope.WritableOnly,
            _ => throw new BridgeException(
                $"Invalid scope '{text}'. Valid values: AllReadable, WritableOnly (aliases: readable/all, writable)."),
        };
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
