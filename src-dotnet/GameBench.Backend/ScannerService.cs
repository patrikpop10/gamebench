using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal sealed class ScannerService
{
    private const int PreviewLimit = 500;

    private readonly ScanEngine _engine = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, ScanSessionState> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _operations = new(StringComparer.Ordinal);

    public JsonObject ListProcesses()
    {
        IReadOnlyList<ProcessInfo> processes = ProcessSession.ListProcesses();
        var items = new JsonArray();
        foreach (ProcessInfo process in processes)
        {
            items.Add(new JsonObject
            {
                ["pid"] = process.Pid,
                ["name"] = process.Name,
                ["cmdline"] = process.Cmdline,
            });
        }

        return new JsonObject { ["processes"] = items };
    }

    public JsonObject DescribeProcess(int pid)
    {
        ProcessSession session = ProcessSession.Open(pid);

        // Probe memory access early so permission problems (yama ptrace_scope=1 blocks
        // non-child processes) surface at Attach with an actionable explanation.
        bool canReadMemory = false;
        Span<byte> probe = stackalloc byte[1];
        int probed = 0;
        foreach (MemoryRegion region in session.ReadableRegions)
        {
            if (region.Size <= 0)
                continue;

            if (session.TryReadMemory(region.Start, probe, out int read, out int error) && read > 0)
            {
                canReadMemory = true;
                break;
            }

            if (error is 1 or 13 or 3)
                throw new BridgeException(ProcessSession.DescribeMemoryAccessError(pid, error));

            if (++probed >= 16)
                break;
        }

        ProcessSummary summary = session.Summary;
        return new JsonObject
        {
            ["pid"] = summary.Pid,
            ["name"] = summary.Name,
            ["totalRegions"] = summary.TotalRegions,
            ["readableRegions"] = summary.ReadableRegions,
            ["writableRegions"] = summary.WritableRegions,
            ["executableRegions"] = summary.ExecutableRegions,
            ["readableBytes"] = summary.ReadableBytes,
            ["canReadMemory"] = canReadMemory,
        };
    }

    public JsonObject StartScan(
        int pid,
        ScanValueType valueType,
        string valueText,
        int maxResults,
        string? operationId)
    {
        string sessionId = Guid.NewGuid().ToString("N");
        string opId = CreateOperation(operationId, out CancellationTokenSource cts);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            ProcessSession session = ProcessSession.Open(pid);
            ScanSessionState state = _engine.StartScan(
                session,
                sessionId,
                valueType,
                valueText,
                maxResults,
                progress => EmitProgress("scan", opId, sessionId, progress),
                cts.Token);

            stopwatch.Stop();
            lock (_gate)
            {
                _sessions[sessionId] = state;
            }

            return BuildScanResponse(state, opId, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw new BridgeException("Scan canceled.");
        }
        finally
        {
            EndOperation(opId, cts);
        }
    }

    public JsonObject RefineScan(
        string sessionId,
        ScanCompare compare,
        string? valueText,
        string? operationId)
    {
        ScanSessionState state = GetSession(sessionId);
        string opId = CreateOperation(operationId, out CancellationTokenSource cts);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            lock (state.SyncRoot)
            {
                ProcessSession session = ProcessSession.Open(state.Pid);
                _engine.RefineScan(
                    session,
                    state,
                    compare,
                    valueText,
                    progress => EmitProgress("refine", opId, sessionId, progress),
                    cts.Token);

                stopwatch.Stop();
                return BuildScanResponse(state, opId, stopwatch.Elapsed);
            }
        }
        catch (OperationCanceledException)
        {
            throw new BridgeException("Scan canceled.");
        }
        finally
        {
            EndOperation(opId, cts);
        }
    }

    public JsonObject Page(string sessionId, int offset, int limit)
    {
        ScanSessionState state = GetSession(sessionId);
        lock (state.SyncRoot)
        {
            int total = state.Hits.Count;
            int start = Math.Clamp(offset, 0, total);
            int count = Math.Min(limit, total - start);
            var page = new JsonArray();
            for (int i = start; i < start + count; i++)
                page.Add(HitToJson(state, state.Hits[i]));

            return new JsonObject
            {
                ["sessionId"] = sessionId,
                ["valueType"] = state.ValueType.ToString(),
                ["total"] = total,
                ["offset"] = start,
                ["limit"] = limit,
                ["truncated"] = state.Truncated,
                ["hits"] = page,
            };
        }
    }

    public JsonObject Cancel(string operationId)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _operations.TryGetValue(operationId, out cts);
        }

        if (cts is null)
            return new JsonObject { ["cancelled"] = false };

        try
        {
            cts.Cancel();
            return new JsonObject { ["cancelled"] = true };
        }
        catch (ObjectDisposedException)
        {
            return new JsonObject { ["cancelled"] = false };
        }
    }

    public JsonObject Release(string sessionId)
    {
        lock (_gate)
        {
            return new JsonObject { ["released"] = _sessions.Remove(sessionId) };
        }
    }

    private ScanSessionState GetSession(string sessionId)
    {
        ScanSessionState? state;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId, out state);
        }

        if (state is null)
            throw new BridgeException($"Unknown scan session '{sessionId}'.");

        return state;
    }

    private string CreateOperation(string? requestedId, out CancellationTokenSource cts)
    {
        cts = new CancellationTokenSource();
        string id = string.IsNullOrWhiteSpace(requestedId)
            ? Guid.NewGuid().ToString("N")
            : requestedId.Trim();

        lock (_gate)
        {
            while (_operations.ContainsKey(id))
                id = Guid.NewGuid().ToString("N");
            _operations[id] = cts;
        }

        return id;
    }

    private void EndOperation(string operationId, CancellationTokenSource cts)
    {
        lock (_gate)
        {
            _operations.Remove(operationId);
        }

        cts.Dispose();
    }

    private static void EmitProgress(string kind, string operationId, string sessionId, ScanProgress progress)
    {
        BridgeRuntime.Emit("scanner.progress", new JsonObject
        {
            ["kind"] = kind,
            ["operationId"] = operationId,
            ["sessionId"] = sessionId,
            ["workDone"] = progress.WorkDone,
            ["workTotal"] = progress.WorkTotal,
            ["hitCount"] = progress.HitCount,
        });
    }

    private static JsonObject BuildScanResponse(ScanSessionState state, string operationId, TimeSpan elapsed)
    {
        int previewCount = Math.Min(PreviewLimit, state.Hits.Count);
        var hits = new JsonArray();
        for (int i = 0; i < previewCount; i++)
            hits.Add(HitToJson(state, state.Hits[i]));

        return new JsonObject
        {
            ["sessionId"] = state.Id,
            ["operationId"] = operationId,
            ["pid"] = state.Pid,
            ["valueType"] = state.ValueType.ToString(),
            ["value"] = state.ValueText,
            ["hitCount"] = state.Hits.Count,
            ["truncated"] = state.Truncated,
            ["elapsedMs"] = Math.Round(elapsed.TotalMilliseconds, 2),
            ["previewLimit"] = PreviewLimit,
            ["hits"] = hits,
        };
    }

    private static JsonObject HitToJson(ScanSessionState state, ScanHit hit) => new()
    {
        ["address"] = $"0x{hit.Address:X}",
        ["value"] = FormatHitValue(state, hit),
    };

    private static string FormatHitValue(ScanSessionState state, ScanHit hit)
    {
        ulong raw = hit.RawValue;
        return state.ValueType switch
        {
            ScanValueType.U8 => ((byte)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.I8 => unchecked((sbyte)(byte)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.U16 => ((ushort)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.I16 => unchecked((short)(ushort)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.U32 => ((uint)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.I32 => unchecked((int)(uint)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.U64 => raw.ToString(CultureInfo.InvariantCulture),
            ScanValueType.I64 => unchecked((long)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.F32 => BitConverter.UInt32BitsToSingle((uint)raw).ToString("R", CultureInfo.InvariantCulture),
            ScanValueType.F64 => BitConverter.Int64BitsToDouble(unchecked((long)raw)).ToString("R", CultureInfo.InvariantCulture),
            _ => state.ValueText,
        };
    }
}
