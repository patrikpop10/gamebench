using System.Buffers.Binary;
using Anvil.IO;
using Anvil.Simd;

namespace GameBench.Engine;

public readonly record struct SnapshotEntry(long Address, ulong RawValue);

public sealed record SnapshotChange(long Address, ulong OldRaw, ulong NewRaw);

public sealed class ScanSnapshot
{
    public required string Label { get; init; }
    public required int Pid { get; init; }
    public required ScanValueType ValueType { get; init; }
    public required DateTimeOffset SavedAt { get; init; }
    public required IReadOnlyList<SnapshotEntry> Entries { get; init; }
}

public sealed record SnapshotDiff(
    IReadOnlyList<SnapshotChange> Changed,
    IReadOnlyList<SnapshotEntry> Added,
    IReadOnlyList<SnapshotEntry> Removed);

/// <summary>
/// Durable scan snapshot files (magic GBS1) with Anvil memory mapping, BinReader/BinWriter codecs and
/// CRC32 validation. Entries are (address, little-endian raw value) pairs for numeric scans.
/// </summary>
public static class SnapshotStore
{
    private const uint Magic = 0x31534247; // 'GBS1' read as little-endian bytes
    private const uint Version = 1;
    private const uint MaxEntries = 5_000_000;

    public static void Save(string path, ScanSnapshot snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(snapshot);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using GrowBuffer buffer = GrowBuffer.Rent(initialBytes: (nuint)Math.Max(256, 128 + snapshot.Entries.Count * 16));
        buffer.WriteUInt32(Magic);
        buffer.WriteUInt32(Version);
        buffer.WriteInt32(snapshot.Pid);
        buffer.WriteUInt32((uint)snapshot.ValueType);
        buffer.WriteInt64(snapshot.SavedAt.ToUnixTimeMilliseconds());
        buffer.WriteUtf8(snapshot.Label);
        buffer.WriteUInt32((uint)snapshot.Entries.Count);
        foreach (SnapshotEntry entry in snapshot.Entries)
        {
            buffer.WriteUInt64(unchecked((ulong)entry.Address));
            buffer.WriteUInt64(entry.RawValue);
        }

        uint crc = SimdSpan.Crc32(buffer.AsReadOnlySpan());
        buffer.WriteUInt32(crc);
        byte[] bytes = buffer.AsReadOnlySpan().ToArray();
        string tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, path, overwrite: true);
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

    public static ScanSnapshot Load(string path)
    {
        using MemoryMap map = MemoryMap.OpenRead(path);
        Span<byte> span = map.AsSpan();
        if (span.Length < 4 + 4 + 4 + 4 + 8 + 4 + 4)
            throw new InvalidDataException("Snapshot file is too small.");

        ReadOnlySpan<byte> payload = span[..^4];
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(span[^4..]);
        uint actualCrc = SimdSpan.Crc32(payload);
        if (expectedCrc != actualCrc)
            throw new InvalidDataException($"Snapshot checksum mismatch in '{path}' (corrupt or truncated file).");

        var reader = new BinReader(payload, Endianness.Little);
        reader.RequireMagic(Magic);

        uint version = reader.ReadUInt32();
        if (version != Version)
            throw new InvalidDataException($"Unsupported snapshot version {version} (expected {Version}).");

        int pid = reader.ReadInt32();
        uint typeRaw = reader.ReadUInt32();
        if (typeRaw > int.MaxValue || !Enum.IsDefined(typeof(ScanValueType), (int)typeRaw))
            throw new InvalidDataException($"Unknown snapshot value type {typeRaw}.");
        var valueType = (ScanValueType)typeRaw;

        long savedAtMs = reader.ReadInt64();
        DateTimeOffset savedAt;
        try
        {
            savedAt = DateTimeOffset.FromUnixTimeMilliseconds(savedAtMs);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new InvalidDataException("Snapshot timestamp is out of range.");
        }

        string label = reader.ReadVarString();
        uint count = reader.ReadUInt32();
        int remaining = (int)((long)payload.Length - (long)reader.Position);
        if (count > MaxEntries || remaining != (long)count * 16)
            throw new InvalidDataException("Snapshot entry table is truncated or has an invalid count.");

        var entries = new List<SnapshotEntry>((int)count);
        for (uint i = 0; i < count; i++)
        {
            long address = unchecked((long)reader.ReadUInt64());
            ulong raw = reader.ReadUInt64();
            entries.Add(new SnapshotEntry(address, raw));
        }

        if (reader.Position != (nuint)payload.Length)
            throw new InvalidDataException("Snapshot has trailing bytes.");

        return new ScanSnapshot
        {
            Label = string.IsNullOrWhiteSpace(label) ? Path.GetFileNameWithoutExtension(path) : label,
            Pid = pid,
            ValueType = valueType,
            SavedAt = savedAt,
            Entries = entries,
        };
    }

    public static SnapshotDiff Diff(ScanSnapshot older, ScanSnapshot newer)
    {
        ArgumentNullException.ThrowIfNull(older);
        ArgumentNullException.ThrowIfNull(newer);
        if (older.ValueType != newer.ValueType)
            throw new InvalidOperationException(
                $"Cannot diff snapshots with different value types ({older.ValueType} vs {newer.ValueType}).");

        List<SnapshotEntry> left = older.Entries.OrderBy(entry => entry.Address).ToList();
        List<SnapshotEntry> right = newer.Entries.OrderBy(entry => entry.Address).ToList();

        var changed = new List<SnapshotChange>();
        var added = new List<SnapshotEntry>();
        var removed = new List<SnapshotEntry>();

        int i = 0, j = 0;
        while (i < left.Count && j < right.Count)
        {
            SnapshotEntry a = left[i];
            SnapshotEntry b = right[j];
            if (a.Address == b.Address)
            {
                if (a.RawValue != b.RawValue)
                    changed.Add(new SnapshotChange(a.Address, a.RawValue, b.RawValue));
                i++;
                j++;
            }
            else if (a.Address < b.Address)
            {
                removed.Add(a);
                i++;
            }
            else
            {
                added.Add(b);
                j++;
            }
        }

        while (i < left.Count)
            removed.Add(left[i++]);
        while (j < right.Count)
            added.Add(right[j++]);

        return new SnapshotDiff(changed, added, removed);
    }
}
