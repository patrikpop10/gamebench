using System.Globalization;
using System.Text;

namespace GameBench.Engine;

/// <summary>
/// Native ELF analysis front-end: function discovery from symbols/entry/call targets, recursive
/// descent CFG recovery, direct branch/call/data/string references, deterministic x86-64
/// pseudo-C lifting with explicit unsupported fallback. Analysis results are cached per binary.
/// </summary>
public sealed class NativeBinary : IDisposable
{
    private const int MaxAnalyzedFunctions = 1000;
    private const int MaxBlocksPerFunction = 512;
    private const int MaxInstructionsPerBlock = 512;

    private sealed class MutableFunction
    {
        public required ulong Address { get; init; }
        public ulong Size { get; set; }
        public required string Name { get; set; }
        public required string Source { get; init; }
        public required bool IsExported { get; init; }
    }

    private sealed record AnalysisResult(
        NativeFunctionDetail Detail,
        IReadOnlyList<ulong> CalledTargets);

    private readonly ElfBinary _elf;
    private readonly object _gate = new();
    private readonly SortedDictionary<ulong, MutableFunction> _functions = [];
    private readonly Dictionary<ulong, NativeFunctionDetail> _details = [];
    private readonly Dictionary<ulong, List<NativeXrefRecord>> _callersByTarget = [];
    private bool _analyzed;
    private bool _truncated;
    private bool _disposed;

    public NativeBinaryInfo Info { get; private set; }

    private NativeBinary(ElfBinary elf)
    {
        _elf = elf;
        Info = BuildInfo(0, 0, false);
        CollectInitialFunctions();
    }

    public static NativeBinary Open(string path)
    {
        ElfBinary elf = ElfBinary.Open(path);
        try
        {
            var binary = new NativeBinary(elf);
            binary.EnsureAnalyzed();
            return binary;
        }
        catch
        {
            elf.Dispose();
            throw;
        }
    }

    public IReadOnlyList<NativeSectionInfo> Sections => _elf.Sections;
    public IReadOnlyList<NativeSegmentInfo> Segments => _elf.Segments;
    public IReadOnlyList<NativeSymbolInfo> Symbols => _elf.Symbols;
    public IReadOnlyList<NativeImportInfo> Imports => _elf.Imports;
    public IReadOnlyList<NativeRelocationInfo> Relocations => _elf.Relocations;
    public IReadOnlyList<NativeStringInfo> Strings => _elf.Strings;

    private NativeBinaryInfo BuildInfo(int analyzed, int functionCount, bool truncated)
    {
        string fileName = Path.GetFileName(_elf.Path);
        string elfType = _elf.ElfType switch
        {
            1 => "relocatable",
            2 => "executable",
            3 => "shared object / PIE",
            _ => $"type {_elf.ElfType}",
        };
        return new NativeBinaryInfo(
            _elf.Path,
            fileName,
            elfType,
            "x86-64",
            _elf.EntryPoint,
            _elf.Sections.Count,
            _elf.Segments.Count,
            _elf.Symbols.Count,
            functionCount,
            analyzed,
            truncated,
            _elf.Imports.Count,
            _elf.Relocations.Count,
            _elf.Strings.Count);
    }

    private void CollectInitialFunctions()
    {
        foreach (IGrouping<ulong, NativeSymbolInfo> group in _elf.Symbols
            .Where(symbol => symbol.Type == "func" && symbol.IsDefined && symbol.Address != 0)
            .GroupBy(symbol => symbol.Address))
        {
            NativeSymbolInfo chosen = group
                .OrderBy(symbol => symbol.Binding == "local" ? 1 : 0)
                .ThenByDescending(symbol => symbol.Size)
                .ThenBy(symbol => symbol.Name, StringComparer.Ordinal)
                .First();
            if (!_elf.IsExecutableAddress(chosen.Address))
                continue;
            _functions[chosen.Address] = new MutableFunction
            {
                Address = chosen.Address,
                Size = chosen.Size,
                Name = chosen.Name,
                Source = "symbol",
                IsExported = chosen.Binding is "global" or "weak",
            };
        }

        if (_elf.EntryPoint != 0 && _elf.IsExecutableAddress(_elf.EntryPoint))
        {
            if (_functions.TryGetValue(_elf.EntryPoint, out MutableFunction? existing))
                existing.Name = existing.Name.Length > 0 ? existing.Name : "_start";
            else
            {
                _functions[_elf.EntryPoint] = new MutableFunction
                {
                    Address = _elf.EntryPoint,
                    Size = 0,
                    Name = "_start",
                    Source = "entry point",
                    IsExported = true,
                };
            }
        }
    }

    private void EnsureAnalyzed()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(NativeBinary));
            if (_analyzed)
                return;
            _analyzed = true;

            var queue = new SortedSet<ulong>(_functions.Keys);
            int analyzed = 0;
            while (queue.Count > 0)
            {
                if (analyzed >= MaxAnalyzedFunctions)
                {
                    _truncated = true;
                    break;
                }
                ulong address = queue.Min;
                queue.Remove(address);
                if (!_functions.TryGetValue(address, out MutableFunction? function))
                    continue;

                AnalysisResult result = AnalyzeFunction(function);
                _details[address] = result.Detail;
                if (function.Size == 0 && result.Detail.Size > 0)
                    function.Size = result.Detail.Size;
                if (result.Detail.Name != function.Name && function.Source == "symbol")
                    function.Name = result.Detail.Name;
                analyzed++;

                foreach (NativeXrefRecord reference in result.Detail.References)
                {
                    if (reference.Kind is "call" or "jump")
                    {
                        if (!_callersByTarget.TryGetValue(reference.ToAddress, out List<NativeXrefRecord>? list))
                        {
                            list = [];
                            _callersByTarget[reference.ToAddress] = list;
                        }
                        if (!list.Any(existing => existing.FromAddress == reference.FromAddress &&
                                                  existing.ToAddress == reference.ToAddress &&
                                                  existing.Kind == reference.Kind))
                        {
                            list.Add(reference);
                        }
                    }
                }

                foreach (ulong target in result.CalledTargets)
                {
                    if (!_elf.IsExecutableAddress(target))
                        continue;
                    if (!string.IsNullOrEmpty(_elf.ResolveImportName(target)))
                        continue;
                    if (_functions.ContainsKey(target))
                        continue;
                    _functions[target] = new MutableFunction
                    {
                        Address = target,
                        Size = 0,
                        Name = $"sub_{target:X}",
                        Source = "call target",
                        IsExported = false,
                    };
                    queue.Add(target);
                }
            }

            Info = BuildInfo(analyzed, _functions.Count, _truncated || queue.Count > 0);
        }
    }

    private AnalysisResult AnalyzeFunction(MutableFunction function)
    {
        var blocks = new List<NativeBlock>();
        var blockStarts = new HashSet<ulong>();
        var pendingStarts = new HashSet<ulong>();
        var visited = new HashSet<ulong>();
        var queue = new Queue<ulong>();
        queue.Enqueue(function.Address);
        pendingStarts.Add(function.Address);
        var discoveredCalls = new List<ulong>();
        var callNames = new List<string>();
        int unsupportedTotal = 0;

        void EnqueueBlock(ulong address)
        {
            if (pendingStarts.Add(address))
                queue.Enqueue(address);
        }

        while (queue.Count > 0 && blocks.Count < MaxBlocksPerFunction)
        {
            ulong start = queue.Dequeue();
            if (!blockStarts.Add(start) || !_elf.IsExecutableAddress(start))
                continue;

            var blockInstructions = new List<X64Instruction>();
            var successors = new List<ulong>();
            ulong pc = start;
            bool isReturn = false;

            for (int count = 0; count < MaxInstructionsPerBlock; count++)
            {
                if (pc != start && (blockStarts.Contains(pc) || pendingStarts.Contains(pc)))
                {
                    successors.Add(pc);
                    break;
                }
                if (!_elf.IsExecutableAddress(pc))
                    break;
                if (!_elf.TryReadVirtual(pc, 15, out byte[] bytes) || bytes.Length == 0)
                    break;
                X64Instruction instruction = X64Decoder.Decode(bytes, pc);
                blockInstructions.Add(instruction);
                if (instruction.IsUnsupported)
                    unsupportedTotal++;

                if (instruction.Flow == X64Flow.Call)
                {
                    if (instruction.DirectTarget is ulong callTarget)
                    {
                        string name = ResolveNameForTarget(callTarget);
                        if (!callNames.Contains(name))
                            callNames.Add(name);
                        if (_elf.IsExecutableAddress(callTarget) && string.IsNullOrEmpty(_elf.ResolveImportName(callTarget)))
                            discoveredCalls.Add(callTarget);
                    }
                    // Calls fall through.
                }
                else if (instruction.Flow == X64Flow.Jump)
                {
                    if (instruction.DirectTarget is ulong jumpTarget && _elf.IsExecutableAddress(jumpTarget))
                    {
                        bool externalNamed = _elf.ResolveName(jumpTarget) is string symbol && symbol != function.Name;
                        if (!externalNamed)
                        {
                            EnqueueBlock(jumpTarget);
                            successors.Add(jumpTarget);
                        }
                    }
                    break;
                }
                else if (instruction.Flow == X64Flow.Branch)
                {
                    if (instruction.DirectTarget is ulong branchTarget && _elf.IsExecutableAddress(branchTarget))
                    {
                        EnqueueBlock(branchTarget);
                        successors.Add(branchTarget);
                    }
                    pc += (ulong)Math.Max(1, instruction.Length);
                    if (_elf.IsExecutableAddress(pc))
                    {
                        EnqueueBlock(pc);
                        successors.Add(pc);
                    }
                    break;
                }
                else if (instruction.Flow is X64Flow.Return or X64Flow.Stop)
                {
                    isReturn = instruction.Flow == X64Flow.Return;
                    pc += (ulong)Math.Max(1, instruction.Length);
                    break;
                }

                pc += (ulong)Math.Max(1, instruction.Length);
            }

            if (blockInstructions.Count == 0)
                continue;
            blocks.Add(new NativeBlock
            {
                Start = start,
                End = pc,
                Instructions = blockInstructions,
                Successors = successors.Distinct().ToList(),
                IsReturn = isReturn,
            });
        }

        blocks.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        blockStarts = blocks.Select(block => block.Start).ToHashSet();
        foreach (NativeBlock block in blocks)
        {
            block.Successors.RemoveAll(successor => !blockStarts.Contains(successor));
            block.HasUnsupported = block.Instructions.Any(instruction => instruction.IsUnsupported);
            X64Instruction last = block.Instructions[^1];
            if (last.Flow is not (X64Flow.Branch or X64Flow.Jump or X64Flow.Return or X64Flow.Stop) &&
                block.End != 0 && blockStarts.Contains(block.End))
            {
                block.Successors.Add(block.End);
            }
        }

        ulong computedEnd = blocks.Count > 0 ? blocks.Max(block => block.End) : function.Address;
        ulong size = function.Size > 0
            ? Math.Max(function.Size, computedEnd > function.Address ? computedEnd - function.Address : 0)
            : computedEnd > function.Address ? computedEnd - function.Address : 0;

        NativeLiftResult lift = NativeLifter.Lift(_elf, function.Name, function.Address, blocks);
        var references = new List<NativeXrefRecord>();
        var stringReferences = new HashSet<string>(StringComparer.Ordinal);
        var instructions = new List<NativeInstructionRecord>();

        foreach (NativeBlock block in blocks)
        {
            foreach (X64Instruction instruction in block.Instructions)
            {
                string? annotation = instruction.IsUnsupported
                    ? $"unsupported: {instruction.UnsupportedReason}"
                    : null;
                if (instruction.DirectTarget is ulong direct && instruction.Flow is X64Flow.Call or X64Flow.Jump or X64Flow.Branch)
                {
                    string targetName = ResolveNameForTarget(direct);
                    if (annotation is null && instruction.Flow is X64Flow.Call or X64Flow.Jump)
                        annotation = $"-> {targetName}";

                    if (instruction.Flow == X64Flow.Call)
                    {
                        references.Add(new NativeXrefRecord(
                            instruction.Address,
                            function.Name,
                            direct,
                            "call",
                            targetName));
                    }
                    else if (instruction.Flow == X64Flow.Jump && !blockStarts.Contains(direct))
                    {
                        references.Add(new NativeXrefRecord(
                            instruction.Address,
                            function.Name,
                            direct,
                            "jump",
                            targetName));
                    }
                }

                if (instruction.RipTarget is ulong ripTarget)
                {
                    if (annotation is null)
                        annotation = $"-> {ResolveNameForTarget(ripTarget)}";
                    if (_elf.TryGetNearestString(ripTarget, out NativeStringInfo found))
                    {
                        string quoted = $"\"{found.Value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
                        stringReferences.Add(found.Value);
                        references.Add(new NativeXrefRecord(
                            instruction.Address,
                            function.Name,
                            ripTarget,
                            "string",
                            quoted));
                    }
                    else if (_elf.TryGetExactString(ripTarget, out string exactString))
                    {
                        stringReferences.Add(exactString);
                    }
                    else if (_elf.ResolveName(ripTarget) is string dataName)
                    {
                        references.Add(new NativeXrefRecord(
                            instruction.Address,
                            function.Name,
                            ripTarget,
                            "data",
                            dataName));
                    }
                }

                instructions.Add(new NativeInstructionRecord(
                    instruction.Address,
                    instruction.Length,
                    Convert.ToHexString(instruction.Bytes).ToLowerInvariant(),
                    instruction.Mnemonic,
                    instruction.OperandsText,
                    instruction.Text,
                    instruction.IsUnsupported,
                    annotation));
            }
        }

        var blockRecords = blocks.Select(block => new NativeBasicBlockRecord(
            block.Start,
            block.End,
            block.Successors,
            block.IsReturn,
            block.HasUnsupported,
            block.Instructions.Count)).ToList();

        string assembly = BuildAssemblyText(function, blocks);
        var detail = new NativeFunctionDetail(
            function.Address,
            function.Name,
            size,
            function.Source,
            function.IsExported,
            blockRecords,
            instructions,
            DeduplicateReferences(references),
            [],
            callNames.Distinct().ToList(),
            stringReferences.OrderBy(value => value, StringComparer.Ordinal).ToList(),
            lift.Source,
            assembly,
            lift.UnsupportedCount == 0 && unsupportedTotal == 0,
            lift.UnsupportedCount);

        return new AnalysisResult(detail, discoveredCalls);
    }

    private string ResolveNameForTarget(ulong address)
    {
        string? imported = _elf.ResolveImportName(address);
        if (!string.IsNullOrEmpty(imported))
            return imported + "@plt";
        if (_functions.TryGetValue(address, out MutableFunction? function) && function.Address == address)
            return function.Name;
        string? symbol = _elf.ResolveName(address);
        if (!string.IsNullOrEmpty(symbol))
            return symbol;
        if (_elf.TryGetNearestString(address, out NativeStringInfo found))
            return $"\"{found.Value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        if (_elf.IsExecutableAddress(address))
            return $"sub_{address:X}";
        return $"0x{address:X}";
    }

    private static List<NativeXrefRecord> DeduplicateReferences(List<NativeXrefRecord> references)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<NativeXrefRecord>();
        foreach (NativeXrefRecord reference in references
            .OrderBy(item => item.FromAddress)
            .ThenBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.TargetLabel, StringComparer.Ordinal))
        {
            string key = $"{reference.FromAddress:X}|{reference.Kind}|{reference.ToAddress:X}|{reference.TargetLabel}";
            if (seen.Add(key))
                result.Add(reference);
        }
        return result;
    }

    private static string BuildAssemblyText(MutableFunction function, IReadOnlyList<NativeBlock> blocks)
    {
        var builder = new StringBuilder();
        builder.Append("; ").Append(function.Name).Append(" @ 0x").Append(function.Address.ToString("X", CultureInfo.InvariantCulture)).AppendLine();
        var sorted = blocks.OrderBy(block => block.Start).ToList();
        foreach (NativeBlock block in sorted)
        {
            builder.Append("L_").Append(block.Start.ToString("X", CultureInfo.InvariantCulture)).AppendLine(":");
            foreach (X64Instruction instruction in block.Instructions)
            {
                builder.Append("  0x").Append(instruction.Address.ToString("X", CultureInfo.InvariantCulture))
                    .Append(": ");
                string bytesHex = Convert.ToHexString(instruction.Bytes).ToLowerInvariant();
                builder.Append(bytesHex.PadRight(22));
                builder.Append(' ').Append(instruction.Text);
                if (instruction.IsUnsupported)
                    builder.Append("  ; unsupported: ").Append(instruction.UnsupportedReason);
                builder.AppendLine();
            }
        }
        return builder.ToString();
    }

    public IReadOnlyList<NativeFunctionSummary> GetFunctions(string? filter, int offset, int limit)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeBinary));
            EnsureAnalyzed();
            string query = (filter ?? "").Trim();
            IEnumerable<MutableFunction> functions = _functions.Values
                .OrderBy(function => function.Address);
            if (query.Length > 0)
            {
                bool tryHex = query.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                string hex = tryHex ? query[2..] : query;
                bool parsedHex = ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong queryAddress);
                functions = functions.Where(function =>
                    function.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    function.Address.ToString("X", CultureInfo.InvariantCulture).Contains(hex, StringComparison.OrdinalIgnoreCase) ||
                    (parsedHex && function.Address == queryAddress));
            }
            List<NativeFunctionSummary> list = functions
                .Select(function => new NativeFunctionSummary(
                    function.Address,
                    function.Size,
                    function.Name,
                    function.Source,
                    function.IsExported))
                .Skip(Math.Max(0, offset))
                .Take(Math.Clamp(limit, 1, 500))
                .ToList();
            return list;
        }
    }

    public int CountFunctions(string? filter = null)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeBinary));
            EnsureAnalyzed();
            if (string.IsNullOrWhiteSpace(filter))
                return _functions.Count;
            string query = filter.Trim();
            bool tryHex = query.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            string hex = tryHex ? query[2..] : query;
            bool parsedHex = ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong queryAddress);
            return _functions.Values.Count(function =>
                function.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                function.Address.ToString("X", CultureInfo.InvariantCulture).Contains(hex, StringComparison.OrdinalIgnoreCase) ||
                (parsedHex && function.Address == queryAddress));
        }
    }

    public NativeFunctionDetail GetFunction(ulong address)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeBinary));
            EnsureAnalyzed();
            if (!_details.TryGetValue(address, out NativeFunctionDetail? detail))
            {
                if (!_elf.IsExecutableAddress(address))
                    throw new InvalidOperationException($"No executable function at 0x{address:X}.");
                MutableFunction? function;
                if (!_functions.TryGetValue(address, out function))
                {
                    function = new MutableFunction
                    {
                        Address = address,
                        Size = 0,
                        Name = $"sub_{address:X}",
                        Source = "address",
                        IsExported = false,
                    };
                    _functions[address] = function;
                }
                AnalysisResult result = AnalyzeFunction(function);
                detail = result.Detail;
                _details[address] = detail;
                if (function.Size == 0 && detail.Size > 0)
                    function.Size = detail.Size;
                foreach (NativeXrefRecord reference in detail.References)
                {
                    if (reference.Kind is "call" or "jump")
                    {
                        if (!_callersByTarget.TryGetValue(reference.ToAddress, out List<NativeXrefRecord>? list))
                        {
                            list = [];
                            _callersByTarget[reference.ToAddress] = list;
                        }
                        if (!list.Any(existing => existing.FromAddress == reference.FromAddress &&
                                                  existing.ToAddress == reference.ToAddress &&
                                                  existing.Kind == reference.Kind))
                        {
                            list.Add(reference);
                        }
                    }
                }
            }
            IReadOnlyList<NativeXrefRecord> callers = _callersByTarget.TryGetValue(address, out List<NativeXrefRecord>? found)
                ? found.OrderBy(item => item.FromAddress).ToList()
                : [];
            return detail with { Callers = callers };
        }
    }

    public IReadOnlyList<NativeStringInfo> GetStrings(string? filter, int offset, int limit)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeBinary));
        string query = (filter ?? "").Trim();
        IEnumerable<NativeStringInfo> strings = _elf.Strings;
        if (query.Length > 0)
            strings = strings.Where(s => s.Value.Contains(query, StringComparison.OrdinalIgnoreCase));
        return strings.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 1000)).ToList();
    }

    public int CountStrings(string? filter = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeBinary));
        if (string.IsNullOrWhiteSpace(filter))
            return _elf.Strings.Count;
        return _elf.Strings.Count(s => s.Value.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _elf.Dispose();
    }
}
