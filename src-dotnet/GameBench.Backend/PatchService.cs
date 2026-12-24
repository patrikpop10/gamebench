using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using GameBench.Compiler;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

/// <summary>
/// Managed edit/compile/apply workflow: Roslyn compile preview, method body patching via
/// Mono.Cecil, backup + append-only JSONL journal, atomic replace, revert, and reload of
/// the decompiler's mapped assembly.
/// </summary>
internal sealed class PatchService
{
    private readonly DecompilerService _decompiler;
    private readonly object _gate = new();

    public PatchService(DecompilerService decompiler)
    {
        _decompiler = decompiler;
    }

    public JsonObject PreviewCompile(string assemblyId, int methodToken, string source)
    {
        ManagedAssembly assembly = _decompiler.GetAssemblyForPatch(assemblyId);
        CompilationResult result = CSharpMethodCompiler.Compile(assembly, methodToken, source);
        return new JsonObject
        {
            ["success"] = result.Success,
            ["diagnostics"] = DiagnosticsJson(result.Diagnostics),
        };
    }

    public JsonObject ApplyPatch(string assemblyId, int methodToken, string source, string? note)
    {
        ManagedAssembly assembly = _decompiler.GetAssemblyForPatch(assemblyId);
        string assemblyPath = assembly.Info.Path;

        ManagedTypeDetail typeDetail;
        ManagedMethodInfo methodInfo;
        try
        {
            int typeToken = assembly.GetDeclaringTypeToken(methodToken);
            typeDetail = assembly.GetTypeDetail(typeToken);
            methodInfo = assembly.GetMethodInfoByToken(methodToken);
        }
        catch (Exception ex)
        {
            throw new BridgeException($"Could not read method metadata for patch: {ex.Message}");
        }

        CompilationResult compile = CSharpMethodCompiler.Compile(assembly, methodToken, source);
        if (!compile.Success || compile.CompiledAssembly is null)
        {
            return new JsonObject
            {
                ["success"] = false,
                ["diagnostics"] = DiagnosticsJson(compile.Diagnostics),
            };
        }

        byte[] originalBytes;
        try
        {
            originalBytes = File.ReadAllBytes(assemblyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BridgeException($"Could not read target assembly '{assemblyPath}': {ex.Message}");
        }

        byte[] patchedBytes;
        try
        {
            patchedBytes = MethodBodyPatcher.Patch(originalBytes, assembly, methodToken, compile.CompiledAssembly);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return new JsonObject
            {
                ["success"] = false,
                ["diagnostics"] = DiagnosticsJson(
                [
                    new CompileDiagnostic("Error", "GBPATCH007", $"Patch failed: {ex.Message}", 0, 0),
                ]),
            };
        }

        string patchId = Guid.NewGuid().ToString("N")[..12];
        DateTimeOffset appliedAt = DateTimeOffset.UtcNow;
        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        string backupsDir = Path.Combine(patchesDir, "backups");
        Directory.CreateDirectory(backupsDir);
        string backupPath = Path.Combine(backupsDir, patchId + "-" + Path.GetFileName(assemblyPath));

        string originalSha = Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant();
        string patchedSha = Convert.ToHexString(SHA256.HashData(patchedBytes)).ToLowerInvariant();

        lock (_gate)
        {
            WriteAtomic(backupPath, originalBytes);
            WriteAtomic(assemblyPath, patchedBytes);

            JsonObject record = new()
            {
                ["kind"] = "apply",
                ["id"] = patchId,
                ["appliedAtUtc"] = appliedAt.ToString("O"),
                ["assemblyPath"] = assemblyPath,
                ["typeName"] = typeDetail.FullName,
                ["methodToken"] = $"0x{methodToken:X8}",
                ["methodSignature"] = methodInfo.Signature,
                ["backupPath"] = backupPath,
                ["originalSha256"] = originalSha,
                ["patchedSha256"] = patchedSha,
                ["note"] = string.IsNullOrWhiteSpace(note) ? "" : note.Trim(),
            };

            try
            {
                AppendJournal(patchesDir, record);
            }
            catch
            {
                // Restore original if journaling failed so disk/journal stay consistent.
                WriteAtomic(assemblyPath, originalBytes);
                throw;
            }
        }

        bool reloaded = _decompiler.ReloadAssembly(assemblyId);

        JsonObject patch = new()
        {
            ["id"] = patchId,
            ["active"] = true,
            ["appliedAtUtc"] = appliedAt.ToString("O"),
            ["revertedAtUtc"] = null,
            ["assemblyPath"] = assemblyPath,
            ["typeName"] = typeDetail.FullName,
            ["methodToken"] = $"0x{methodToken:X8}",
            ["methodSignature"] = methodInfo.Signature,
            ["backupPath"] = backupPath,
            ["originalSha256"] = originalSha,
            ["patchedSha256"] = patchedSha,
            ["note"] = string.IsNullOrWhiteSpace(note) ? "" : note.Trim(),
        };

        return new JsonObject
        {
            ["success"] = true,
            ["diagnostics"] = DiagnosticsJson(compile.Diagnostics),
            ["patch"] = patch,
            ["reloaded"] = reloaded,
            ["restartRequired"] = true,
        };
    }

    public JsonObject ListPatches(string? assemblyId)
    {
        string? filterPath = null;
        if (!string.IsNullOrWhiteSpace(assemblyId))
        {
            filterPath = _decompiler.GetAssemblyPath(assemblyId);
            if (filterPath is null)
                throw new BridgeException($"Unknown assembly id '{assemblyId}'.");
        }

        string journalPath = Path.Combine(StoragePaths.DataRoot, "patches", "journal.jsonl");
        var patches = new List<JsonObject>();
        var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        if (File.Exists(journalPath))
        {
            foreach (string line in File.ReadLines(journalPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                JsonObject? record;
                try
                {
                    record = JsonNode.Parse(line) as JsonObject;
                }
                catch
                {
                    continue;
                }
                if (record is null)
                    continue;

                string kind = record["kind"]?.GetValue<string>() ?? "";
                if (kind == "apply")
                {
                    string id = record["id"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrEmpty(id))
                        continue;
                    JsonObject entry = new()
                    {
                        ["id"] = id,
                        ["active"] = true,
                        ["appliedAtUtc"] = record["appliedAtUtc"]?.DeepClone(),
                        ["revertedAtUtc"] = null,
                        ["assemblyPath"] = record["assemblyPath"]?.DeepClone(),
                        ["typeName"] = record["typeName"]?.DeepClone(),
                        ["methodToken"] = record["methodToken"]?.DeepClone(),
                        ["methodSignature"] = record["methodSignature"]?.DeepClone(),
                        ["backupPath"] = record["backupPath"]?.DeepClone(),
                        ["originalSha256"] = record["originalSha256"]?.DeepClone(),
                        ["patchedSha256"] = record["patchedSha256"]?.DeepClone(),
                        ["note"] = record["note"]?.DeepClone(),
                    };
                    byId[id] = entry;
                    patches.Add(entry);
                }
                else if (kind == "revert")
                {
                    string patchId = record["patchId"]?.GetValue<string>() ?? "";
                    if (byId.TryGetValue(patchId, out JsonObject? entry))
                    {
                        entry["active"] = false;
                        entry["revertedAtUtc"] = record["revertedAtUtc"]?.DeepClone();
                    }
                }
            }
        }

        var filtered = new JsonArray();
        foreach (JsonObject entry in patches.AsEnumerable().Reverse())
        {
            string? entryPath = entry["assemblyPath"]?.GetValue<string>();
            if (filterPath is not null && !string.Equals(entryPath, filterPath, StringComparison.Ordinal))
                continue;
            filtered.Add(entry.DeepClone());
        }

        return new JsonObject { ["patches"] = filtered };
    }

    public JsonObject RevertPatch(string patchId)
    {
        if (string.IsNullOrWhiteSpace(patchId))
            throw new BridgeException("Patch id is required.");

        string patchesDir = Path.Combine(StoragePaths.DataRoot, "patches");
        JsonObject? active = null;
        if (Directory.Exists(patchesDir))
        {
            JsonObject listing = ListPatches(null);
            foreach (JsonNode? node in listing["patches"]!.AsArray())
            {
                if (node is JsonObject entry &&
                    entry["id"]?.GetValue<string>() == patchId &&
                    entry["active"]?.GetValue<bool>() == true)
                {
                    active = entry;
                    break;
                }
            }
        }

        if (active is null)
            throw new BridgeException($"Unknown or already reverted patch '{patchId}'.");

        string assemblyPath = active["assemblyPath"]?.GetValue<string>() ?? "";
        string backupPath = active["backupPath"]?.GetValue<string>() ?? "";
        string expectedCurrentSha = active["patchedSha256"]?.GetValue<string>() ?? "";
        string expectedOriginalSha = active["originalSha256"]?.GetValue<string>() ?? "";
        if (!File.Exists(backupPath))
            throw new BridgeException($"Backup file for patch '{patchId}' is missing: {backupPath}");
        if (!File.Exists(assemblyPath))
            throw new BridgeException($"Target assembly is missing: {assemblyPath}");

        byte[] backupBytes = File.ReadAllBytes(backupPath);
        string backupSha = Convert.ToHexString(SHA256.HashData(backupBytes)).ToLowerInvariant();
        if (!string.IsNullOrEmpty(expectedOriginalSha) &&
            !string.Equals(backupSha, expectedOriginalSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new BridgeException($"Backup for patch '{patchId}' does not match its recorded original hash; refusing to restore.");
        }

        string currentSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))).ToLowerInvariant();
        if (!string.IsNullOrEmpty(expectedCurrentSha) &&
            !string.Equals(currentSha, expectedCurrentSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new BridgeException(
                $"Cannot revert patch '{patchId}': '{assemblyPath}' was modified after this patch (revert newer patches first).");
        }

        lock (_gate)
        {
            WriteAtomic(assemblyPath, backupBytes);
            AppendJournal(patchesDir, new JsonObject
            {
                ["kind"] = "revert",
                ["patchId"] = patchId,
                ["revertedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["assemblyPath"] = assemblyPath,
            });
        }

        IReadOnlyList<string> reloaded = _decompiler.ReloadAssembliesForPath(assemblyPath);
        string restoredSha = Convert.ToHexString(SHA256.HashData(backupBytes)).ToLowerInvariant();
        return new JsonObject
        {
            ["reverted"] = true,
            ["patchId"] = patchId,
            ["assemblyPath"] = assemblyPath,
            ["backupPath"] = backupPath,
            ["restoredSha256"] = restoredSha,
            ["reloadedAssemblyIds"] = new JsonArray(reloaded.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()),
        };
    }

    private static JsonArray DiagnosticsJson(IReadOnlyList<CompileDiagnostic> diagnostics)
    {
        var array = new JsonArray();
        foreach (CompileDiagnostic diagnostic in diagnostics)
        {
            array.Add(new JsonObject
            {
                ["severity"] = diagnostic.Severity,
                ["id"] = diagnostic.Id,
                ["message"] = diagnostic.Message,
                ["line"] = diagnostic.Line,
                ["column"] = diagnostic.Column,
            });
        }
        return array;
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch
            {
                // best effort cleanup
            }
            throw;
        }
    }

    private static void AppendJournal(string patchesDir, JsonObject record)
    {
        Directory.CreateDirectory(patchesDir);
        string journalPath = Path.Combine(patchesDir, "journal.jsonl");
        string line = record.ToJsonString() + "\n";
        using var stream = new FileStream(journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }
}
