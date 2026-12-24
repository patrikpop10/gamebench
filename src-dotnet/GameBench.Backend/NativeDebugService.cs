using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal sealed class NativeDebugService
{
    private sealed record DebugSession(string Id, NativeDebugSession Session);

    private readonly object _gate = new();
    private readonly Dictionary<string, DebugSession> _sessions = new(StringComparer.Ordinal);
    private int _nextId;

    public JsonObject Attach(int pid)
    {
        NativeDebugSession session;
        try
        {
            session = NativeDebugSession.Attach(pid);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            throw new BridgeException(ex.Message);
        }
        string id;
        DebugRegisters initialRegisters = session.Registers();
        lock (_gate)
        {
            _nextId++;
            id = $"dbg-{_nextId}";
            _sessions[id] = new DebugSession(id, session);
        }
        return new JsonObject
        {
            ["sessionId"] = id,
            ["pid"] = pid,
            ["registers"] = RegistersJson(initialRegisters),
        };
    }

    public JsonObject Registers(string sessionId) => new()
    {
        ["sessionId"] = sessionId,
        ["registers"] = RegistersJson(Get(sessionId).Session.Registers()),
    };

    public JsonObject SetBreakpoint(string sessionId, ulong address)
    {
        DebugSession session = Get(sessionId);
        try
        {
            session.Session.SetBreakpoint(address);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            throw new BridgeException($"Could not set breakpoint at 0x{address:X}: {ex.Message}");
        }
        return new JsonObject { ["set"] = true, ["address"] = $"0x{address:X}" };
    }

    public JsonObject RemoveBreakpoint(string sessionId, ulong address)
    {
        DebugSession session = Get(sessionId);
        try
        {
            bool removed = session.Session.RemoveBreakpoint(address);
            return new JsonObject { ["removed"] = removed, ["address"] = $"0x{address:X}" };
        }
        catch (Exception ex) when (ex is IOException)
        {
            throw new BridgeException($"Could not remove breakpoint at 0x{address:X}: {ex.Message}");
        }
    }

    public JsonObject SetWatchpoint(string sessionId, ulong address, int length)
    {
        if (length is not (1 or 2 or 4 or 8))
            throw new BridgeException("Watchpoint length must be 1, 2, 4 or 8 bytes.");
        DebugSession session = Get(sessionId);
        try
        {
            session.Session.SetWatchpoint(address, length);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            throw new BridgeException($"Could not set watchpoint at 0x{address:X}: {ex.Message}");
        }
        return new JsonObject { ["set"] = true, ["address"] = $"0x{address:X}", ["length"] = length };
    }

    public JsonObject RemoveWatchpoint(string sessionId)
    {
        DebugSession session = Get(sessionId);
        try
        {
            session.Session.RemoveWatchpoint();
        }
        catch (Exception ex) when (ex is IOException)
        {
            throw new BridgeException($"Could not remove watchpoint: {ex.Message}");
        }
        return new JsonObject { ["removed"] = true };
    }

    public JsonObject Continue(string sessionId, int timeoutMs) =>
        StopJson(sessionId, () => Get(sessionId).Session.Continue(ClampTimeout(timeoutMs)));

    public JsonObject SingleStep(string sessionId, int timeoutMs) =>
        StopJson(sessionId, () => Get(sessionId).Session.SingleStep(ClampTimeout(timeoutMs)));

    public JsonObject Wait(string sessionId, int timeoutMs) =>
        StopJson(sessionId, () => Get(sessionId).Session.Wait(ClampTimeout(timeoutMs)));

    private JsonObject StopJson(string sessionId, Func<DebugStopInfo> action)
    {
        DebugStopInfo stop;
        try
        {
            stop = action();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            throw new BridgeException($"Debugger operation failed: {ex.Message}");
        }
        return new JsonObject
        {
            ["sessionId"] = sessionId,
            ["running"] = stop.Running,
            ["exited"] = stop.Exited,
            ["signal"] = stop.Signal,
            ["reason"] = stop.Reason,
            ["breakpointAddress"] = stop.BreakpointAddress is ulong bp ? $"0x{bp:X}" : null,
            ["watchpointAddress"] = stop.WatchpointAddress is ulong wp ? $"0x{wp:X}" : null,
            ["registers"] = stop.Registers is null ? null : RegistersJson(stop.Registers),
        };
    }

    public JsonObject Detach(string sessionId)
    {
        DebugSession? session;
        lock (_gate)
        {
            if (!_sessions.Remove(sessionId, out session))
                throw new BridgeException($"Unknown debug session '{sessionId}'.");
        }
        try
        {
            session.Session.Dispose();
        }
        catch (Exception ex) when (ex is IOException)
        {
            throw new BridgeException($"Could not detach debugger: {ex.Message}");
        }
        return new JsonObject { ["detached"] = true, ["sessionId"] = sessionId };
    }

    public void DisposeAll()
    {
        lock (_gate)
        {
            foreach (DebugSession session in _sessions.Values)
            {
                try { session.Session.Dispose(); }
                catch { /* best effort */ }
            }
            _sessions.Clear();
        }
    }

    private DebugSession Get(string sessionId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId, out DebugSession? session)
                ? session
                : throw new BridgeException($"Unknown debug session '{sessionId}'.");
        }
    }

    private static int ClampTimeout(int timeoutMs) => Math.Clamp(timeoutMs, 0, 30_000);

    private static JsonObject RegistersJson(DebugRegisters regs) => new()
    {
        ["rip"] = $"0x{regs.Rip:X}",
        ["rsp"] = $"0x{regs.Rsp:X}",
        ["rbp"] = $"0x{regs.Rbp:X}",
        ["rax"] = $"0x{regs.Rax:X}",
        ["rbx"] = $"0x{regs.Rbx:X}",
        ["rcx"] = $"0x{regs.Rcx:X}",
        ["rdx"] = $"0x{regs.Rdx:X}",
        ["rsi"] = $"0x{regs.Rsi:X}",
        ["rdi"] = $"0x{regs.Rdi:X}",
        ["r8"] = $"0x{regs.R8:X}",
        ["r9"] = $"0x{regs.R9:X}",
        ["r10"] = $"0x{regs.R10:X}",
        ["r11"] = $"0x{regs.R11:X}",
        ["r12"] = $"0x{regs.R12:X}",
        ["r13"] = $"0x{regs.R13:X}",
        ["r14"] = $"0x{regs.R14:X}",
        ["r15"] = $"0x{regs.R15:X}",
        ["eflags"] = $"0x{regs.Eflags:X}",
    };
}
