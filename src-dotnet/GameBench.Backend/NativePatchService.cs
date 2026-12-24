using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

/// <summary>
/// Native byte-patch workflow: tiny assembler/hex payloads, on-disk ELF patching with backups and an
/// append-only journal, live ptrace process-memory patching, hash-guarded revert, and patch listing.
/// </summary>
internal sealed class NativePatchService
{
    private const int MaxPatchBytes = 4096;
    private readonly object _gate = new();

    public JsonObject Assemble(string source, ulong address)
    {
        AssemblyResult result = X64Assembler.Assemble(source, address);
        return new JsonObject
        {
            ["success"] = result.Success,
            ["bytesHex"] = Convert.ToHexString(result.Bytes).ToLowerInvariant(),
            ["length"] = result.Bytes.Length,
            ["error"] = result.Error,
        };
    }

    public JsonObject ApplyElfPatch(string path, ulong address, string source, bool assembler, string? note)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new BridgeException("ELF path is required.");
        string fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath))
            throw new BridgeException($"ELF file not found: {fullPath}");
        byte[] patchBytes = ResolvePatchBytes(source, assembler, address);

        long fileOffset;
        string location;
        try
        {
            using ElfBinary elf = ElfBinary.Open(fullPath);
            if (!elf.TryMapExecutableFileOffset(address, patchBytes.Length, out fileOffset, out location))
                throw new BridgeException($"Address 0x{address:X} (+{patchBytes.Length} bytes) is not inside an executable ELF section/segment.");
        }
        catch (BridgeException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new BridgeException($"Could not read ELF '{fullPath}': {ex.Message}");
        }

        byte[] originalFile;
        try
        {
            originalFile = File.ReadAllBytes(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BridgeException($"Could not read ELF '{fullPath}': {ex.Message}");
        }
        if (fileOffset < 0 || fileOffset + patchBytes.Length > originalFile.Length)
            throw new BridgeException("Mapped ELF patch offset is outside the file.");
        byte[] originalBytes = originalFile.AsSpan((int)fileOffset, patchBytes.Length).ToArray();
        if (originalBytes.AsSpan().SequenceEqual(patchBytes))
            throw new BridgeException("Patch bytes are identical to the existing bytes; nothing to apply.");
        byte[] patchedFile = (byte[])originalFile.Clone();
        patchBytes.CopyTo(patchedFile, (int)fileOffset);

        string patchId = Guid.NewGuid().ToString("N")[..12];
        DateTimeOffset appliedAt = DateTimeOffset.UtcNow;
        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        string backupsDir = Path.Combine(patchesDir, "native-backups");
        Directory.CreateDirectory(backupsDir);
        string backupPath = Path.Combine(backupsDir, patchId + "-" + Path.GetFileName(fullPath));
        string originalSha = Sha256(originalBytes);
        string patchedSha = Sha256(patchBytes);
        string originalFileSha = Sha256(originalFile);
        string patchedFileSha = Sha256(patchedFile);

        lock (_gate)
        {
            WriteAtomic(backupPath, originalFile);
            WriteAtomic(fullPath, patchedFile);
            JsonObject record = new()
            {
                ["kind"] = "elf-apply",
                ["id"] = patchId,
                ["appliedAtUtc"] = appliedAt.ToString("O"),
                ["filePath"] = fullPath,
                ["section"] = location,
                ["fileOffset"] = fileOffset,
                ["address"] = $"0x{address:X}",
                ["originalBytesHex"] = Convert.ToHexString(originalBytes).ToLowerInvariant(),
                ["patchedBytesHex"] = Convert.ToHexString(patchBytes).ToLowerInvariant(),
                ["backupPath"] = backupPath,
                ["originalSha256"] = originalSha,
                ["patchedSha256"] = patchedSha,
                ["originalFileSha256"] = originalFileSha,
                ["patchedFileSha256"] = patchedFileSha,
                ["note"] = CleanNote(note),
            };
            try
            {
                AppendJournal(patchesDir, record);
            }
            catch
            {
                WriteAtomic(fullPath, originalFile);
                throw;
            }
            return RecordJson(record, active: true, revertedAtUtc: null, target: "elf");
        }
    }

    public JsonObject RevertElfPatch(string patchId)
    {
        if (string.IsNullOrWhiteSpace(patchId))
            throw new BridgeException("Patch id is required.");
        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        lock (_gate)
        {
            JsonObject active = FindActive(patchId, "elf");
            string filePath = active["filePath"]?.GetValue<string>() ?? "";
            string backupPath = active["backupPath"]?.GetValue<string>() ?? "";
            if (!File.Exists(filePath))
                throw new BridgeException($"Target ELF is missing: {filePath}");
            if (!File.Exists(backupPath))
                throw new BridgeException($"Backup file for patch '{patchId}' is missing: {backupPath}");
            byte[] backupBytes = File.ReadAllBytes(backupPath);
            string expectedBackup = active["originalFileSha256"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrEmpty(expectedBackup) &&
                !string.Equals(Sha256(backupBytes), expectedBackup, StringComparison.OrdinalIgnoreCase))
            {
                throw new BridgeException($"Backup for patch '{patchId}' does not match the recorded original hash; refusing to restore.");
            }
            byte[] current = File.ReadAllBytes(filePath);
            string expectedPatched = active["patchedFileSha256"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrEmpty(expectedPatched) &&
                !string.Equals(Sha256(current), expectedPatched, StringComparison.OrdinalIgnoreCase))
            {
                throw new BridgeException($"Cannot revert patch '{patchId}': '{filePath}' changed after this patch (revert newer patches first).");
            }
            WriteAtomic(filePath, backupBytes);
            DateTimeOffset revertedAt = DateTimeOffset.UtcNow;
            AppendJournal(patchesDir, new JsonObject
            {
                ["kind"] = "elf-revert",
                ["patchId"] = patchId,
                ["revertedAtUtc"] = revertedAt.ToString("O"),
                ["filePath"] = filePath,
            });
            return new JsonObject
            {
                ["reverted"] = true,
                ["patchId"] = patchId,
                ["target"] = "elf",
                ["filePath"] = filePath,
                ["backupPath"] = backupPath,
                ["restoredSha256"] = Sha256(backupBytes),
                ["revertedAtUtc"] = revertedAt.ToString("O"),
            };
        }
    }

    public JsonObject ApplyProcessPatch(int pid, ulong address, string source, bool assembler, string? note)
    {
        if (pid <= 0)
            throw new BridgeException("Process id must be positive.");
        if (address == 0)
            throw new BridgeException("Address must be greater than zero.");
        byte[] patchBytes = ResolvePatchBytes(source, assembler, address);
        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        lock (_gate)
        {
            byte[] originalBytes;
            var debugger = AttachOrThrow(pid);
            try
            {
                originalBytes = debugger.ReadBytes(address, patchBytes.Length);
                if (originalBytes.AsSpan().SequenceEqual(patchBytes))
                    throw new BridgeException("Patch bytes are identical to the existing bytes; nothing to apply.");
                debugger.WriteBytes(address, patchBytes);
            }
            catch (BridgeException)
            {
                TryDetach(debugger);
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                TryDetach(debugger);
                throw new BridgeException($"Could not patch process {pid} memory at 0x{address:X}: {ex.Message}");
            }
            TryDetach(debugger);

            string patchId = Guid.NewGuid().ToString("N")[..12];
            DateTimeOffset appliedAt = DateTimeOffset.UtcNow;
            string originalSha = Sha256(originalBytes);
            string patchedSha = Sha256(patchBytes);
            JsonObject record = new()
            {
                ["kind"] = "proc-apply",
                ["id"] = patchId,
                ["appliedAtUtc"] = appliedAt.ToString("O"),
                ["pid"] = pid,
                ["address"] = $"0x{address:X}",
                ["originalBytesHex"] = Convert.ToHexString(originalBytes).ToLowerInvariant(),
                ["patchedBytesHex"] = Convert.ToHexString(patchBytes).ToLowerInvariant(),
                ["originalSha256"] = originalSha,
                ["patchedSha256"] = patchedSha,
                ["note"] = CleanNote(note),
            };
            try
            {
                AppendJournal(patchesDir, record);
            }
            catch
            {
                var undo = AttachOrThrow(pid);
                try { undo.WriteBytes(address, originalBytes); }
                finally { TryDetach(undo); }
                throw;
            }
            return RecordJson(record, active: true, revertedAtUtc: null, target: "process");
        }
    }

    public JsonObject RevertProcessPatch(string patchId)
    {
        if (string.IsNullOrWhiteSpace(patchId))
            throw new BridgeException("Patch id is required.");
        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        lock (_gate)
        {
            JsonObject active = FindActive(patchId, "process");
            int pid = active["pid"]?.GetValue<int>() ?? 0;
            string addressText = active["address"]?.GetValue<string>() ?? "0x0";
            if (!ulong.TryParse(addressText.Replace("0x", "", StringComparison.OrdinalIgnoreCase),
                    System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out ulong address))
            {
                throw new BridgeException($"Patch '{patchId}' has an invalid address record.");
            }
            byte[] originalBytes;
            try
            {
                originalBytes = Convert.FromHexString(active["originalBytesHex"]?.GetValue<string>() ?? "");
            }
            catch (FormatException)
            {
                throw new BridgeException($"Patch '{patchId}' has an invalid original-bytes record.");
            }
            byte[] patchedBytes = Convert.FromHexString(active["patchedBytesHex"]?.GetValue<string>() ?? "");
            if (!Directory.Exists($"/proc/{pid}"))
                throw new BridgeException($"Process {pid} no longer exists; process memory patch '{patchId}' is gone with it.");

            var debugger = AttachOrThrow(pid);
            try
            {
                byte[] current = debugger.ReadBytes(address, originalBytes.Length);
                if (!current.AsSpan().SequenceEqual(patchedBytes))
                    throw new BridgeException($"Cannot revert process patch '{patchId}': memory at 0x{address:X} was modified after this patch.");
                debugger.WriteBytes(address, originalBytes);
            }
            catch (BridgeException)
            {
                TryDetach(debugger);
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                TryDetach(debugger);
                throw new BridgeException($"Could not revert process patch '{patchId}': {ex.Message}");
            }
            TryDetach(debugger);

            DateTimeOffset revertedAt = DateTimeOffset.UtcNow;
            AppendJournal(patchesDir, new JsonObject
            {
                ["kind"] = "proc-revert",
                ["patchId"] = patchId,
                ["revertedAtUtc"] = revertedAt.ToString("O"),
                ["pid"] = pid,
                ["address"] = $"0x{address:X}",
            });
            return new JsonObject
            {
                ["reverted"] = true,
                ["patchId"] = patchId,
                ["target"] = "process",
                ["pid"] = pid,
                ["address"] = $"0x{address:X}",
                ["revertedAtUtc"] = revertedAt.ToString("O"),
            };
        }
    }

    public JsonObject ApplyPePatch(string path, ulong address, string source, bool assembler, string? note)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new BridgeException("PE path is required.");
        string fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath))
            throw new BridgeException($"PE file not found: {fullPath}");
        byte[] patchBytes = ResolvePatchBytes(source, assembler, address);
        long fileOffset;
        string location;
        try
        {
            using PeBinary pe = PeBinary.Open(fullPath);
            if (!pe.TryMapExecutableFileOffset(address, patchBytes.Length, out fileOffset, out location))
                throw new BridgeException($"Address 0x{address:X} (+{patchBytes.Length} bytes) is not inside an executable PE section.");
        }
        catch (BridgeException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new BridgeException($"Could not read PE '{fullPath}': {ex.Message}");
        }

        byte[] originalFile = File.ReadAllBytes(fullPath);
        if (fileOffset < 0 || fileOffset + patchBytes.Length > originalFile.Length)
            throw new BridgeException("Mapped PE patch offset is outside the file.");
        byte[] originalBytes = originalFile.AsSpan((int)fileOffset, patchBytes.Length).ToArray();
        if (originalBytes.AsSpan().SequenceEqual(patchBytes))
            throw new BridgeException("Patch bytes are identical to the existing bytes; nothing to apply.");
        byte[] patchedFile = (byte[])originalFile.Clone();
        patchBytes.CopyTo(patchedFile, (int)fileOffset);
        string patchId = Guid.NewGuid().ToString("N")[..12];
        DateTimeOffset appliedAt = DateTimeOffset.UtcNow;
        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        string backupsDir = Path.Combine(patchesDir, "native-backups");
        Directory.CreateDirectory(backupsDir);
        string backupPath = Path.Combine(backupsDir, patchId + "-" + Path.GetFileName(fullPath));
        string originalFileSha = Sha256(originalFile);
        string patchedFileSha = Sha256(patchedFile);
        lock (_gate)
        {
            WriteAtomic(backupPath, originalFile);
            WriteAtomic(fullPath, patchedFile);
            JsonObject record = new()
            {
                ["kind"] = "pe-apply",
                ["id"] = patchId,
                ["appliedAtUtc"] = appliedAt.ToString("O"),
                ["filePath"] = fullPath,
                ["section"] = location,
                ["fileOffset"] = fileOffset,
                ["address"] = $"0x{address:X}",
                ["originalBytesHex"] = Convert.ToHexString(originalBytes).ToLowerInvariant(),
                ["patchedBytesHex"] = Convert.ToHexString(patchBytes).ToLowerInvariant(),
                ["backupPath"] = backupPath,
                ["originalSha256"] = Sha256(originalBytes),
                ["patchedSha256"] = Sha256(patchBytes),
                ["originalFileSha256"] = originalFileSha,
                ["patchedFileSha256"] = patchedFileSha,
                ["note"] = CleanNote(note),
            };
            try { AppendJournal(patchesDir, record); }
            catch
            {
                WriteAtomic(fullPath, originalFile);
                throw;
            }
            return RecordJson(record, active: true, revertedAtUtc: null, target: "pe");
        }
    }

    public JsonObject RevertPePatch(string patchId)
    {
        if (string.IsNullOrWhiteSpace(patchId))
            throw new BridgeException("Patch id is required.");
        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        lock (_gate)
        {
            JsonObject active = FindActive(patchId, "pe");
            string filePath = active["filePath"]?.GetValue<string>() ?? "";
            string backupPath = active["backupPath"]?.GetValue<string>() ?? "";
            if (!File.Exists(filePath))
                throw new BridgeException($"Target PE is missing: {filePath}");
            if (!File.Exists(backupPath))
                throw new BridgeException($"Backup file for patch '{patchId}' is missing: {backupPath}");
            byte[] backupBytes = File.ReadAllBytes(backupPath);
            string expectedBackup = active["originalFileSha256"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrEmpty(expectedBackup) &&
                !string.Equals(Sha256(backupBytes), expectedBackup, StringComparison.OrdinalIgnoreCase))
            {
                throw new BridgeException($"Backup for patch '{patchId}' does not match the recorded original hash; refusing to restore.");
            }
            byte[] current = File.ReadAllBytes(filePath);
            string expectedPatched = active["patchedFileSha256"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrEmpty(expectedPatched) &&
                !string.Equals(Sha256(current), expectedPatched, StringComparison.OrdinalIgnoreCase))
            {
                throw new BridgeException($"Cannot revert patch '{patchId}': '{filePath}' changed after this patch (revert newer patches first).");
            }
            WriteAtomic(filePath, backupBytes);
            DateTimeOffset revertedAt = DateTimeOffset.UtcNow;
            AppendJournal(patchesDir, new JsonObject
            {
                ["kind"] = "pe-revert",
                ["patchId"] = patchId,
                ["revertedAtUtc"] = revertedAt.ToString("O"),
                ["filePath"] = filePath,
            });
            return new JsonObject
            {
                ["reverted"] = true,
                ["patchId"] = patchId,
                ["target"] = "pe",
                ["filePath"] = filePath,
                ["backupPath"] = backupPath,
                ["restoredSha256"] = Sha256(backupBytes),
                ["revertedAtUtc"] = revertedAt.ToString("O"),
            };
        }
    }

    public JsonObject ListPatches(string? filePath)
    {
        string? filterPath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        JsonArray patches = LoadPatches(out _);
        var filtered = new JsonArray();
        foreach (JsonNode? node in patches)
        {
            if (node is not JsonObject record)
                continue;
            string? target = record["target"]?.GetValue<string>();
            if (filterPath is not null && target is "elf" or "pe" &&
                !string.Equals(record["filePath"]?.GetValue<string>(), filterPath, StringComparison.Ordinal))
                continue;
            filtered.Add(record.DeepClone());
        }
        return new JsonObject { ["patches"] = filtered };
    }

    private JsonObject FindActive(string patchId, string target)
    {
        JsonArray patches = LoadPatches(out _);
        foreach (JsonNode? node in patches)
        {
            if (node is JsonObject record &&
                record["id"]?.GetValue<string>() == patchId &&
                record["target"]?.GetValue<string>() == target &&
                record["active"]?.GetValue<bool>() == true)
            {
                return record;
            }
        }
        throw new BridgeException($"Unknown or already reverted {target} patch '{patchId}'.");
    }

    private static JsonArray LoadPatches(out List<string> corruptLines)
    {
        string journalPath = Path.Combine(StoragePaths.DataRoot, "patches", "native-journal.jsonl");
        var patches = new List<JsonObject>();
        var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        corruptLines = [];
        if (!File.Exists(journalPath))
            return new JsonArray();
        int lineNumber = 0;
        foreach (string line in File.ReadLines(journalPath))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            JsonObject? record;
            try
            {
                record = JsonNode.Parse(line) as JsonObject;
            }
            catch
            {
                corruptLines.Add($"line {lineNumber}");
                continue;
            }
            if (record is null)
            {
                corruptLines.Add($"line {lineNumber}");
                continue;
            }
            string kind = record["kind"]?.GetValue<string>() ?? "";
            if (kind is "elf-apply" or "pe-apply" or "proc-apply")
            {
                string id = record["id"]?.GetValue<string>() ?? "";
                if (id.Length == 0)
                    continue;
                string target = kind == "elf-apply" ? "elf" : kind == "pe-apply" ? "pe" : "process";
                JsonObject entry = RecordJson(record, active: true, revertedAtUtc: null, target);
                byId[id] = entry;
                patches.Add(entry);
            }
            else if (kind is "elf-revert" or "pe-revert" or "proc-revert")
            {
                string patchId = record["patchId"]?.GetValue<string>() ?? "";
                if (byId.TryGetValue(patchId, out JsonObject? entry))
                {
                    entry["active"] = false;
                    entry["revertedAtUtc"] = record["revertedAtUtc"]?.DeepClone();
                }
            }
        }
        var result = new JsonArray();
        foreach (JsonObject entry in patches.AsEnumerable().Reverse())
            result.Add(entry);
        return result;
    }

    private static JsonObject RecordJson(JsonObject source, bool active, JsonNode? revertedAtUtc, string target) => new()
    {
        ["id"] = source["id"]?.DeepClone(),
        ["target"] = target,
        ["active"] = active,
        ["appliedAtUtc"] = source["appliedAtUtc"]?.DeepClone(),
        ["revertedAtUtc"] = revertedAtUtc?.DeepClone(),
        ["filePath"] = source["filePath"]?.DeepClone(),
        ["pid"] = source["pid"]?.DeepClone(),
        ["address"] = source["address"]?.DeepClone(),
        ["section"] = source["section"]?.DeepClone(),
        ["originalBytesHex"] = source["originalBytesHex"]?.DeepClone(),
        ["patchedBytesHex"] = source["patchedBytesHex"]?.DeepClone(),
        ["backupPath"] = source["backupPath"]?.DeepClone(),
        ["note"] = source["note"]?.DeepClone(),
    };

    private static byte[] ResolvePatchBytes(string source, bool assembler, ulong address)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new BridgeException("Patch source is empty.");
        byte[] bytes;
        if (assembler)
        {
            AssemblyResult result = X64Assembler.Assemble(source, address);
            if (!result.Success)
                throw new BridgeException($"Assembly failed: {result.Error}");
            bytes = result.Bytes;
        }
        else if (!X64Assembler.TryParseHexBytes(source, out bytes, out string error))
        {
            throw new BridgeException(error);
        }
        if (bytes.Length == 0 || bytes.Length > MaxPatchBytes)
            throw new BridgeException($"Patch must be between 1 and {MaxPatchBytes} bytes (got {bytes.Length}).");
        return bytes;
    }

    private static string CleanNote(string? note) => string.IsNullOrWhiteSpace(note) ? "" : note.Trim();

    private static PtraceDebugger AttachOrThrow(int pid)
    {
        try
        {
            return PtraceDebugger.Attach(pid);
        }
        catch (IOException ex)
        {
            throw new BridgeException(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            throw new BridgeException(ex.Message);
        }
    }

    private static void TryDetach(PtraceDebugger debugger)
    {
        try { debugger.Detach(); }
        catch { /* best effort */ }
        try { debugger.Dispose(); }
        catch { /* best effort */ }
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        UnixFileMode? preserveMode = null;
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists(path))
                preserveMode = File.GetUnixFileMode(path);
            File.WriteAllBytes(temp, bytes);
            if (preserveMode.HasValue && OperatingSystem.IsLinux())
                File.SetUnixFileMode(temp, preserveMode.Value);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch { /* best effort */ }
            throw;
        }
    }

    private static void AppendJournal(string patchesDir, JsonObject record)
    {
        Directory.CreateDirectory(patchesDir);
        string journalPath = Path.Combine(patchesDir, "native-journal.jsonl");
        string line = record.ToJsonString() + "\n";
        using var stream = new FileStream(journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }
}
