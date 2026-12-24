using System.Globalization;
using System.Text.Json.Nodes;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal static class NativeHandlers
{
    public static void Register(
        BridgeRouter router,
        NativeService native,
        NativePatchService patch,
        NativeDebugService debugger,
        ModService mods,
        PeService pe)
    {
        router
            .On("native.load", p => native.Load(RequireString(p, "path")))
            .On("native.assemble", p => patch.Assemble(
                source: RequireString(p, "source"),
                address: OptionalAddress(p, "address") ?? 0))
            .On("native.patch.elf.apply", p => patch.ApplyElfPatch(
                path: RequireString(p, "path"),
                address: RequireAddress(p, "address"),
                source: RequireString(p, "source"),
                assembler: OptionalBool(p, "assembler") ?? true,
                note: OptionalString(p, "note")))
            .On("native.patch.elf.revert", p => patch.RevertElfPatch(RequireString(p, "patchId")))
            .On("native.patch.process.apply", p => patch.ApplyProcessPatch(
                pid: RequireInt(p, "pid"),
                address: RequireAddress(p, "address"),
                source: RequireString(p, "source"),
                assembler: OptionalBool(p, "assembler") ?? true,
                note: OptionalString(p, "note")))
            .On("native.patch.pe.apply", p => patch.ApplyPePatch(
                path: RequireString(p, "path"),
                address: RequireAddress(p, "address"),
                source: RequireString(p, "source"),
                assembler: OptionalBool(p, "assembler") ?? true,
                note: OptionalString(p, "note")))
            .On("native.patch.pe.revert", p => patch.RevertPePatch(RequireString(p, "patchId")))
            .On("native.patch.process.revert", p => patch.RevertProcessPatch(RequireString(p, "patchId")))
            .On("native.patch.list", p => patch.ListPatches(OptionalString(p, "path")))
            .On("native.debug.attach", p => debugger.Attach(RequireInt(p, "pid")))
            .On("native.debug.registers", p => debugger.Registers(RequireString(p, "sessionId")))
            .On("native.debug.setBreakpoint", p => debugger.SetBreakpoint(
                sessionId: RequireString(p, "sessionId"),
                address: RequireAddress(p, "address")))
            .On("native.debug.removeBreakpoint", p => debugger.RemoveBreakpoint(
                sessionId: RequireString(p, "sessionId"),
                address: RequireAddress(p, "address")))
            .On("native.debug.setWatchpoint", p => debugger.SetWatchpoint(
                sessionId: RequireString(p, "sessionId"),
                address: RequireAddress(p, "address"),
                length: Math.Clamp(OptionalInt(p, "length") ?? 4, 1, 8)))
            .On("native.debug.removeWatchpoint", p => debugger.RemoveWatchpoint(RequireString(p, "sessionId")))
            .On("native.debug.continue", p => debugger.Continue(
                sessionId: RequireString(p, "sessionId"),
                timeoutMs: OptionalInt(p, "timeoutMs") ?? 2000))
            .On("native.debug.step", p => debugger.SingleStep(
                sessionId: RequireString(p, "sessionId"),
                timeoutMs: OptionalInt(p, "timeoutMs") ?? 2000))
            .On("native.debug.wait", p => debugger.Wait(
                sessionId: RequireString(p, "sessionId"),
                timeoutMs: OptionalInt(p, "timeoutMs") ?? 2000))
            .On("native.debug.detach", p => debugger.Detach(RequireString(p, "sessionId")))
            .On("mod.compile", p => mods.Compile(
                source: RequireString(p, "source"),
                name: OptionalString(p, "name"),
                extraFlags: OptionalString(p, "extraFlags")))
            .On("mod.inject", p => mods.Inject(
                pid: RequireInt(p, "pid"),
                soPath: RequireString(p, "path")))
            .On("mod.list", _ => mods.ListMods())
            .On("pe.load", p => pe.Load(RequireString(p, "path")))
            .On("pe.close", p => pe.Close(RequireString(p, "peId")))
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

    private static int RequireInt(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            throw new BridgeException($"Missing integer parameter '{name}'.");
        if (node is JsonValue value && value.TryGetValue<int>(out int parsed) && parsed > 0)
            return parsed;
        throw new BridgeException($"Invalid integer parameter '{name}'.");
    }

    private static bool? OptionalBool(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonValue value)
            throw new BridgeException($"Parameter '{name}' must be a boolean.");
        try { return value.GetValue<bool>(); }
        catch { throw new BridgeException($"Parameter '{name}' must be a boolean."); }
    }

    private static ulong? OptionalAddress(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        return ParseAddressNode(node, name);
    }

    private static ulong RequireAddress(JsonNode? parameters, string name)
    {
        if (parameters is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            throw new BridgeException($"Missing address parameter '{name}'.");
        return ParseAddressNode(node, name);
    }

    private static ulong ParseAddressNode(JsonNode node, string name)
    {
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
