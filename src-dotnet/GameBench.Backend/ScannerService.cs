using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal sealed record SmartScanCandidate(string Label, ScanValueType ValueType, string Value);

internal sealed class ScannerService
{
    private const int PreviewLimit = 500;

    private readonly ScanEngine _engine = new();
    private readonly PointerScanner _pointerScanner = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, ScanSessionState> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _operations = new(StringComparer.Ordinal);

    public JsonObject ListProcesses()
    {
        IReadOnlyList<ProcessInfo> processes = ProcessSession.ListProcesses();
        var items = new JsonArray();
        foreach (ProcessInfo process in processes)
        {
            string exeName = Path.GetFileName(process.Executable.TrimEnd('/'));
            string kind = ClassifyProcess(process.Name, exeName, process.Cmdline);
            items.Add(new JsonObject
            {
                ["pid"] = process.Pid,
                ["name"] = process.Name,
                ["cmdline"] = process.Cmdline,
                ["executable"] = process.Executable,
                ["displayName"] = BuildDisplayName(process.Name, exeName),
                ["kind"] = kind,
            });
        }

        return new JsonObject { ["processes"] = items };
    }

    private static readonly HashSet<string> LauncherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "reaper",
        "pv-adverb",
        "srt-bwrap",
        "bwrap",
        "pressure-vessel",
        "steam-launch-wrapper",
        "steam-runtime-launch-client",
        "steam-runtime-supervisor",
        "steam-runtime-steamrt",
        "steam-runtime-soldier",
        "gameoverlayui",
        "gamescope",
        "gamemoderun",
        "mangohud",
    };

    /// <summary>
    /// Heuristic process labels for the UI: Steam/Proton runtime wrappers (reaper, pressure-vessel,
    /// srt-bwrap, ...) are marked "launcher" so a search for a game name does not surface both the
    /// wrapper and the actual game process. The real game process also carries the game path in its
    /// cmdline, so wrappers would otherwise match the same filter.
    /// </summary>
    internal static string ClassifyProcess(string comm, string exeName, string cmdline)
    {
        bool launcherName =
            LauncherNames.Contains(comm) ||
            LauncherNames.Contains(exeName) ||
            comm.StartsWith("steam-runtime-", StringComparison.OrdinalIgnoreCase) ||
            exeName.StartsWith("steam-runtime-", StringComparison.OrdinalIgnoreCase) ||
            comm.StartsWith("pv-", StringComparison.OrdinalIgnoreCase) ||
            exeName.StartsWith("pv-", StringComparison.OrdinalIgnoreCase);

        bool shellLauncher =
            (exeName is "sh" or "bash" or "env" or "dash") &&
            (cmdline.Contains("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase) ||
             cmdline.Contains("steam-runtime", StringComparison.OrdinalIgnoreCase) ||
             cmdline.Contains("pressure-vessel", StringComparison.OrdinalIgnoreCase) ||
             cmdline.Contains("steamrt64/reaper", StringComparison.OrdinalIgnoreCase));

        if (launcherName || shellLauncher)
            return "launcher";

        if (cmdline.Contains("/steamapps/common/", StringComparison.OrdinalIgnoreCase) ||
            comm.StartsWith("Unity", StringComparison.OrdinalIgnoreCase) ||
            comm.Contains("Unity Main", StringComparison.OrdinalIgnoreCase))
        {
            return "game";
        }

        return "process";
    }

    internal static string BuildDisplayName(string comm, string exeName)
    {
        if (string.IsNullOrEmpty(exeName))
            return comm;

        // Unity sets the main process comm to "Unity Main Thread" (truncated to 15 chars);
        // other runtimes truncate comm too. Prefer the real executable basename when comm is
        // truncated or not a single identifier, keeping comm visible as an alias in the UI.
        if (comm.Contains(' ') ||
            (comm.Length >= 15 &&
             exeName.StartsWith(comm, StringComparison.OrdinalIgnoreCase) &&
             exeName.Length > comm.Length))
        {
            return exeName;
        }

        return comm;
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
        string? operationId,
        ScanScope scope = ScanScope.AllReadable)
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
                cts.Token,
                scope);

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

    public JsonObject MultiScan(
        int pid,
        IReadOnlyList<SmartScanCandidate> candidates,
        int maxResults,
        string? operationId,
        ScanScope scope = ScanScope.AllReadable)
    {
        if (candidates.Count == 0)
            throw new BridgeException("Provide at least one scan candidate.");
        if (candidates.Count > 16)
            throw new BridgeException("Too many scan candidates (max 16).");

        string opId = CreateOperation(operationId, out CancellationTokenSource cts);
        var totalStopwatch = Stopwatch.StartNew();
        var createdSessions = new List<string>(candidates.Count);
        var groups = new JsonArray();

        try
        {
            ProcessSession session = ProcessSession.Open(pid);
            foreach (SmartScanCandidate candidate in candidates)
            {
                cts.Token.ThrowIfCancellationRequested();
                string sessionId = Guid.NewGuid().ToString("N");
                var stopwatch = Stopwatch.StartNew();
                ScanSessionState state;
                try
                {
                    state = _engine.StartScan(
                        session,
                        sessionId,
                        candidate.ValueType,
                        candidate.Value,
                        maxResults,
                        progress => EmitProgress("smart", opId, sessionId, progress, candidate.Label),
                        cts.Token,
                        scope);
                }
                catch (ArgumentException ex)
                {
                    throw new BridgeException($"Invalid candidate '{candidate.Label}' ({candidate.ValueType} {candidate.Value}): {ex.Message}");
                }

                stopwatch.Stop();
                lock (_gate)
                {
                    _sessions[sessionId] = state;
                }
                createdSessions.Add(sessionId);

                JsonObject group = BuildScanResponse(state, opId, stopwatch.Elapsed);
                group["label"] = candidate.Label;
                groups.Add(group);
            }

            totalStopwatch.Stop();
            return new JsonObject
            {
                ["operationId"] = opId,
                ["pid"] = pid,
                ["elapsedMs"] = Math.Round(totalStopwatch.Elapsed.TotalMilliseconds, 2),
                ["groups"] = groups,
            };
        }
        catch (OperationCanceledException)
        {
            ReleaseSessions(createdSessions);
            throw new BridgeException("Scan canceled.");
        }
        catch
        {
            ReleaseSessions(createdSessions);
            throw;
        }
        finally
        {
            EndOperation(opId, cts);
        }
    }

    private void ReleaseSessions(IReadOnlyList<string> sessionIds)
    {
        if (sessionIds.Count == 0)
            return;
        lock (_gate)
        {
            foreach (string sessionId in sessionIds)
                _sessions.Remove(sessionId);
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

    public JsonObject RefreshValues(string sessionId, string? operationId)
    {
        ScanSessionState state = GetSession(sessionId);
        string opId = CreateOperation(operationId, out CancellationTokenSource cts);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            lock (state.SyncRoot)
            {
                ProcessSession session = ProcessSession.Open(state.Pid);
                ScanRefreshResult result = _engine.RefreshValues(
                    session,
                    state,
                    progress => EmitProgress("refresh", opId, sessionId, progress),
                    cts.Token);

                stopwatch.Stop();
                JsonObject response = BuildScanResponse(state, opId, stopwatch.Elapsed);
                response["changedCount"] = result.ChangedCount;
                response["unreadableCount"] = result.UnreadableCount;
                return response;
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

    public JsonObject UndoRefine(string sessionId)
    {
        ScanSessionState state = GetSession(sessionId);
        lock (state.SyncRoot)
        {
            if (!_engine.UndoRefine(state))
                throw new BridgeException("Nothing to undo: this scan session has no refine history.");

            JsonObject response = BuildScanResponse(state, "", TimeSpan.Zero);
            response["undone"] = true;
            return response;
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

    public JsonObject PointerScan(int pid, string targetAddressText, int maxDepth, int maxResults, string? operationId)
    {
        long targetAddress = ParseAddress(targetAddressText);
        string opId = CreateOperation(operationId, out CancellationTokenSource cts);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            ProcessSession session = ProcessSession.Open(pid);
            PointerScanResult result = _pointerScanner.Scan(
                session,
                targetAddress,
                maxDepth,
                maxResults,
                progress => EmitProgress("pointer", opId, "", progress),
                cts.Token);

            stopwatch.Stop();
            var chains = new JsonArray();
            foreach (PointerChain chain in result.Chains)
            {
                var addresses = new JsonArray();
                foreach (long address in chain.Addresses)
                    addresses.Add($"0x{address:X}");

                long baseAddress = chain.Addresses.Count > 0 ? chain.Addresses[0] : targetAddress;
                MemoryRegion? baseRegion = session.Regions.FirstOrDefault(
                    region => region.Start <= baseAddress && baseAddress < region.End);

                chains.Add(new JsonObject
                {
                    ["depth"] = chain.Depth,
                    ["addresses"] = addresses,
                    ["target"] = $"0x{result.TargetAddress:X}",
                    ["baseRegion"] = baseRegion?.Path ?? "",
                });
            }

            return new JsonObject
            {
                ["operationId"] = opId,
                ["pid"] = pid,
                ["targetAddress"] = $"0x{targetAddress:X}",
                ["maxDepth"] = maxDepth,
                ["chainCount"] = result.Chains.Count,
                ["scannedBytes"] = result.BytesScanned,
                ["elapsedMs"] = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2),
                ["chains"] = chains,
            };
        }
        catch (OperationCanceledException)
        {
            throw new BridgeException("Pointer scan canceled.");
        }
        finally
        {
            EndOperation(opId, cts);
        }
    }

    public JsonObject SaveSnapshot(string sessionId, string? label)
    {
        ScanSessionState state = GetSession(sessionId);
        if (!ValueCodec.IsNumericType(state.ValueType))
            throw new BridgeException("Snapshots/diff currently support numeric scan sessions only.");

        lock (state.SyncRoot)
        {
            ProcessSession session = ProcessSession.Open(state.Pid);
            int width = ValueCodec.NumericWidth(state.ValueType);
            byte[] scratch = new byte[width];
            var entries = new List<SnapshotEntry>(state.Hits.Count);
            int unreadable = 0;
            int firstReadError = 0;

            foreach (ScanHit hit in state.Hits)
            {
                if (session.TryReadMemory(hit.Address, scratch, out int bytesRead, out int errno) &&
                    bytesRead >= width)
                {
                    entries.Add(new SnapshotEntry(hit.Address, ValueCodec.ReadRaw(scratch, width)));
                }
                else
                {
                    unreadable++;
                    if (errno != 0 && firstReadError == 0)
                        firstReadError = errno;
                }
            }

            if (entries.Count == 0 && state.Hits.Count > 0 && firstReadError is 1 or 13 or 3)
                throw new BridgeException(ProcessSession.DescribeMemoryAccessError(state.Pid, firstReadError));

            string cleanLabel = string.IsNullOrWhiteSpace(label)
                ? $"snapshot {DateTime.Now:HH:mm:ss}"
                : label.Trim();
            if (cleanLabel.Length > 80)
                cleanLabel = cleanLabel[..80];

            string id = $"snap-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
            string path = Path.Combine(StoragePaths.SnapshotsDirectory, id + ".gbs");
            DateTimeOffset savedAt = DateTimeOffset.UtcNow;
            SnapshotStore.Save(path, new ScanSnapshot
            {
                Label = cleanLabel,
                Pid = state.Pid,
                ValueType = state.ValueType,
                SavedAt = savedAt,
                Entries = entries,
            });

            JsonObject snapshot = SnapshotInfoJson(id, cleanLabel, state.Pid, state.ValueType, savedAt, entries.Count);
            snapshot["unreadableCount"] = unreadable;
            return new JsonObject
            {
                ["saved"] = true,
                ["snapshot"] = snapshot,
            };
        }
    }

    public JsonObject ListSnapshots()
    {
        var snapshots = new List<(DateTimeOffset SavedAt, JsonObject Json)>();
        string directory = StoragePaths.SnapshotsDirectory;
        if (Directory.Exists(directory))
        {
            foreach (string path in Directory.EnumerateFiles(directory, "*.gbs"))
            {
                try
                {
                    ScanSnapshot snapshot = SnapshotStore.Load(path);
                    string id = Path.GetFileNameWithoutExtension(path);
                    snapshots.Add((snapshot.SavedAt, SnapshotInfoJson(
                        id, snapshot.Label, snapshot.Pid, snapshot.ValueType, snapshot.SavedAt, snapshot.Entries.Count)));
                }
                catch (Exception)
                {
                    // Skip corrupt/unreadable snapshot files in the listing.
                }
            }
        }

        snapshots.Sort(static (left, right) => right.SavedAt.CompareTo(left.SavedAt));
        var array = new JsonArray();
        foreach ((_, JsonObject json) in snapshots)
            array.Add(json);
        return new JsonObject { ["snapshots"] = array };
    }

    public JsonObject DiffSnapshots(string olderId, string newerId)
    {
        string idA = NormalizeSnapshotIdOrThrow(olderId);
        string idB = NormalizeSnapshotIdOrThrow(newerId);
        string pathA = Path.Combine(StoragePaths.SnapshotsDirectory, idA + ".gbs");
        string pathB = Path.Combine(StoragePaths.SnapshotsDirectory, idB + ".gbs");
        if (!File.Exists(pathA))
            throw new BridgeException($"Unknown snapshot '{idA}'.");
        if (!File.Exists(pathB))
            throw new BridgeException($"Unknown snapshot '{idB}'.");

        ScanSnapshot older;
        ScanSnapshot newer;
        try
        {
            older = SnapshotStore.Load(pathA);
            newer = SnapshotStore.Load(pathB);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FileNotFoundException)
        {
            throw new BridgeException($"Could not read snapshot: {ex.Message}");
        }

        SnapshotDiff diff;
        try
        {
            diff = SnapshotStore.Diff(older, newer);
        }
        catch (InvalidOperationException ex)
        {
            throw new BridgeException(ex.Message);
        }

        const int previewLimit = 500;
        var changed = new JsonArray();
        foreach (SnapshotChange change in diff.Changed.Take(previewLimit))
        {
            changed.Add(new JsonObject
            {
                ["address"] = $"0x{change.Address:X}",
                ["oldValue"] = ValueCodec.FormatNumeric(older.ValueType, change.OldRaw),
                ["newValue"] = ValueCodec.FormatNumeric(older.ValueType, change.NewRaw),
            });
        }

        var added = new JsonArray();
        foreach (SnapshotEntry entry in diff.Added.Take(previewLimit))
        {
            added.Add(new JsonObject
            {
                ["address"] = $"0x{entry.Address:X}",
                ["value"] = ValueCodec.FormatNumeric(older.ValueType, entry.RawValue),
            });
        }

        var removed = new JsonArray();
        foreach (SnapshotEntry entry in diff.Removed.Take(previewLimit))
        {
            removed.Add(new JsonObject
            {
                ["address"] = $"0x{entry.Address:X}",
                ["value"] = ValueCodec.FormatNumeric(older.ValueType, entry.RawValue),
            });
        }

        return new JsonObject
        {
            ["a"] = SnapshotInfoJson(idA, older.Label, older.Pid, older.ValueType, older.SavedAt, older.Entries.Count),
            ["b"] = SnapshotInfoJson(idB, newer.Label, newer.Pid, newer.ValueType, newer.SavedAt, newer.Entries.Count),
            ["valueType"] = older.ValueType.ToString(),
            ["changedCount"] = diff.Changed.Count,
            ["addedCount"] = diff.Added.Count,
            ["removedCount"] = diff.Removed.Count,
            ["previewLimit"] = previewLimit,
            ["changed"] = changed,
            ["added"] = added,
            ["removed"] = removed,
        };
    }

    public JsonObject DeleteSnapshot(string id)
    {
        string cleanId = NormalizeSnapshotIdOrThrow(id);
        string path = Path.Combine(StoragePaths.SnapshotsDirectory, cleanId + ".gbs");
        bool deleted = File.Exists(path);
        if (deleted)
            File.Delete(path);
        return new JsonObject { ["deleted"] = deleted };
    }

    private static JsonObject SnapshotInfoJson(
        string id,
        string label,
        int pid,
        ScanValueType valueType,
        DateTimeOffset savedAt,
        int entryCount) => new()
    {
        ["id"] = id,
        ["label"] = label,
        ["pid"] = pid,
        ["valueType"] = valueType.ToString(),
        ["savedAtUtc"] = savedAt.ToString("O"),
        ["entryCount"] = entryCount,
    };

    private static string NormalizeSnapshotIdOrThrow(string id)
    {
        try
        {
            return StoragePaths.NormalizeSnapshotId(id);
        }
        catch (ArgumentException ex)
        {
            throw new BridgeException(ex.Message);
        }
    }

    private static long ParseAddress(string text)
    {
        string value = (text ?? "").Trim();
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

    private static void EmitProgress(
        string kind,
        string operationId,
        string sessionId,
        ScanProgress progress,
        string? label = null)
    {
        var payload = new JsonObject
        {
            ["kind"] = kind,
            ["operationId"] = operationId,
            ["sessionId"] = sessionId,
            ["workDone"] = progress.WorkDone,
            ["workTotal"] = progress.WorkTotal,
            ["hitCount"] = progress.HitCount,
        };
        if (!string.IsNullOrEmpty(label))
            payload["label"] = label;
        BridgeRuntime.Emit("scanner.progress", payload);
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
            ["scope"] = state.Scope.ToString(),
            ["maxResults"] = state.MaxResults,
            ["historyDepth"] = state.HistoryDepth,
            ["hitCount"] = state.Hits.Count,
            ["truncated"] = state.Truncated,
            ["initialTruncated"] = state.InitialTruncated,
            ["elapsedMs"] = Math.Round(elapsed.TotalMilliseconds, 2),
            ["previewLimit"] = PreviewLimit,
            ["hits"] = hits,
        };
    }

    private static JsonObject HitToJson(ScanSessionState state, ScanHit hit) => new()
    {
        ["address"] = $"0x{hit.Address:X}",
        ["region"] = RegionLabel(state.Regions, hit.Address),
        ["value"] = FormatHitValue(state, hit),
    };

    private static string RegionLabel(IReadOnlyList<MemoryRegion> regions, long address)
    {
        int low = 0;
        int high = regions.Count - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            MemoryRegion region = regions[mid];
            if (address < region.Start)
            {
                high = mid - 1;
            }
            else if (address >= region.End)
            {
                low = mid + 1;
            }
            else
            {
                return string.IsNullOrEmpty(region.Path)
                    ? $"anon ({region.Permissions})"
                    : region.Path;
            }
        }

        return "";
    }

    private static string FormatHitValue(ScanSessionState state, ScanHit hit)
    {
        if (ValueCodec.IsNumericType(state.ValueType))
            return ValueCodec.FormatNumeric(state.ValueType, hit.RawValue);
        return state.ValueText;
    }
}
