namespace GameBench.Engine;

public sealed record NativeBinaryInfo(
    string Path,
    string FileName,
    string ElfType,
    string Machine,
    ulong EntryPoint,
    int SectionCount,
    int SegmentCount,
    int SymbolCount,
    int FunctionCount,
    int AnalyzedFunctionCount,
    bool FunctionListTruncated,
    int ImportCount,
    int RelocationCount,
    int StringCount);

public sealed record NativeFunctionSummary(
    ulong Address,
    ulong Size,
    string Name,
    string Source,
    bool IsExported);

public sealed record NativeInstructionRecord(
    ulong Address,
    int Length,
    string BytesHex,
    string Mnemonic,
    string Operands,
    string Text,
    bool Unsupported,
    string? Annotation);

public sealed record NativeBasicBlockRecord(
    ulong Start,
    ulong End,
    IReadOnlyList<ulong> Successors,
    bool IsReturn,
    bool HasUnsupported,
    int InstructionCount);

public sealed record NativeXrefRecord(
    ulong FromAddress,
    string FromFunction,
    ulong ToAddress,
    string Kind,
    string TargetLabel);

public sealed record NativeFunctionDetail(
    ulong Address,
    string Name,
    ulong Size,
    string Source,
    bool IsExported,
    IReadOnlyList<NativeBasicBlockRecord> Blocks,
    IReadOnlyList<NativeInstructionRecord> Instructions,
    IReadOnlyList<NativeXrefRecord> References,
    IReadOnlyList<NativeXrefRecord> Callers,
    IReadOnlyList<string> Calls,
    IReadOnlyList<string> StringsReferenced,
    string PseudoC,
    string Assembly,
    bool FullySupported,
    int UnsupportedCount);
