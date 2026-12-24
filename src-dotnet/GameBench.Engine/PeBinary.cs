using System.Buffers.Binary;
using System.Text;
using Anvil.IO;

namespace GameBench.Engine;

public sealed record PeBinaryInfo(
    string Path,
    string FileName,
    string Format,
    string Machine,
    ulong ImageBase,
    uint EntryPointRva,
    ulong EntryPointVa,
    uint SizeOfImage,
    int SectionCount,
    int ImportCount,
    int ExportCount,
    int StringCount,
    int FileSize);

public sealed record PeSectionInfo(
    string Name,
    uint VirtualSize,
    uint VirtualAddress,
    uint RawSize,
    uint RawPointer,
    uint Characteristics)
{
    public bool Executable => (Characteristics & 0x20000000) != 0;
    public bool Writable => (Characteristics & 0x80000000) != 0;
}

public sealed record PeImportInfo(string Dll, string Name, uint IatRva, ulong IatVa);
public sealed record PeExportInfo(string Name, uint Ordinal, uint Rva, ulong Va, string Forwarder);
public sealed record PeStringInfo(ulong Va, string Value);
public sealed record PeEntryInstructionInfo(ulong Address, int Length, string BytesHex, string Text, bool Unsupported);

/// <summary>
/// PE/COFF x86-64 analysis (PE32+): sections, data directories, imports/iat, exports,
/// printable strings, entry-point decoding, and executable RVA/VA-to-file mapping for patches.
/// </summary>
public sealed class PeBinary : IDisposable
{
    private readonly MemoryMap _map;
    private readonly byte[] _bytes;
    private readonly uint _sizeOfHeaders;
    private bool _disposed;

    public string Path { get; }
    public ulong ImageBase { get; }
    public uint AddressOfEntryPoint { get; }
    public uint SizeOfImage { get; }
    public IReadOnlyList<PeSectionInfo> Sections { get; }
    public IReadOnlyList<PeImportInfo> Imports { get; }
    public IReadOnlyList<PeExportInfo> Exports { get; }
    public IReadOnlyList<PeStringInfo> Strings { get; }
    public PeBinaryInfo Info { get; }

    private PeBinary(
        string path,
        MemoryMap map,
        byte[] bytes,
        ulong imageBase,
        uint entryRva,
        uint sizeOfImage,
        uint sizeOfHeaders,
        List<PeSectionInfo> sections,
        List<PeImportInfo> imports,
        List<PeExportInfo> exports,
        List<PeStringInfo> strings)
    {
        Path = path;
        _map = map;
        _bytes = bytes;
        ImageBase = imageBase;
        AddressOfEntryPoint = entryRva;
        SizeOfImage = sizeOfImage;
        _sizeOfHeaders = sizeOfHeaders;
        Sections = sections;
        Imports = imports;
        Exports = exports;
        Strings = strings;
        Info = new PeBinaryInfo(
            path,
            System.IO.Path.GetFileName(path),
            "PE32+",
            "x86-64",
            imageBase,
            entryRva,
            entryRva != 0 ? imageBase + entryRva : 0,
            sizeOfImage,
            sections.Count,
            imports.Count,
            exports.Count,
            strings.Count,
            bytes.Length);
    }

    public static PeBinary Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = System.IO.Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"PE file not found: {fullPath}", fullPath);
        if (new FileInfo(fullPath).Length > 256L * 1024 * 1024)
            throw new InvalidDataException("PE file is larger than the 256 MiB PE-analysis limit.");
        MemoryMap map = MemoryMap.OpenRead(fullPath);
        try
        {
            byte[] bytes = map.AsSpan().ToArray();
            if (bytes.Length < 64 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
                throw new InvalidDataException("Not a PE file (missing MZ header).");
            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3C, 4));
            if (peOffset < 0 || peOffset + 24 > bytes.Length ||
                bytes[peOffset] != (byte)'P' || bytes[peOffset + 1] != (byte)'E' ||
                bytes[peOffset + 2] != 0 || bytes[peOffset + 3] != 0)
            {
                throw new InvalidDataException("Not a valid PE/COFF image (missing PE signature).");
            }
            int coff = peOffset + 4;
            ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff, 2));
            if (machine != 0x8664)
                throw new InvalidDataException($"Unsupported PE machine 0x{machine:X4} (only x86-64 AMD64 is supported).");
            int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 2, 2));
            int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 16, 2));
            int optional = coff + 20;
            if (optionalSize < 112 || optional + optionalSize > bytes.Length)
                throw new InvalidDataException("PE optional header is truncated or invalid.");
            ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(optional, 2));
            if (magic != 0x20B)
                throw new InvalidDataException($"Unsupported PE optional-header magic 0x{magic:X4} (only PE32+ / 64-bit is supported).");
            uint entryRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 16, 4));
            ulong imageBase = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(optional + 24, 8));
            uint sizeOfImage = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 56, 4));
            uint sizeOfHeaders = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + 60, 4));
            int numberOfRvaAndSizes = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(optional + 108, 4));
            int directoriesOffset = optional + 112;

            int sectionTable = optional + optionalSize;
            if (sectionTable < 0 || sectionTable + sectionCount * 40 > bytes.Length || sectionCount > 128)
                throw new InvalidDataException("PE section table is truncated or invalid.");
            var sections = new List<PeSectionInfo>(sectionCount);
            for (int i = 0; i < sectionCount; i++)
            {
                int at = sectionTable + i * 40;
                string name = ReadFixedString(bytes.AsSpan(at, 8));
                uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 8, 4));
                uint virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 12, 4));
                uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 16, 4));
                uint rawPointer = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 20, 4));
                uint characteristics = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 36, 4));
                sections.Add(new PeSectionInfo(name, virtualSize, virtualAddress, rawSize, rawPointer, characteristics));
            }

            var imports = new List<PeImportInfo>();
            var exports = new List<PeExportInfo>();
            if (numberOfRvaAndSizes >= 1 && directoriesOffset + 8 <= optional + optionalSize)
            {
                uint exportRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directoriesOffset, 4));
                uint exportSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directoriesOffset + 4, 4));
                ParseExports(bytes, sections, imageBase, exportRva, exportSize, exports);
            }
            if (numberOfRvaAndSizes >= 2 && directoriesOffset + 16 <= optional + optionalSize)
            {
                uint importRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directoriesOffset + 8, 4));
                uint importSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directoriesOffset + 12, 4));
                ParseImports(bytes, sections, imageBase, importRva, importSize, imports);
            }

            var strings = new List<PeStringInfo>();
            foreach (PeSectionInfo section in sections)
            {
                if (section.Executable || section.RawSize == 0 || strings.Count >= 5000)
                    continue;
                int start = (int)Math.Min((uint)bytes.Length, section.RawPointer);
                int length = (int)Math.Min((uint)bytes.Length - (uint)start, section.RawSize);
                int cursor = start;
                int end = start + length;
                while (cursor < end && strings.Count < 5000)
                {
                    if (!IsPrintable(bytes[cursor]))
                    {
                        cursor++;
                        continue;
                    }
                    int runStart = cursor;
                    while (cursor < end && IsPrintable(bytes[cursor]))
                        cursor++;
                    int runLength = cursor - runStart;
                    if (runLength >= 4)
                    {
                        string value = Encoding.ASCII.GetString(bytes, runStart, Math.Min(runLength, 300));
                        uint rva = section.VirtualAddress + (uint)(runStart - start);
                        strings.Add(new PeStringInfo(imageBase + rva, value));
                    }
                }
            }

            return new PeBinary(fullPath, map, bytes, imageBase, entryRva, sizeOfImage, sizeOfHeaders,
                sections, imports, exports, strings);
        }
        catch
        {
            map.Dispose();
            throw;
        }
    }

    private static void ParseExports(
        byte[] bytes, List<PeSectionInfo> sections, ulong imageBase,
        uint exportRva, uint exportSize, List<PeExportInfo> exports)
    {
        if (exportRva == 0 || !TryRvaToOffset(sections, exportRva, 40, out int dirOffset))
            return;
        uint numberOfNames = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 24, 4));
        uint addressOfFunctions = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 28, 4));
        uint addressOfNames = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 32, 4));
        uint addressOfOrdinals = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dirOffset + 36, 4));
        if (numberOfNames > 10000)
            numberOfNames = 10000;
        for (uint i = 0; i < numberOfNames; i++)
        {
            if (!TryRvaToOffset(sections, addressOfNames + i * 4, 4, out int namePtrOffset))
                break;
            uint nameRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(namePtrOffset, 4));
            if (!TryRvaToOffset(sections, nameRva, 1, out int nameOffset))
                continue;
            string name = ReadCString(bytes, nameOffset);
            if (!TryRvaToOffset(sections, addressOfOrdinals + i * 2, 2, out int ordOffset))
                continue;
            ushort ordinal = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ordOffset, 2));
            if (!TryRvaToOffset(sections, addressOfFunctions + (uint)ordinal * 4, 4, out int funcOffset))
                continue;
            uint funcRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(funcOffset, 4));
            string forwarder = "";
            if (exportSize > 0 && funcRva >= exportRva && funcRva < exportRva + exportSize &&
                TryRvaToOffset(sections, funcRva, 1, out int fwdOffset))
            {
                forwarder = ReadCString(bytes, fwdOffset);
            }
            exports.Add(new PeExportInfo(name, ordinal, funcRva, imageBase + funcRva, forwarder));
        }
    }

    private static void ParseImports(
        byte[] bytes, List<PeSectionInfo> sections, ulong imageBase,
        uint importRva, uint importSize, List<PeImportInfo> imports)
    {
        if (importRva == 0)
            return;
        for (int descriptorIndex = 0; descriptorIndex < 512 && imports.Count < 5000; descriptorIndex++)
        {
            uint descriptorRva = importRva + (uint)(descriptorIndex * 20);
            if (!TryRvaToOffset(sections, descriptorRva, 20, out int descriptorOffset))
                break;
            uint originalFirstThunk = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(descriptorOffset, 4));
            uint nameRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(descriptorOffset + 12, 4));
            uint firstThunk = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(descriptorOffset + 16, 4));
            if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0)
                break;
            if (!TryRvaToOffset(sections, nameRva, 1, out int dllNameOffset))
                continue;
            string dll = ReadCString(bytes, dllNameOffset);
            uint thunkRva = originalFirstThunk != 0 ? originalFirstThunk : firstThunk;
            for (uint thunkIndex = 0; thunkIndex < 4096 && imports.Count < 5000; thunkIndex++)
            {
                if (!TryRvaToOffset(sections, thunkRva + thunkIndex * 8, 8, out int thunkOffset))
                    break;
                ulong thunk = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(thunkOffset, 8));
                if (thunk == 0)
                    break;
                string name;
                if ((thunk & 0x8000000000000000UL) != 0)
                {
                    name = $"#{thunk & 0xFFFF:X}";
                }
                else
                {
                    uint hintNameRva = (uint)(thunk & 0x7FFFFFFF);
                    if (!TryRvaToOffset(sections, hintNameRva + 2, 1, out int hintNameOffset))
                        continue;
                    name = ReadCString(bytes, hintNameOffset);
                }
                uint iatRva = firstThunk + thunkIndex * 8;
                imports.Add(new PeImportInfo(dll, name, iatRva, imageBase + iatRva));
            }
        }
    }

    private static bool TryRvaToOffset(List<PeSectionInfo> sections, uint rva, int count, out int offset)
    {
        foreach (PeSectionInfo section in sections)
        {
            uint span = Math.Max(section.VirtualSize, section.RawSize);
            if (rva < section.VirtualAddress || rva >= section.VirtualAddress + span)
                continue;
            ulong delta = rva - section.VirtualAddress;
            if (delta + (ulong)count > section.RawSize)
                break;
            offset = checked((int)(section.RawPointer + delta));
            return true;
        }
        offset = 0;
        return false;
    }

    private bool TryRvaToOffset(uint rva, int count, out int offset)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PeBinary));
        if (rva < _sizeOfHeaders && (ulong)rva + (ulong)count <= (ulong)_bytes.Length)
        {
            offset = (int)rva;
            return true;
        }
        return TryRvaToOffset(Sections.ToList(), rva, count, out offset) && offset >= 0 && offset + count <= _bytes.Length;
    }

    public byte[] ReadBytes(ulong va, int count)
    {
        if (va < ImageBase)
            throw new ArgumentOutOfRangeException(nameof(va), "VA is below the PE image base.");
        uint rva = (uint)(va - ImageBase);
        if (!TryRvaToOffset(rva, count, out int offset))
            throw new InvalidOperationException($"VA 0x{va:X} is not backed by PE raw section data.");
        return _bytes.AsSpan(offset, count).ToArray();
    }

    public bool TryReadBytes(ulong va, int count, out byte[] bytes)
    {
        try
        {
            bytes = ReadBytes(va, count);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException or OverflowException)
        {
            bytes = [];
            return false;
        }
    }

    public bool TryMapExecutableFileOffset(ulong va, int count, out long fileOffset, out string location)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PeBinary));
        fileOffset = 0;
        location = "";
        if (va < ImageBase)
            return false;
        uint rva = (uint)(va - ImageBase);
        foreach (PeSectionInfo section in Sections)
        {
            if (!section.Executable)
                continue;
            uint span = Math.Max(section.VirtualSize, section.RawSize);
            if (rva < section.VirtualAddress || rva >= section.VirtualAddress + span)
                continue;
            ulong delta = rva - section.VirtualAddress;
            if (delta + (ulong)count > section.RawSize)
                return false;
            ulong offset = section.RawPointer + delta;
            if (offset + (ulong)count > (ulong)_bytes.Length)
                return false;
            fileOffset = (long)offset;
            location = section.Name;
            return true;
        }
        return false;
    }

    public IReadOnlyList<PeEntryInstructionInfo> DecodeEntry(int maxInstructions = 48)
    {
        var result = new List<PeEntryInstructionInfo>();
        if (AddressOfEntryPoint == 0)
            return result;
        ulong pc = ImageBase + AddressOfEntryPoint;
        for (int i = 0; i < Math.Clamp(maxInstructions, 1, 512); i++)
        {
            if (!TryReadBytes(pc, 15, out byte[] bytes) || bytes.Length == 0)
            {
                if (!TryReadBytes(pc, 1, out _))
                    break;
                bytes = [.. ReadBytes(pc, 1)];
            }
            X64Instruction ins = X64Decoder.Decode(bytes, pc);
            result.Add(new PeEntryInstructionInfo(
                pc, ins.Length, Convert.ToHexString(ins.Bytes).ToLowerInvariant(), ins.Text, ins.IsUnsupported));
            if (ins.Flow is X64Flow.Return or X64Flow.Stop or X64Flow.Jump)
                break;
            pc += (ulong)Math.Max(1, ins.Length);
            if (!TryReadBytes(pc, 1, out _))
                break;
        }
        return result;
    }

    private static string ReadFixedString(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? bytes : bytes[..end]).Trim();
    }

    private static string ReadCString(byte[] bytes, int offset)
    {
        if (offset < 0 || offset >= bytes.Length)
            return "";
        int end = offset;
        int limit = Math.Min(bytes.Length, offset + 512);
        while (end < limit && bytes[end] != 0)
            end++;
        return Encoding.ASCII.GetString(bytes, offset, end - offset);
    }

    private static bool IsPrintable(byte value) => value >= 0x20 && value <= 0x7E;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _map.Dispose();
    }
}
