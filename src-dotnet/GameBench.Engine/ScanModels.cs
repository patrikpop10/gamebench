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

/// <summary>Which readable mappings an initial scan visits.</summary>
public enum ScanScope
{
    AllReadable,
    WritableOnly,
}

/// <summary>One scan hit. <paramref name="RawValue"/> is the little-endian raw value for numeric types.</summary>
public readonly record struct ScanHit(long Address, ulong RawValue);

public readonly record struct ScanProgress(long WorkDone, long WorkTotal, int HitCount);

public readonly record struct ScanRefreshResult(int ChangedCount, int UnreadableCount);

public sealed class ScanSessionState
{
    public required string Id { get; init; }
    public required int Pid { get; init; }
    public required ScanValueType ValueType { get; init; }
    public required string ValueText { get; set; }
    public required int MaxResults { get; init; }
    public ScanScope Scope { get; init; } = ScanScope.AllReadable;
    public List<ScanHit> Hits { get; set; } = [];
    public bool Truncated { get; set; }

    /// <summary>True when the initial scan itself was capped at MaxResults (later refines may not be).</summary>
    public bool InitialTruncated { get; set; }

    /// <summary>Snapshot of the process mappings used to label hits/regions after scanning.</summary>
    public IReadOnlyList<MemoryRegion> Regions { get; init; } = [];

    internal ScanEngine.ParsedQuery Query { get; set; } = null!;
    internal List<ScanHistoryEntry> History { get; } = [];

    public int HistoryDepth => History.Count;

    /// <summary>Synchronizes refine/page operations on this session.</summary>
    public object SyncRoot { get; } = new();
}

internal sealed record ScanHistoryEntry(
    List<ScanHit> Hits,
    string ValueText,
    ScanEngine.ParsedQuery Query,
    bool Truncated);
