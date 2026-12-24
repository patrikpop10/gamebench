using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

/// <summary>
/// Live watchlist: add numeric addresses, edit values with an undo journal, freeze values
/// (background write loop), and persist/restore tables as local JSON files under StoragePaths.
/// </summary>
internal sealed class WatchService : IDisposable
{
    private const int MaxUndo = 200;

    private sealed class LinkedMethod
    {
        public string AssemblyName = "";
        public string AssemblyPath = "";
        public string TypeName = "";
        public string TypeToken = "";
        public string MethodToken = "";
        public string Signature = "";
    }

    private sealed class WatchItem
    {
        public string Id = "";
        public int Pid;
        public long Address;
        public ScanValueType ValueType;
        public string Notes = "";
        public ulong CurrentRaw;
        public ulong? FrozenRaw;
        public string? LastError;
        public LinkedMethod? LinkedMethod;
    }

    private sealed class UndoEntry
    {
        public string WatchId = "";
        public int Pid;
        public long Address;
        public ScanValueType ValueType;
        public ulong OldRaw;
        public ulong NewRaw;
        public DateTimeOffset At;
    }

    private readonly object _gate = new();
    private readonly List<WatchItem> _items = [];
    private readonly List<UndoEntry> _undo = [];
    private readonly Dictionary<int, ProcessSession> _sessions = [];
    private readonly Timer _freezeTimer;
    private bool _disposed;

    public WatchService()
    {
        _freezeTimer = new Timer(static state => ((WatchService)state!).FreezeTick(), this, 150, 50);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _freezeTimer.Dispose();
    }

    public JsonObject List()
    {
        lock (_gate)
        {
            return BuildResponse();
        }
    }

    public JsonObject Add(int pid, long address, ScanValueType valueType, string? notes)
    {
        if (!ValueCodec.IsNumericType(valueType))
            throw new BridgeException($"Watchlist editing supports numeric value types only (got {valueType}).");
        if (address <= 0)
            throw new BridgeException("Address must be positive.");

        lock (_gate)
        {
            WatchItem? existing = _items.FirstOrDefault(item => item.Pid == pid && item.Address == address);
            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(notes))
                    existing.Notes = notes.Trim();
                return BuildResponse(existing);
            }

            ProcessSession? session = GetOrOpenSession(pid, out string? sessionError);
            if (session is null)
                throw new BridgeException(sessionError ?? $"Process {pid} is not available.");

            var item = new WatchItem
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Pid = pid,
                Address = address,
                ValueType = valueType,
                Notes = notes?.Trim() ?? "",
            };

            if (!TryReadWatchValue(session, item, out ulong raw, out string? readError))
            {
                InvalidateSession(pid);
                throw new BridgeException(readError ?? $"Could not read value at 0x{address:X}.");
            }

            item.CurrentRaw = raw;
            _items.Add(item);
            return BuildResponse(item);
        }
    }

    public JsonObject SetValue(string id, string valueText)
    {
        lock (_gate)
        {
            WatchItem item = FindItem(id);
            ulong newRaw;
            try
            {
                newRaw = ValueCodec.ParseNumeric(item.ValueType, valueText);
            }
            catch (ArgumentException ex)
            {
                throw new BridgeException(ex.Message);
            }

            ProcessSession? session = GetOrOpenSession(item.Pid, out string? sessionError);
            if (session is null)
                throw new BridgeException(sessionError ?? $"Process {item.Pid} is not available.");

            if (!TryReadWatchValue(session, item, out ulong oldRaw, out string? readError))
            {
                InvalidateSession(item.Pid);
                throw new BridgeException(readError ?? $"Could not read value at 0x{item.Address:X}.");
            }

            try
            {
                session.WriteMemory(item.Address, ValueCodec.NumericToBytes(item.ValueType, newRaw));
            }
            catch (IOException ex)
            {
                InvalidateSession(item.Pid);
                throw new BridgeException($"Could not write value at 0x{item.Address:X}: {ex.Message}");
            }

            if (oldRaw != newRaw)
            {
                _undo.Add(new UndoEntry
                {
                    WatchId = item.Id,
                    Pid = item.Pid,
                    Address = item.Address,
                    ValueType = item.ValueType,
                    OldRaw = oldRaw,
                    NewRaw = newRaw,
                    At = DateTimeOffset.UtcNow,
                });
                if (_undo.Count > MaxUndo)
                    _undo.RemoveRange(0, _undo.Count - MaxUndo);
            }

            item.CurrentRaw = newRaw;
            if (item.FrozenRaw.HasValue)
                item.FrozenRaw = newRaw;
            item.LastError = null;
            return BuildResponse(item);
        }
    }

    public JsonObject Freeze(string id, bool enabled, string? valueText)
    {
        lock (_gate)
        {
            WatchItem item = FindItem(id);
            if (!enabled)
            {
                item.FrozenRaw = null;
                RefreshItem(item);
                return BuildResponse(item);
            }

            ulong frozenRaw;
            if (string.IsNullOrWhiteSpace(valueText))
            {
                frozenRaw = item.CurrentRaw;
            }
            else
            {
                try
                {
                    frozenRaw = ValueCodec.ParseNumeric(item.ValueType, valueText);
                }
                catch (ArgumentException ex)
                {
                    throw new BridgeException(ex.Message);
                }
            }

            ProcessSession? session = GetOrOpenSession(item.Pid, out string? sessionError);
            if (session is null)
                throw new BridgeException(sessionError ?? $"Process {item.Pid} is not available.");

            try
            {
                session.WriteMemory(item.Address, ValueCodec.NumericToBytes(item.ValueType, frozenRaw));
            }
            catch (IOException ex)
            {
                InvalidateSession(item.Pid);
                throw new BridgeException($"Could not freeze value at 0x{item.Address:X}: {ex.Message}");
            }

            item.FrozenRaw = frozenRaw;
            item.CurrentRaw = frozenRaw;
            item.LastError = null;
            return BuildResponse(item);
        }
    }

    public JsonObject Undo(string? id)
    {
        lock (_gate)
        {
            int index = -1;
            if (string.IsNullOrEmpty(id))
            {
                if (_undo.Count > 0)
                    index = _undo.Count - 1;
            }
            else
            {
                for (int i = _undo.Count - 1; i >= 0; i--)
                {
                    if (_undo[i].WatchId == id)
                    {
                        index = i;
                        break;
                    }
                }
            }

            if (index < 0)
            {
                JsonObject none = BuildResponse();
                none["undone"] = false;
                return none;
            }

            UndoEntry entry = _undo[index];
            ProcessSession? session = GetOrOpenSession(entry.Pid, out string? sessionError);
            if (session is null)
                throw new BridgeException(sessionError ?? $"Process {entry.Pid} is not available.");

            try
            {
                session.WriteMemory(entry.Address, ValueCodec.NumericToBytes(entry.ValueType, entry.OldRaw));
            }
            catch (IOException ex)
            {
                InvalidateSession(entry.Pid);
                throw new BridgeException($"Could not restore value at 0x{entry.Address:X}: {ex.Message}");
            }

            _undo.RemoveAt(index);
            WatchItem? item = _items.FirstOrDefault(watch => watch.Id == entry.WatchId);
            if (item is not null)
            {
                item.CurrentRaw = entry.OldRaw;
                item.FrozenRaw = null; // keep a restored value from being overwritten by freeze
                item.LastError = null;
            }

            JsonObject response = BuildResponse(item);
            response["undone"] = true;
            response["address"] = $"0x{entry.Address:X}";
            response["restoredValue"] = ValueCodec.FormatNumeric(entry.ValueType, entry.OldRaw);
            return response;
        }
    }

    public JsonObject Remove(string id)
    {
        lock (_gate)
        {
            int removedCount = _items.RemoveAll(item => item.Id == id);
            _undo.RemoveAll(entry => entry.WatchId == id);
            JsonObject response = BuildResponse();
            response["removed"] = removedCount > 0;
            return response;
        }
    }

    public JsonObject SetNotes(string id, string? notes)
    {
        lock (_gate)
        {
            WatchItem item = FindItem(id);
            item.Notes = (notes ?? "").Trim();
            return BuildResponse(item);
        }
    }

    public JsonObject LinkMethod(
        string id,
        string assemblyName,
        string? assemblyPath,
        string typeName,
        string typeToken,
        string methodToken,
        string signature)
    {
        lock (_gate)
        {
            WatchItem item = FindItem(id);
            item.LinkedMethod = new LinkedMethod
            {
                AssemblyName = assemblyName.Trim(),
                AssemblyPath = (assemblyPath ?? "").Trim(),
                TypeName = typeName.Trim(),
                TypeToken = typeToken.Trim(),
                MethodToken = methodToken.Trim(),
                Signature = signature.Trim(),
            };
            return BuildResponse(item);
        }
    }

    public JsonObject UnlinkMethod(string id)
    {
        lock (_gate)
        {
            WatchItem item = FindItem(id);
            item.LinkedMethod = null;
            return BuildResponse(item);
        }
    }

    public JsonObject Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            _undo.Clear();
            return BuildResponse();
        }
    }

    public JsonObject ListTables()
    {
        var names = new List<string>();
        string directory = StoragePaths.TablesDirectory;
        if (Directory.Exists(directory))
        {
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
                names.Add(Path.GetFileNameWithoutExtension(path));
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        var array = new JsonArray();
        foreach (string name in names)
            array.Add(name);
        return new JsonObject { ["tables"] = array };
    }

    public JsonObject SaveTable(string name)
    {
        string cleanName = NormalizeTableNameOrThrow(name);
        string directory = StoragePaths.TablesDirectory;
        Directory.CreateDirectory(directory);
        string filePath = Path.Combine(directory, cleanName + ".json");

        lock (_gate)
        {
            var entries = new JsonArray();
            foreach (WatchItem item in _items)
            {
                entries.Add(new JsonObject
                {
                    ["pid"] = item.Pid,
                    ["address"] = $"0x{item.Address:X}",
                    ["valueType"] = item.ValueType.ToString(),
                    ["notes"] = item.Notes,
                    ["value"] = ValueCodec.FormatNumeric(item.ValueType, item.CurrentRaw),
                    ["frozen"] = item.FrozenRaw.HasValue,
                    ["frozenValue"] = item.FrozenRaw is ulong frozen
                        ? ValueCodec.FormatNumeric(item.ValueType, frozen)
                        : null,
                    ["linkedMethod"] = item.LinkedMethod is null ? null : LinkedMethodJson(item.LinkedMethod),
                });
            }

            var document = new JsonObject
            {
                ["version"] = 1,
                ["name"] = cleanName,
                ["savedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["entries"] = entries,
            };
            string json = document.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            string tempPath = Path.Combine(directory, $".{cleanName}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // best-effort temp cleanup
                }
                throw;
            }
        }

        return new JsonObject
        {
            ["saved"] = true,
            ["name"] = cleanName,
            ["tables"] = ListTables()["tables"]?.DeepClone(),
        };
    }

    public JsonObject LoadTable(string name, int? pidOverride)
    {
        string cleanName = NormalizeTableNameOrThrow(name);
        string filePath = Path.Combine(StoragePaths.TablesDirectory, cleanName + ".json");
        if (!File.Exists(filePath))
            throw new BridgeException($"Saved table '{cleanName}' was not found.");

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(File.ReadAllText(filePath));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
        {
            throw new BridgeException($"Could not read table '{cleanName}': {ex.Message}");
        }

        if (parsed is not JsonObject document || document["entries"] is not JsonArray entriesArray)
            throw new BridgeException($"Saved table '{cleanName}' is malformed.");
        if (document["version"]?.GetValue<int>() != 1)
            throw new BridgeException($"Saved table '{cleanName}' has an unsupported version.");

        var loaded = new List<WatchItem>();
        foreach (JsonNode? node in entriesArray)
        {
            if (node is not JsonObject entry)
                throw new BridgeException($"Saved table '{cleanName}' has a malformed entry.");

            try
            {
                int savedPid = entry["pid"]?.GetValue<int>() ?? 0;
                int pid = pidOverride ?? savedPid;
                if (pid <= 0)
                    throw new BridgeException($"Saved table '{cleanName}' has no valid pid.");
                long address = ParseAddress(entry["address"]?.GetValue<string>() ?? "");
                var valueType = Enum.Parse<ScanValueType>(entry["valueType"]?.GetValue<string>() ?? "", ignoreCase: true);
                if (!ValueCodec.IsNumericType(valueType))
                    throw new BridgeException($"Saved table '{cleanName}' has non-numeric type {valueType}.");
                string notes = entry["notes"]?.GetValue<string>() ?? "";

                ulong currentRaw = 0;
                string? valueText = entry["value"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(valueText))
                    currentRaw = ValueCodec.ParseNumeric(valueType, valueText);

                ulong? frozenRaw = null;
                string? frozenText = entry["frozenValue"]?.GetValue<string>();
                if (entry["frozen"]?.GetValue<bool>() == true && !string.IsNullOrWhiteSpace(frozenText))
                    frozenRaw = ValueCodec.ParseNumeric(valueType, frozenText);

                LinkedMethod? linkedMethod = null;
                if (entry["linkedMethod"] is JsonObject linkedObject)
                {
                    linkedMethod = new LinkedMethod
                    {
                        AssemblyName = linkedObject["assemblyName"]?.GetValue<string>() ?? "",
                        AssemblyPath = linkedObject["assemblyPath"]?.GetValue<string>() ?? "",
                        TypeName = linkedObject["typeName"]?.GetValue<string>() ?? "",
                        TypeToken = linkedObject["typeToken"]?.GetValue<string>() ?? "",
                        MethodToken = linkedObject["methodToken"]?.GetValue<string>() ?? "",
                        Signature = linkedObject["signature"]?.GetValue<string>() ?? "",
                    };
                }

                loaded.Add(new WatchItem
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Pid = pid,
                    Address = address,
                    ValueType = valueType,
                    Notes = notes,
                    CurrentRaw = currentRaw,
                    FrozenRaw = frozenRaw,
                    LinkedMethod = linkedMethod,
                });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
            {
                throw new BridgeException($"Saved table '{cleanName}' has an invalid entry: {ex.Message}");
            }
        }

        lock (_gate)
        {
            _items.Clear();
            _undo.Clear();
            _items.AddRange(loaded);
            foreach (WatchItem item in _items)
                RefreshItem(item);

            JsonObject response = BuildResponse();
            response["loaded"] = true;
            response["name"] = cleanName;
            return response;
        }
    }

    public JsonObject DeleteTable(string name)
    {
        string cleanName = NormalizeTableNameOrThrow(name);
        string filePath = Path.Combine(StoragePaths.TablesDirectory, cleanName + ".json");
        bool deleted = File.Exists(filePath);
        if (deleted)
            File.Delete(filePath);

        JsonObject response = new()
        {
            ["deleted"] = deleted,
            ["tables"] = ListTables()["tables"]?.DeepClone(),
        };
        return response;
    }

    private static string NormalizeTableNameOrThrow(string? name)
    {
        try
        {
            return StoragePaths.NormalizeTableName(name);
        }
        catch (ArgumentException ex)
        {
            throw new BridgeException(ex.Message);
        }
    }

    private static long ParseAddress(string text)
    {
        string value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            value = value[2..];
        if (value.Length == 0 ||
            !long.TryParse(value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out long address) ||
            address <= 0)
        {
            throw new ArgumentException($"Invalid hex address '{text}'.");
        }
        return address;
    }

    private void FreezeTick()
    {
        if (_disposed)
            return;

        try
        {
            lock (_gate)
            {
                foreach (WatchItem item in _items)
                {
                    if (item.FrozenRaw is not ulong raw)
                        continue;

                    ProcessSession? session = GetOrOpenSession(item.Pid, out string? sessionError);
                    if (session is null)
                    {
                        item.LastError = sessionError;
                        continue;
                    }

                    try
                    {
                        if (session.TryWriteMemory(item.Address, ValueCodec.NumericToBytes(item.ValueType, raw), out _))
                        {
                            item.CurrentRaw = raw;
                            item.LastError = null;
                        }
                        else
                        {
                            item.LastError = $"Freeze write failed at 0x{item.Address:X}.";
                            InvalidateSession(item.Pid);
                        }
                    }
                    catch (Exception ex)
                    {
                        item.LastError = ex.Message;
                        InvalidateSession(item.Pid);
                    }
                }
            }
        }
        catch
        {
            // Never let a timer callback take down the backend process.
        }
    }

    private JsonObject BuildResponse(WatchItem? highlight = null)
    {
        var watches = new JsonArray();
        foreach (WatchItem item in _items)
        {
            RefreshItem(item);
            watches.Add(ItemToJson(item));
        }

        JsonObject response = new()
        {
            ["watches"] = watches,
            ["undoCount"] = _undo.Count,
        };
        if (highlight is not null)
            response["watch"] = ItemToJson(highlight);
        return response;
    }

    private void RefreshItem(WatchItem item)
    {
        ProcessSession? session = GetOrOpenSession(item.Pid, out string? sessionError);
        if (session is null)
        {
            item.LastError = sessionError;
            return;
        }

        if (TryReadWatchValue(session, item, out ulong raw, out string? readError))
        {
            item.CurrentRaw = raw;
            item.LastError = null;
        }
        else
        {
            item.LastError = readError;
            InvalidateSession(item.Pid);
        }
    }

    private JsonObject ItemToJson(WatchItem item)
    {
        JsonObject json = new()
        {
            ["id"] = item.Id,
            ["pid"] = item.Pid,
            ["address"] = $"0x{item.Address:X}",
            ["valueType"] = item.ValueType.ToString(),
            ["value"] = ValueCodec.FormatNumeric(item.ValueType, item.CurrentRaw),
            ["frozen"] = item.FrozenRaw.HasValue,
            ["frozenValue"] = item.FrozenRaw is ulong frozen
                ? ValueCodec.FormatNumeric(item.ValueType, frozen)
                : null,
            ["notes"] = item.Notes,
            ["error"] = item.LastError,
        };
        json["linkedMethod"] = item.LinkedMethod is null ? null : LinkedMethodJson(item.LinkedMethod);
        return json;
    }

    private static JsonObject LinkedMethodJson(LinkedMethod link) => new()
    {
        ["assemblyName"] = link.AssemblyName,
        ["assemblyPath"] = link.AssemblyPath,
        ["typeName"] = link.TypeName,
        ["typeToken"] = link.TypeToken,
        ["methodToken"] = link.MethodToken,
        ["signature"] = link.Signature,
    };

    private WatchItem FindItem(string id) =>
        _items.FirstOrDefault(item => item.Id == id)
            ?? throw new BridgeException($"Unknown watch item '{id}'.");

    private ProcessSession? GetOrOpenSession(int pid, out string? error)
    {
        if (_sessions.TryGetValue(pid, out ProcessSession? existing))
        {
            error = null;
            return existing;
        }

        try
        {
            ProcessSession session = ProcessSession.Open(pid);
            _sessions[pid] = session;
            error = null;
            return session;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private void InvalidateSession(int pid) => _sessions.Remove(pid);

    private static bool TryReadWatchValue(
        ProcessSession session,
        WatchItem item,
        out ulong raw,
        out string? error)
    {
        Span<byte> buffer = stackalloc byte[8];
        int width = ValueCodec.NumericWidth(item.ValueType);
        raw = 0;
        error = null;

        if (session.TryReadMemory(item.Address, buffer[..width], out int bytesRead, out int errno) &&
            bytesRead >= width)
        {
            raw = ValueCodec.ReadRaw(buffer[..width], width);
            return true;
        }

        error = errno != 0
            ? ProcessSession.DescribeMemoryAccessError(item.Pid, errno)
            : $"Could not read {width} bytes at 0x{item.Address:X} from process {item.Pid}.";
        return false;
    }
}
