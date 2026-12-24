using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal sealed class NativeService
{
    private sealed record LoadedNative(string Id, NativeBinary Binary);

    private readonly object _gate = new();
    private readonly Dictionary<string, LoadedNative> _binaries = new(StringComparer.Ordinal);
    private int _nextId;

    public JsonObject Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new BridgeException("Native ELF path is required.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BridgeException($"Invalid native binary path: {ex.Message}");
        }

        if (Directory.Exists(fullPath))
            throw new BridgeException("Path is a directory; select a native ELF executable or shared object.");
        if (!File.Exists(fullPath))
            throw new BridgeException($"Native binary not found: {fullPath}");

        NativeBinary binary;
        try
        {
            binary = NativeBinary.Open(fullPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException)
        {
            throw new BridgeException($"Could not open native ELF binary: {ex.Message}");
        }

        string id;
        lock (_gate)
        {
            _nextId++;
            id = $"nat-{_nextId}";
            _binaries[id] = new LoadedNative(id, binary);
        }

        return new JsonObject
        {
            ["binaryId"] = id,
            ["info"] = InfoJson(binary),
        };
    }

    private static JsonObject InfoJson(NativeBinary binary)
    {
        NativeBinaryInfo info = binary.Info;
        var imports = new JsonArray();
        foreach (NativeImportInfo import in binary.Imports)
        {
            imports.Add(new JsonObject
            {
                ["name"] = import.Name,
                ["gotAddress"] = $"0x{import.GotAddress:X}",
                ["stubAddress"] = import.StubAddress == 0 ? "" : $"0x{import.StubAddress:X}",
            });
        }

        var sections = new JsonArray();
        foreach (NativeSectionInfo section in binary.Sections.Take(64))
        {
            sections.Add(new JsonObject
            {
                ["name"] = section.Name,
                ["type"] = section.Type,
                ["flags"] = $"0x{section.Flags:X}",
                ["address"] = $"0x{section.Address:X}",
                ["size"] = section.Size,
            });
        }

        return new JsonObject
        {
            ["path"] = info.Path,
            ["fileName"] = info.FileName,
            ["elfType"] = info.ElfType,
            ["machine"] = info.Machine,
            ["entryPoint"] = $"0x{info.EntryPoint:X}",
            ["sectionCount"] = info.SectionCount,
            ["segmentCount"] = info.SegmentCount,
            ["symbolCount"] = info.SymbolCount,
            ["functionCount"] = info.FunctionCount,
            ["analyzedFunctionCount"] = info.AnalyzedFunctionCount,
            ["functionListTruncated"] = info.FunctionListTruncated,
            ["importCount"] = info.ImportCount,
            ["relocationCount"] = info.RelocationCount,
            ["stringCount"] = info.StringCount,
            ["imports"] = imports,
            ["sections"] = sections,
        };
    }

    public JsonObject Functions(string binaryId, string? filter, int offset, int limit)
    {
        lock (_gate)
        {
            NativeBinary binary = Get(binaryId);
            int total = binary.CountFunctions(filter);
            var functions = new JsonArray();
            foreach (NativeFunctionSummary function in binary.GetFunctions(filter, offset, limit))
            {
                functions.Add(new JsonObject
                {
                    ["address"] = $"0x{function.Address:X}",
                    ["name"] = function.Name,
                    ["size"] = function.Size,
                    ["source"] = function.Source,
                    ["isExported"] = function.IsExported,
                });
            }

            return new JsonObject
            {
                ["total"] = total,
                ["offset"] = offset,
                ["limit"] = limit,
                ["functions"] = functions,
            };
        }
    }

    public JsonObject Function(string binaryId, ulong address)
    {
        lock (_gate)
        {
            NativeBinary binary = Get(binaryId);
            NativeFunctionDetail detail;
            try
            {
                detail = binary.GetFunction(address);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                throw new BridgeException(ex.Message);
            }

            var blocks = new JsonArray();
            foreach (NativeBasicBlockRecord block in detail.Blocks)
            {
                var successors = new JsonArray();
                foreach (ulong successor in block.Successors)
                    successors.Add($"0x{successor:X}");
                blocks.Add(new JsonObject
                {
                    ["start"] = $"0x{block.Start:X}",
                    ["end"] = $"0x{block.End:X}",
                    ["successors"] = successors,
                    ["isReturn"] = block.IsReturn,
                    ["hasUnsupported"] = block.HasUnsupported,
                    ["instructionCount"] = block.InstructionCount,
                });
            }

            var instructions = new JsonArray();
            foreach (NativeInstructionRecord instruction in detail.Instructions)
            {
                instructions.Add(new JsonObject
                {
                    ["address"] = $"0x{instruction.Address:X}",
                    ["length"] = instruction.Length,
                    ["bytes"] = instruction.BytesHex,
                    ["mnemonic"] = instruction.Mnemonic,
                    ["operands"] = instruction.Operands,
                    ["text"] = instruction.Text,
                    ["unsupported"] = instruction.Unsupported,
                    ["annotation"] = instruction.Annotation,
                });
            }

            JsonArray references = XrefsJson(detail.References);
            JsonArray callers = XrefsJson(detail.Callers);
            var calls = new JsonArray();
            foreach (string call in detail.Calls)
                calls.Add(call);
            var strings = new JsonArray();
            foreach (string value in detail.StringsReferenced)
                strings.Add(value);

            return new JsonObject
            {
                ["address"] = $"0x{detail.Address:X}",
                ["name"] = detail.Name,
                ["size"] = detail.Size,
                ["source"] = detail.Source,
                ["isExported"] = detail.IsExported,
                ["fullySupported"] = detail.FullySupported,
                ["unsupportedCount"] = detail.UnsupportedCount,
                ["pseudoC"] = detail.PseudoC,
                ["assembly"] = detail.Assembly,
                ["calls"] = calls,
                ["stringsReferenced"] = strings,
                ["blocks"] = blocks,
                ["references"] = references,
                ["callers"] = callers,
                ["instructions"] = instructions,
            };
        }
    }

    private static JsonArray XrefsJson(IReadOnlyList<NativeXrefRecord> xrefs)
    {
        var array = new JsonArray();
        foreach (NativeXrefRecord xref in xrefs)
        {
            array.Add(new JsonObject
            {
                ["fromAddress"] = $"0x{xref.FromAddress:X}",
                ["fromFunction"] = xref.FromFunction,
                ["toAddress"] = $"0x{xref.ToAddress:X}",
                ["kind"] = xref.Kind,
                ["targetLabel"] = xref.TargetLabel,
            });
        }
        return array;
    }

    public JsonObject Strings(string binaryId, string? filter, int offset, int limit)
    {
        lock (_gate)
        {
            NativeBinary binary = Get(binaryId);
            int total = binary.CountStrings(filter);
            var strings = new JsonArray();
            foreach (NativeStringInfo item in binary.GetStrings(filter, offset, limit))
            {
                strings.Add(new JsonObject
                {
                    ["address"] = $"0x{item.Address:X}",
                    ["value"] = item.Value,
                });
            }
            return new JsonObject
            {
                ["total"] = total,
                ["offset"] = offset,
                ["limit"] = limit,
                ["strings"] = strings,
            };
        }
    }

    public JsonObject Close(string binaryId)
    {
        LoadedNative? removed;
        lock (_gate)
        {
            if (_binaries.Remove(binaryId, out removed))
            {
                removed.Binary.Dispose();
                return new JsonObject { ["closed"] = true };
            }
        }
        return new JsonObject { ["closed"] = false };
    }

    private NativeBinary Get(string binaryId)
    {
        lock (_gate)
        {
            return _binaries.TryGetValue(binaryId, out LoadedNative? loaded)
                ? loaded.Binary
                : throw new BridgeException($"Unknown native binary '{binaryId}'.");
        }
    }
}
