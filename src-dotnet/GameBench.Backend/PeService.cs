using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal sealed class PeService
{
    private sealed record LoadedPe(string Id, PeBinary Binary);
    private readonly object _gate = new();
    private readonly Dictionary<string, LoadedPe> _binaries = new(StringComparer.Ordinal);
    private int _nextId;

    public JsonObject Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new BridgeException("PE path is required.");
        string fullPath = Path.GetFullPath(path.Trim());
        if (Directory.Exists(fullPath))
            throw new BridgeException("Path is a directory; select a PE .exe/.dll file.");
        if (!File.Exists(fullPath))
            throw new BridgeException($"PE file not found: {fullPath}");
        PeBinary binary;
        try
        {
            binary = PeBinary.Open(fullPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException)
        {
            throw new BridgeException($"Could not open PE binary: {ex.Message}");
        }
        string id;
        lock (_gate)
        {
            _nextId++;
            id = $"pe-{_nextId}";
            _binaries[id] = new LoadedPe(id, binary);
        }

        PeBinaryInfo info = binary.Info;
        var sections = new JsonArray();
        foreach (PeSectionInfo section in binary.Sections)
        {
            sections.Add(new JsonObject
            {
                ["name"] = section.Name,
                ["virtualAddress"] = $"0x{section.VirtualAddress:X}",
                ["virtualSize"] = section.VirtualSize,
                ["rawPointer"] = section.RawPointer,
                ["rawSize"] = section.RawSize,
                ["executable"] = section.Executable,
                ["writable"] = section.Writable,
                ["characteristics"] = $"0x{section.Characteristics:X8}",
            });
        }
        var imports = new JsonArray();
        foreach (PeImportInfo import in binary.Imports)
        {
            imports.Add(new JsonObject
            {
                ["dll"] = import.Dll,
                ["name"] = import.Name,
                ["iatRva"] = $"0x{import.IatRva:X}",
                ["iatVa"] = $"0x{import.IatVa:X}",
            });
        }
        var exports = new JsonArray();
        foreach (PeExportInfo export in binary.Exports)
        {
            exports.Add(new JsonObject
            {
                ["name"] = export.Name,
                ["ordinal"] = export.Ordinal,
                ["rva"] = $"0x{export.Rva:X}",
                ["va"] = $"0x{export.Va:X}",
                ["forwarder"] = export.Forwarder,
            });
        }
        var strings = new JsonArray();
        foreach (PeStringInfo item in binary.Strings.Take(500))
        {
            strings.Add(new JsonObject { ["va"] = $"0x{item.Va:X}", ["value"] = item.Value });
        }
        var entryInstructions = new JsonArray();
        foreach (PeEntryInstructionInfo ins in binary.DecodeEntry(64))
        {
            entryInstructions.Add(new JsonObject
            {
                ["address"] = $"0x{ins.Address:X}",
                ["length"] = ins.Length,
                ["bytes"] = ins.BytesHex,
                ["text"] = ins.Text,
                ["unsupported"] = ins.Unsupported,
            });
        }

        return new JsonObject
        {
            ["peId"] = id,
            ["info"] = new JsonObject
            {
                ["path"] = info.Path,
                ["fileName"] = info.FileName,
                ["format"] = info.Format,
                ["machine"] = info.Machine,
                ["imageBase"] = $"0x{info.ImageBase:X}",
                ["entryPointRva"] = $"0x{info.EntryPointRva:X}",
                ["entryPointVa"] = $"0x{info.EntryPointVa:X}",
                ["sizeOfImage"] = info.SizeOfImage,
                ["sectionCount"] = info.SectionCount,
                ["importCount"] = info.ImportCount,
                ["exportCount"] = info.ExportCount,
                ["stringCount"] = info.StringCount,
                ["fileSize"] = info.FileSize,
                ["sections"] = sections,
                ["imports"] = imports,
                ["exports"] = exports,
                ["strings"] = strings,
                ["entryInstructions"] = entryInstructions,
            },
        };
    }

    public JsonObject Close(string peId)
    {
        lock (_gate)
        {
            if (_binaries.Remove(peId, out LoadedPe? removed))
            {
                removed.Binary.Dispose();
                return new JsonObject { ["closed"] = true };
            }
        }
        return new JsonObject { ["closed"] = false };
    }
}
