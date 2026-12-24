namespace GameBench.Engine;

public enum ScanValueType
{
    U8,
    I8,
    U16,
    I16,
    U32,
    I32,
    U64,
    I64,
    F32,
    F64,
    Utf8String,
    Utf16String,
    BytePattern,
}

public enum ScanCompare
{
    Exact,
    Changed,
    Unchanged,
    Increased,
    Decreased,
}

/// <summary>One scan hit. <paramref name="RawValue"/> is the little-endian raw value for numeric types.</summary>
public readonly record struct ScanHit(long Address, ulong RawValue);

public readonly record struct ScanProgress(long WorkDone, long WorkTotal, int HitCount);

public sealed class ScanSessionState
{
    public required string Id { get; init; }
    public required int Pid { get; init; }
    public required ScanValueType ValueType { get; init; }
    public required string ValueText { get; set; }
    public required int MaxResults { get; init; }
    public List<ScanHit> Hits { get; set; } = [];
    public bool Truncated { get; set; }

    internal ScanEngine.ParsedQuery Query { get; set; } = null!;

    /// <summary>Synchronizes refine/page operations on this session.</summary>
    public object SyncRoot { get; } = new();
}
