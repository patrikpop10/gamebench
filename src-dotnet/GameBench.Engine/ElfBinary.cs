using System.Buffers.Binary;
using System.Text;
using Anvil.IO;

namespace GameBench.Engine;

public sealed record NativeSectionInfo(
    string Name,
    uint Type,
    ulong Flags,
    ulong Address,
    ulong Offset,
    ulong Size);

public sealed record NativeSegmentInfo(
    uint Type,
    uint Flags,
    ulong Offset,
    ulong VirtualAddress,
    ulong FileSize,
    ulong MemSize);

public sealed record NativeSymbolInfo(
    string Name,
    ulong Address,
    ulong Size,
    string Type,
    string Binding,
    string SectionName,
    bool IsDefined);

public sealed record NativeImportInfo(string Name, ulong GotAddress, ulong StubAddress);

public sealed record NativeRelocationInfo(ulong Offset, uint Type, long Addend, string SymbolName);

public sealed record NativeStringInfo(ulong Address, string Value);

internal readonly record struct ElfSectionHeader(
    string Name,
    uint Type,
    ulong Flags,
    ulong Address,
    ulong Offset,
    ulong Size,
    uint Link,
    uint Info,
    ulong EntrySize);

internal readonly record struct ElfProgramHeader(
    uint Type,
    uint Flags,
    ulong Offset,
    ulong VirtualAddress,
    ulong FileSize,
    ulong MemSize);

internal readonly record struct ElfRawSymbol(
    string Name,
    ulong Address,
    ulong Size,
    byte Type,
    byte Binding,
    ushort SectionIndex);

/// <summary>
/// Zero-copy ELF64 x86-64 loader backed by Anvil MemoryMap: sections, program headers,
/// symbols/dynsym, relocations, PLT imports and printable .rodata strings.
/// </summary>
public sealed class ElfBinary : IDisposable
{
    private readonly MemoryMap _map;
    private readonly byte[] _bytes;
    private readonly List<ElfSectionHeader> _sections;
    private readonly List<ElfProgramHeader> _segments;
    private readonly Dictionary<ulong, string> _symbolNames = [];
    private readonly Dictionary<ulong, string> _stubNames = [];
    private readonly Dictionary<ulong, NativeStringInfo> _stringsByAddress = [];
    private NativeStringInfo[] _stringsSorted = [];
    private bool _disposed;

    public string Path { get; }
    public ulong EntryPoint { get; }
    public ushort ElfType { get; }
    public ushort Machine { get; }
    public IReadOnlyList<NativeSectionInfo> Sections { get; }
    public IReadOnlyList<NativeSegmentInfo> Segments { get; }
    public IReadOnlyList<NativeSymbolInfo> Symbols { get; private set; } = [];
    public IReadOnlyList<NativeImportInfo> Imports { get; private set; } = [];
    public IReadOnlyList<NativeRelocationInfo> Relocations { get; private set; } = [];
    public IReadOnlyList<NativeStringInfo> Strings { get; private set; } = [];

    private ElfBinary(
        string path,
        MemoryMap map,
        byte[] bytes,
        ulong entryPoint,
        ushort elfType,
        ushort machine,
        List<ElfSectionHeader> sections,
        List<ElfProgramHeader> segments)
    {
        Path = path;
        _map = map;
        _bytes = bytes;
        EntryPoint = entryPoint;
        ElfType = elfType;
        Machine = machine;
        _sections = sections;
        _segments = segments;
        Sections = sections.Select(section => new NativeSectionInfo(
            section.Name, section.Type, section.Flags, section.Address, section.Offset, section.Size)).ToList();
        Segments = segments.Select(segment => new NativeSegmentInfo(
            segment.Type, segment.Flags, segment.Offset, segment.VirtualAddress, segment.FileSize, segment.MemSize)).ToList();
    }

    public static ElfBinary Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = System.IO.Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Native binary not found: {fullPath}", fullPath);
        if (new FileInfo(fullPath).Length > 512L * 1024 * 1024)
            throw new InvalidDataException("ELF file is larger than the 512 MiB native-analysis limit.");

        MemoryMap map = MemoryMap.OpenRead(fullPath);
        try
        {
            // Copy once into managed memory: the loader/decoder need random access slices and
            // avoids keeping movable ref structs across calls. Anvil MemoryMap still performs the
            // zero-copy disk mapping for the initial read.
            byte[] bytes = map.AsSpan().ToArray();
            ElfHeader header = ParseHeader(bytes);
            List<ElfSectionHeader> sections = ParseSections(bytes, header);
            List<ElfProgramHeader> segments = ParseSegments(bytes, header);
            var binary = new ElfBinary(fullPath, map, bytes, header.Entry, header.Type, header.Machine, sections, segments);
            binary.FinalizeMetadata();
            return binary;
        }
        catch
        {
            map.Dispose();
            throw;
        }
    }

    private void EnsureLoaded()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ElfBinary));
    }

    private readonly record struct ElfHeader(
        ushort Type,
        ushort Machine,
        ulong Entry,
        ulong ProgramHeaderOffset,
        ushort ProgramHeaderEntrySize,
        ushort ProgramHeaderCount,
        ulong SectionHeaderOffset,
        ushort SectionHeaderEntrySize,
        ushort SectionHeaderCount,
        ushort SectionNameTableIndex);

    private static ElfHeader ParseHeader(byte[] bytes)
    {
        if (bytes.Length < 64)
            throw new InvalidDataException("File is too small to be an ELF64 binary.");
        if (bytes[0] != 0x7F || bytes[1] != (byte)'E' || bytes[2] != (byte)'L' || bytes[3] != (byte)'F')
            throw new InvalidDataException("Not an ELF file (missing ELF magic).");
        if (bytes[4] != 2)
            throw new InvalidDataException($"Unsupported ELF class {bytes[4]} (only ELF64 is supported).");
        if (bytes[5] != 1)
            throw new InvalidDataException("Unsupported ELF byte order (only little-endian is supported).");
        if (bytes[6] != 1)
            throw new InvalidDataException($"Unsupported ELF identification version {bytes[6]}.");

        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x10, 2));
        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x12, 2));
        if (machine != 62)
            throw new InvalidDataException($"Unsupported ELF machine {machine} (only x86-64 / EM_X86_64 is supported).");

        return new ElfHeader(
            type,
            machine,
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(0x18, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(0x20, 8)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x36, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x38, 2)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(0x28, 8)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x3A, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x3C, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x3E, 2)));
    }

    private static List<ElfSectionHeader> ParseSections(byte[] bytes, ElfHeader header)
    {
        var sections = new List<ElfSectionHeader>();
        if (header.SectionHeaderOffset == 0 || header.SectionHeaderCount == 0)
            return sections;
        if (header.SectionHeaderEntrySize < 64)
            throw new InvalidDataException("Invalid ELF section header entry size.");
        ulong tableSize = (ulong)header.SectionHeaderCount * header.SectionHeaderEntrySize;
        CheckRange(bytes, header.SectionHeaderOffset, tableSize, "section header table");

        var raw = new List<(uint NameOffset, uint Type, ulong Flags, ulong Address, ulong Offset, ulong Size, uint Link, uint Info, ulong EntrySize)>();
        for (int i = 0; i < header.SectionHeaderCount; i++)
        {
            ulong at = header.SectionHeaderOffset + (ulong)i * header.SectionHeaderEntrySize;
            int p = checked((int)at);
            raw.Add((
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 4, 4)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 8, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 16, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 24, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 32, 8)),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 40, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 44, 4)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 56, 8))));
        }

        ReadOnlySpan<byte> shstr = ReadOnlySpan<byte>.Empty;
        if (header.SectionNameTableIndex < raw.Count)
        {
            ulong off = raw[header.SectionNameTableIndex].Offset;
            ulong size = raw[header.SectionNameTableIndex].Size;
            CheckRange(bytes, off, size, "section name table");
            shstr = bytes.AsSpan(checked((int)off), checked((int)size));
        }

        foreach (var entry in raw)
        {
            sections.Add(new ElfSectionHeader(
                ReadCString(shstr, entry.NameOffset),
                entry.Type,
                entry.Flags,
                entry.Address,
                entry.Offset,
                entry.Size,
                entry.Link,
                entry.Info,
                entry.EntrySize));
        }
        return sections;
    }

    private static List<ElfProgramHeader> ParseSegments(byte[] bytes, ElfHeader header)
    {
        var segments = new List<ElfProgramHeader>();
        if (header.ProgramHeaderOffset == 0 || header.ProgramHeaderCount == 0)
            return segments;
        if (header.ProgramHeaderEntrySize < 56)
            throw new InvalidDataException("Invalid ELF program header entry size.");
        ulong tableSize = (ulong)header.ProgramHeaderCount * header.ProgramHeaderEntrySize;
        CheckRange(bytes, header.ProgramHeaderOffset, tableSize, "program header table");

        for (int i = 0; i < header.ProgramHeaderCount; i++)
        {
            ulong at = header.ProgramHeaderOffset + (ulong)i * header.ProgramHeaderEntrySize;
            int p = checked((int)at);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 4, 4));
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 8, 8));
            ulong vaddr = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 16, 8));
            ulong filesz = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 32, 8));
            ulong memsz = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(p + 40, 8));
            if (type == 1 && filesz > 0) // PT_LOAD
                CheckRange(bytes, offset, filesz, "PT_LOAD segment");
            segments.Add(new ElfProgramHeader(type, flags, offset, vaddr, filesz, memsz));
        }
        return segments;
    }

    private static void CheckRange(byte[] bytes, ulong offset, ulong size, string what)
    {
        if (offset > (ulong)bytes.Length || size > (ulong)bytes.Length - offset)
            throw new InvalidDataException($"ELF {what} is truncated or points outside the file.");
    }

    private static string NormalizeImportName(string name)
    {
        int at = name.IndexOf('@');
        return at > 0 ? name[..at] : name;
    }

    private static string ReadCString(ReadOnlySpan<byte> table, uint offset)
    {
        if (offset >= table.Length)
            return "";
        int start = (int)offset;
        int end = start;
        while (end < table.Length && table[end] != 0)
            end++;
        return Encoding.UTF8.GetString(table[start..end]);
    }

    /// <summary>Called once after construction by NativeAnalyzer to finish symbols/strings/PLT maps.</summary>
    internal void FinalizeMetadata()
    {
        EnsureLoaded();
        var symbols = new List<NativeSymbolInfo>();
        var rawSymbolsByTable = new Dictionary<int, Dictionary<uint, string>>();
        int sectionIndex = 0;
        foreach (ElfSectionHeader section in _sections)
        {
            if ((section.Type != 2 && section.Type != 11) || section.EntrySize < 24) // SYMTAB / DYNSYM
            {
                sectionIndex++;
                continue;
            }
            if (section.Link >= (uint)_sections.Count)
            {
                sectionIndex++;
                continue;
            }
            ElfSectionHeader stringSection = _sections[(int)section.Link];
            if (stringSection.Offset > (ulong)_bytes.Length || stringSection.Size > (ulong)_bytes.Length - stringSection.Offset)
            {
                sectionIndex++;
                continue;
            }
            ReadOnlySpan<byte> strings = _bytes.AsSpan(checked((int)stringSection.Offset), checked((int)stringSection.Size));
            int count = (int)(section.Size / section.EntrySize);
            var indexMap = new Dictionary<uint, string>();
            rawSymbolsByTable[sectionIndex] = indexMap;
            for (int i = 0; i < count; i++)
            {
                ulong at = section.Offset + (ulong)i * section.EntrySize;
                if (at > (ulong)_bytes.Length || 24 > (ulong)_bytes.Length - at)
                    break;
                int p = checked((int)at);
                uint nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(_bytes.AsSpan(p, 4));
                byte info = _bytes[p + 4];
                ushort shndx = BinaryPrimitives.ReadUInt16LittleEndian(_bytes.AsSpan(p + 6, 2));
                ulong value = BinaryPrimitives.ReadUInt64LittleEndian(_bytes.AsSpan(p + 8, 8));
                ulong size = BinaryPrimitives.ReadUInt64LittleEndian(_bytes.AsSpan(p + 16, 8));
                string name = ReadCString(strings, nameOffset);
                byte type = (byte)(info & 0x0F);
                byte binding = (byte)(info >> 4);
                if (!string.IsNullOrEmpty(name))
                    indexMap[(uint)i] = name;

                if (string.IsNullOrEmpty(name) && value == 0)
                    continue;
                string sectionName = "";
                if (shndx > 0 && shndx < _sections.Count)
                    sectionName = _sections[shndx].Name;
                bool defined = shndx != 0 && value != 0;
                symbols.Add(new NativeSymbolInfo(
                    name,
                    value,
                    size,
                    SymbolTypeName(type),
                    SymbolBindingName(binding),
                    sectionName,
                    defined));
                if (defined)
                {
                    if (type == 2 || name.Length > 0)
                        _symbolNames[value] = name;
                }
            }
            sectionIndex++;
        }
        Symbols = symbols;

        // Relocations -> GOT symbol mapping; then scan PLT entries for `ff 25 disp32` jumps.
        var gotToName = new Dictionary<ulong, string>();
        var relocations = new List<NativeRelocationInfo>();
        int relIndex = 0;
        foreach (ElfSectionHeader section in _sections)
        {
            if (section.Type == 4 && section.EntrySize >= 24) // SHT_RELA
            {
                Dictionary<uint, string>? symbolNames = null;
                rawSymbolsByTable.TryGetValue((int)section.Link, out symbolNames);
                int count = (int)(section.Size / section.EntrySize);
                for (int i = 0; i < count && relocations.Count < 10_000; i++)
                {
                    ulong at = section.Offset + (ulong)i * section.EntrySize;
                    if (at > (ulong)_bytes.Length || 24 > (ulong)_bytes.Length - at)
                        break;
                    int p = checked((int)at);
                    ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(_bytes.AsSpan(p, 8));
                    ulong info = BinaryPrimitives.ReadUInt64LittleEndian(_bytes.AsSpan(p + 8, 8));
                    long addend = BinaryPrimitives.ReadInt64LittleEndian(_bytes.AsSpan(p + 16, 8));
                    uint type = (uint)(info & 0xFFFFFFFF);
                    uint symbolIndex = (uint)(info >> 32);
                    string symbolName = "";
                    if (symbolIndex != 0 && symbolNames is not null)
                    {
                        symbolNames.TryGetValue(symbolIndex, out string? resolvedSymbol);
                        symbolName = resolvedSymbol ?? "";
                    }
                    relocations.Add(new NativeRelocationInfo(offset, type, addend, NormalizeImportName(symbolName)));
                    if (!string.IsNullOrEmpty(symbolName) && (type == 7 || type == 6 || type == 2 || type == 1)) // JUMP_SLOT/GLOB_DAT/PC32/64
                        gotToName[offset] = NormalizeImportName(symbolName);
                }
            }
            relIndex++;
        }
        Relocations = relocations;

        // Scan executable PLT-like sections for indirect jumps through GOT slots.
        foreach (ElfSectionHeader section in _sections)
        {
            if (section.Type != 1 || (section.Flags & 0x4) == 0) // PROGBITS + EXECINSTR
                continue;
            if (!section.Name.Contains("plt", StringComparison.OrdinalIgnoreCase))
                continue;
            if (section.Offset > (ulong)_bytes.Length || section.Size > (ulong)_bytes.Length - section.Offset)
                continue;
            int size = checked((int)section.Size);
            int baseOffset = checked((int)section.Offset);
            for (int i = 0; i + 6 <= size; i++)
            {
                if (_bytes[baseOffset + i] == 0xFF && _bytes[baseOffset + i + 1] == 0x25)
                {
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(_bytes.AsSpan(baseOffset + i + 2, 4));
                    ulong nextRip = section.Address + (ulong)i + 6;
                    ulong got = unchecked(nextRip + (ulong)(long)disp);
                    if (gotToName.TryGetValue(got, out string? symbolName))
                        _stubNames[section.Address + (ulong)i] = symbolName;
                }
            }
            // Also map 16-byte entry starts (CET endbr64 / bnd prefixes) to the jump inside that slot.
            for (int i = 0; i + 16 <= size; i += 16)
            {
                for (int j = i; j + 6 <= Math.Min(size, i + 16); j++)
                {
                    if (_bytes[baseOffset + j] != 0xFF || _bytes[baseOffset + j + 1] != 0x25)
                        continue;
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(_bytes.AsSpan(baseOffset + j + 2, 4));
                    ulong nextRip = section.Address + (ulong)j + 6;
                    ulong got = unchecked(nextRip + (ulong)(long)disp);
                    if (gotToName.TryGetValue(got, out string? symbolName))
                    {
                        _stubNames.TryAdd(section.Address + (ulong)i, symbolName);
                        break;
                    }
                }
            }
        }

        Imports = Symbols
            .Where(symbol => !symbol.IsDefined &&
                             symbol.Address == 0 &&
                             symbol.Binding != "local" &&
                             symbol.Name.Length > 0 &&
                             symbol.Type is "func" or "notype" or "object")
            .GroupBy(symbol => NormalizeImportName(symbol.Name), StringComparer.Ordinal)
            .Select(group =>
            {
                string importName = group.Key;
                ulong got = 0;
                ulong stub = 0;
                foreach (NativeRelocationInfo relocation in relocations)
                {
                    if (relocation.SymbolName == importName)
                    {
                        got = relocation.Offset;
                        break;
                    }
                }
                foreach (KeyValuePair<ulong, string> pair in _stubNames)
                {
                    if (pair.Value == importName)
                    {
                        stub = pair.Key;
                        break;
                    }
                }
                return new NativeImportInfo(importName, got, stub);
            })
            .OrderBy(import => import.Name, StringComparer.Ordinal)
            .ToList();

        var stringsFound = new List<NativeStringInfo>();
        foreach (ElfSectionHeader section in _sections)
        {
            if (section.Type != 1 || (section.Name != ".rodata" && !section.Name.StartsWith(".rodata.", StringComparison.Ordinal)))
                continue;
            if (section.Offset > (ulong)_bytes.Length || section.Size > (ulong)_bytes.Length - section.Offset)
                continue;
            int start = checked((int)section.Offset);
            int end = start + checked((int)section.Size);
            int cursor = start;
            while (cursor < end && stringsFound.Count < 8000)
            {
                if (!IsPrintable(_bytes[cursor]))
                {
                    cursor++;
                    continue;
                }
                int runStart = cursor;
                while (cursor < end && IsPrintable(_bytes[cursor]))
                    cursor++;
                int length = cursor - runStart;
                if (length >= 4)
                {
                    int cappedLength = Math.Min(length, 300);
                    string value = Encoding.ASCII.GetString(_bytes, runStart, cappedLength);
                    ulong address = section.Address + (ulong)(runStart - start);
                    var info = new NativeStringInfo(address, value);
                    stringsFound.Add(info);
                    _stringsByAddress[address] = info;
                }
            }
        }
        Strings = stringsFound;
        _stringsSorted = stringsFound.OrderBy(item => item.Address).ToArray();
    }

    private static bool IsPrintable(byte value) => value >= 0x20 && value <= 0x7E;

    private static string SymbolTypeName(byte type) => type switch
    {
        0 => "notype",
        1 => "object",
        2 => "func",
        3 => "section",
        4 => "file",
        5 => "common",
        6 => "tls",
        _ => $"type{type}",
    };

    private static string SymbolBindingName(byte binding) => binding switch
    {
        0 => "local",
        1 => "global",
        2 => "weak",
        _ => $"bind{binding}",
    };

    public byte[] GetBytes() => _bytes;

    /// <summary>Maps a virtual address in an executable section/segment to its on-disk file offset.</summary>
    public bool TryMapExecutableFileOffset(ulong address, int count, out long fileOffset, out string location)
    {
        EnsureLoaded();
        if (count <= 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        foreach (ElfSectionHeader section in _sections)
        {
            if ((section.Flags & 0x4) == 0) // SHF_EXECINSTR
                continue;
            if (address < section.Address || address + (ulong)count > section.Address + section.Size)
                continue;
            ulong delta = address - section.Address;
            ulong offset = section.Offset + delta;
            if (offset + (ulong)count > (ulong)_bytes.Length)
                continue;
            fileOffset = (long)offset;
            location = section.Name;
            return true;
        }
        foreach (ElfProgramHeader segment in _segments)
        {
            if (segment.Type != 1 || (segment.Flags & 1) == 0 || segment.FileSize == 0) // PF_X
                continue;
            if (address < segment.VirtualAddress || address + (ulong)count > segment.VirtualAddress + segment.FileSize)
                continue;
            ulong delta = address - segment.VirtualAddress;
            ulong offset = segment.Offset + delta;
            if (offset + (ulong)count > (ulong)_bytes.Length)
                continue;
            fileOffset = (long)offset;
            location = "PT_LOAD executable";
            return true;
        }
        fileOffset = 0;
        location = "";
        return false;
    }

    public bool IsExecutableAddress(ulong address)
    {
        EnsureLoaded();
        foreach (ElfSectionHeader section in _sections)
        {
            if ((section.Flags & 0x4) == 0) // SHF_EXECINSTR
                continue;
            if (address >= section.Address && address < section.Address + section.Size)
                return true;
        }
        foreach (ElfProgramHeader segment in _segments)
        {
            if (segment.Type == 1 && (segment.Flags & 1) != 0 &&
                address >= segment.VirtualAddress && address < segment.VirtualAddress + segment.FileSize)
                return true;
        }
        return false;
    }

    public bool TryReadVirtual(ulong address, int count, out byte[] buffer)
    {
        EnsureLoaded();
        foreach (ElfSectionHeader section in _sections)
        {
            if (section.Address == 0 || section.Type == 8) // SHT_NOBITS
                continue;
            if (address >= section.Address && address < section.Address + section.Size)
            {
                ulong delta = address - section.Address;
                int available = (int)Math.Min((ulong)count, section.Size - delta);
                ulong fileOffset = section.Offset + delta;
                if (fileOffset >= (ulong)_bytes.Length)
                    break;
                available = (int)Math.Min((ulong)available, (ulong)_bytes.Length - fileOffset);
                if (available <= 0)
                    break;
                buffer = _bytes.AsSpan(checked((int)fileOffset), available).ToArray();
                return true;
            }
        }
        foreach (ElfProgramHeader segment in _segments)
        {
            if (segment.Type != 1 || segment.FileSize == 0)
                continue;
            if (address >= segment.VirtualAddress && address < segment.VirtualAddress + segment.FileSize)
            {
                ulong delta = address - segment.VirtualAddress;
                int available = (int)Math.Min((ulong)count, segment.FileSize - delta);
                ulong fileOffset = segment.Offset + delta;
                if (fileOffset >= (ulong)_bytes.Length)
                    break;
                available = (int)Math.Min((ulong)available, (ulong)_bytes.Length - fileOffset);
                if (available <= 0)
                    break;
                buffer = _bytes.AsSpan(checked((int)fileOffset), available).ToArray();
                return true;
            }
        }
        buffer = [];
        return false;
    }

    public bool IsMappedAddress(ulong address)
    {
        EnsureLoaded();
        foreach (ElfSectionHeader section in _sections)
        {
            if (section.Address != 0 && address >= section.Address && address < section.Address + section.Size)
                return true;
        }
        foreach (ElfProgramHeader segment in _segments)
        {
            if (segment.Type == 1 && address >= segment.VirtualAddress &&
                address < segment.VirtualAddress + Math.Max(segment.MemSize, segment.FileSize))
                return true;
        }
        return false;
    }

    public string? ResolveName(ulong address)
    {
        EnsureLoaded();
        if (_symbolNames.TryGetValue(address, out string? symbol))
            return symbol;
        if (_stubNames.TryGetValue(address, out string? stub))
            return stub;
        foreach (KeyValuePair<ulong, string> pair in _symbolNames)
        {
            // Only exact addresses are used for calls; object lookups may point at symbol start.
            if (pair.Key == address)
                return pair.Value;
        }
        return null;
    }

    public string? ResolveImportName(ulong address)
    {
        EnsureLoaded();
        if (_stubNames.TryGetValue(address, out string? name))
            return name;
        foreach (KeyValuePair<ulong, string> pair in _stubNames)
        {
            if (pair.Key == address)
                return pair.Value;
        }
        return null;
    }

    public bool TryGetExactString(ulong address, out string value)
    {
        EnsureLoaded();
        if (_stringsByAddress.TryGetValue(address, out NativeStringInfo? found))
        {
            value = found.Value;
            return true;
        }
        value = "";
        return false;
    }

    public bool TryGetNearestString(ulong address, out NativeStringInfo found)
    {
        EnsureLoaded();
        if (_stringsByAddress.TryGetValue(address, out NativeStringInfo? exact))
        {
            found = exact;
            return true;
        }
        int low = 0;
        int high = _stringsSorted.Length - 1;
        int best = -1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            if (_stringsSorted[mid].Address <= address)
            {
                best = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        if (best >= 0)
        {
            NativeStringInfo candidate = _stringsSorted[best];
            if (address < candidate.Address + (ulong)candidate.Value.Length)
            {
                found = candidate;
                return true;
            }
        }
        found = new NativeStringInfo(0, "");
        return false;
    }

    public string? FindSymbolNameContaining(ulong address, ulong size)
    {
        EnsureLoaded();
        if (_symbolNames.TryGetValue(address, out string? exact))
            return exact;
        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _map.Dispose();
    }
}
