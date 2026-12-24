using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Anvil.Collections;
using Anvil.Memory;
using Anvil.Simd;

namespace GameBench.Engine;

/// <summary>
/// Memory scan engine backed by Anvil primitives:
/// - Anvil.Simd.SimdSpan pattern search (byte/SIMD skip + verify) for initial scans
/// - Anvil.Collections.MpMcRing job queue + worker threads for region chunk scanning
/// - Anvil.Memory.NativePool leases for chunk buffers (no per-byte GC allocation)
/// - Anvil.Interop.Isa is behind SimdSpan's width ladder
/// </summary>
public sealed class ScanEngine
{
    private readonly int _chunkSize;
    private readonly int _progressIntervalMs;
    private readonly int _maxWorkers;
    private readonly Func<MemoryRegion, bool>? _regionFilter;

    public ScanEngine(
        int chunkSize = 4 * 1024 * 1024,
        int progressIntervalMs = 100,
        int maxWorkers = 0,
        Func<MemoryRegion, bool>? regionFilter = null)
    {
        if (chunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        if (progressIntervalMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(progressIntervalMs));

        _chunkSize = chunkSize;
        _progressIntervalMs = progressIntervalMs;
        _maxWorkers = maxWorkers > 0 ? maxWorkers : Math.Clamp(Environment.ProcessorCount, 1, 8);
        _regionFilter = regionFilter;
    }

    public ScanSessionState StartScan(
        ProcessSession session,
        string sessionId,
        ScanValueType valueType,
        string valueText,
        int maxResults,
        Action<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        ScanScope scope = ScanScope.AllReadable)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (maxResults <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxResults), "maxResults must be positive.");

        ParsedQuery query = ParsedQuery.Parse(valueType, valueText);
        var state = new ScanSessionState
        {
            Id = sessionId,
            Pid = session.Pid,
            ValueType = valueType,
            ValueText = valueText,
            MaxResults = maxResults,
            Scope = scope,
            Regions = session.Regions,
            Query = query,
        };

        var regions = new List<MemoryRegion>();
        long workTotal = 0;
        foreach (MemoryRegion region in session.ReadableRegions)
        {
            if (_regionFilter is not null && !_regionFilter(region))
                continue;
            if (scope == ScanScope.WritableOnly && !region.IsWritable)
                continue;
            regions.Add(region);
            workTotal += region.Size;
        }

        RunInitialScan(session, regions, workTotal, state, query, progress, cancellationToken);
        state.InitialTruncated = state.Truncated;
        return state;
    }

    public void RefineScan(
        ProcessSession session,
        ScanSessionState state,
        ScanCompare compare,
        string? valueText,
        Action<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(state);

        string previousValueText = state.ValueText;
        ParsedQuery previousQuery = state.Query;
        bool previousTruncated = state.Truncated;
        ParsedQuery query = previousQuery;
        string effectiveText = previousValueText;
        bool exact = compare == ScanCompare.Exact;

        if (exact)
        {
            effectiveText = valueText ?? previousValueText;
            query = ParsedQuery.Parse(state.ValueType, effectiveText);
        }
        else if (!query.IsNumeric)
        {
            throw new InvalidOperationException(
                $"{compare} scans are only supported for numeric value types (current type: {state.ValueType}).");
        }

        int width = query.PatternLength;
        if (width <= 0)
            throw new InvalidOperationException("Previous scan has no match pattern.");

        List<ScanHit> previous = state.Hits;
        var next = new List<ScanHit>(Math.Min(previous.Count, state.MaxResults));
        byte[] scratch = new byte[width];
        int readableHits = 0;
        int firstReadError = 0;
        var progressState = new RefineProgressState { Total = previous.Count };
        bool truncated = false;

        using ProgressReporter? reporter = progress is null
            ? null
            : new ProgressReporter(
                progress,
                _progressIntervalMs,
                () => new ScanProgress(
                    Interlocked.Read(ref progressState.Processed),
                    progressState.Total,
                    Volatile.Read(ref progressState.Hits)));

        try
        {
            for (int i = 0; i < previous.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ScanHit hit = previous[i];
                Interlocked.Increment(ref progressState.Processed);

                if (!session.TryReadMemory(hit.Address, scratch, out int bytesRead, out int readError) ||
                    bytesRead < width)
                {
                    if (readError != 0 && firstReadError == 0)
                        firstReadError = readError;
                    continue;
                }

                readableHits++;
                bool matches;
                ulong currentRaw = 0;

                if (query.IsNumeric)
                {
                    currentRaw = query.ReadRaw(scratch);
                    matches = exact
                        ? currentRaw == query.NumericRaw
                        : query.Compare(compare, hit.RawValue, currentRaw);
                }
                else
                {
                    matches = query.MatchesAt(scratch, 0);
                }

                if (!matches)
                    continue;

                if (next.Count >= state.MaxResults)
                {
                    truncated = true;
                    break;
                }

                next.Add(new ScanHit(hit.Address, query.IsNumeric ? currentRaw : 0));
                Volatile.Write(ref progressState.Hits, next.Count);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        if (previous.Count > 0 && readableHits == 0 && firstReadError is 1 or 13 or 3)
        {
            throw new InvalidOperationException(
                ProcessSession.DescribeMemoryAccessError(session.Pid, firstReadError));
        }

        state.History.Add(new ScanHistoryEntry(previous, previousValueText, previousQuery, previousTruncated));
        while (state.History.Count > 20)
            state.History.RemoveAt(0);
        state.ValueText = effectiveText;
        state.Query = query;
        state.Hits = next;
        state.Truncated = truncated;
        SafeReport(progress, new ScanProgress(previous.Count, previous.Count, next.Count));
    }

    /// <summary>Restores the snapshot pushed by the most recent refine; returns false when history is empty.</summary>
    public bool UndoRefine(ScanSessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.History.Count == 0)
            return false;

        ScanHistoryEntry entry = state.History[^1];
        state.History.RemoveAt(state.History.Count - 1);
        state.Hits = entry.Hits;
        state.ValueText = entry.ValueText;
        state.Query = entry.Query;
        state.Truncated = entry.Truncated;
        return true;
    }

    /// <summary>
    /// Reads live values for every numeric hit and updates its stored raw baseline without discarding
    /// addresses. Used to see which candidate addresses move as the player acts in the game.
    /// </summary>
    public ScanRefreshResult RefreshValues(
        ProcessSession session,
        ScanSessionState state,
        Action<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(state);

        ParsedQuery query = state.Query;
        if (!query.IsNumeric)
        {
            throw new InvalidOperationException(
                "Refresh values is only supported for numeric scan sessions; use a refine scan for strings/byte patterns.");
        }

        int width = query.PatternLength;
        List<ScanHit> hits = state.Hits;
        byte[] scratch = new byte[width];
        int total = hits.Count;
        int readable = 0;
        int unreadable = 0;
        int changed = 0;
        int firstReadError = 0;
        var progressState = new RefreshProgressState { Total = total };

        using ProgressReporter? reporter = progress is null
            ? null
            : new ProgressReporter(
                progress,
                _progressIntervalMs,
                () => new ScanProgress(
                    Interlocked.Read(ref progressState.Processed),
                    total,
                    total));

        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanHit hit = hits[i];
            Interlocked.Increment(ref progressState.Processed);

            if (!session.TryReadMemory(hit.Address, scratch, out int bytesRead, out int readError) ||
                bytesRead < width)
            {
                unreadable++;
                if (readError != 0 && firstReadError == 0)
                    firstReadError = readError;
                continue;
            }

            readable++;
            ulong currentRaw = query.ReadRaw(scratch);
            if (currentRaw != hit.RawValue)
            {
                hits[i] = new ScanHit(hit.Address, currentRaw);
                changed++;
            }
        }

        if (total > 0 && readable == 0 && firstReadError is 1 or 13 or 3)
        {
            throw new InvalidOperationException(
                ProcessSession.DescribeMemoryAccessError(session.Pid, firstReadError));
        }

        SafeReport(progress, new ScanProgress(total, total, total));
        return new ScanRefreshResult(changed, unreadable);
    }

    private void RunInitialScan(
        ProcessSession session,
        List<MemoryRegion> readableRegions,
        long workTotal,
        ScanSessionState state,
        ParsedQuery query,
        Action<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (readableRegions.Count == 0 || workTotal <= 0)
        {
            state.Hits = [];
            state.Truncated = false;
            SafeReport(progress, new ScanProgress(0, 0, 0));
            return;
        }

        int overlap = Math.Max(0, query.PatternLength - 1);
        long chunkCount = 0;
        foreach (MemoryRegion region in readableRegions)
            chunkCount += (region.Size + _chunkSize - 1) / _chunkSize;

        int workerCount = (int)Math.Min(Math.Min(_maxWorkers, Environment.ProcessorCount), Math.Max(1, chunkCount));
        workerCount = Math.Max(1, workerCount);

        var ctx = new ScanContext
        {
            Session = session,
            Query = query,
            MaxResults = state.MaxResults,
            Cancellation = cancellationToken,
            WorkTotal = workTotal,
            WorkerHits = new List<ScanHit>[workerCount],
            Errors = new Exception?[workerCount],
        };

        using var queue = new MpMcRing<ChunkJob>(256);
        var threads = new Thread[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            int workerIndex = i;
            threads[i] = new Thread(() => WorkerLoop(queue, ctx, workerIndex))
            {
                IsBackground = true,
                Name = $"gamebench-scan-{workerIndex}",
            };
        }

        for (int i = 0; i < threads.Length; i++)
            threads[i].Start();

        bool canceled = false;
        using (progress is null
            ? null
            : new ProgressReporter(
                progress,
                _progressIntervalMs,
                () => new ScanProgress(
                    Interlocked.Read(ref ctx.BytesScanned),
                    ctx.WorkTotal,
                    Math.Min(Volatile.Read(ref ctx.TotalHits), ctx.MaxResults))))
        {
            try
            {
                foreach (MemoryRegion region in readableRegions)
                {
                    for (long address = region.Start; address < region.End; address += _chunkSize)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        long remaining = region.End - address;
                        int chunkLength = (int)Math.Min(_chunkSize, remaining);
                        int readLength = (int)Math.Min((long)chunkLength + overlap, remaining);
                        var job = new ChunkJob
                        {
                            Address = address,
                            Length = chunkLength,
                            ReadLength = readLength,
                        };

                        while (!queue.TryEnqueue(in job))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (Volatile.Read(ref ctx.Failed) != 0)
                                break;
                            Thread.Yield();
                        }

                        if (Volatile.Read(ref ctx.Failed) != 0)
                            break;
                    }

                    if (Volatile.Read(ref ctx.Failed) != 0)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            finally
            {
                Volatile.Write(ref ctx.ProducerDone, 1);
            }

            foreach (Thread thread in threads)
                thread.Join();
        }

        Exception? firstError = null;
        foreach (Exception? error in ctx.Errors)
        {
            if (error is not null)
            {
                firstError = error;
                break;
            }
        }

        if (firstError is not null)
            ExceptionDispatchInfo.Capture(firstError).Throw();

        if (canceled || cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);

        if (Interlocked.Read(ref ctx.BytesRead) == 0)
        {
            throw new InvalidOperationException(
                ProcessSession.DescribeMemoryAccessError(
                    session.Pid,
                    Volatile.Read(ref ctx.FirstReadError)));
        }

        int capacity = (int)Math.Min(state.MaxResults, Math.Max(1, Volatile.Read(ref ctx.TotalHits)));
        var all = new List<ScanHit>(Math.Min(capacity, 4096));
        foreach (List<ScanHit>? workerHits in ctx.WorkerHits)
        {
            if (workerHits is null)
                continue;
            all.AddRange(workerHits);
        }

        all.Sort(static (left, right) => left.Address.CompareTo(right.Address));
        if (all.Count > state.MaxResults)
        {
            all.RemoveRange(state.MaxResults, all.Count - state.MaxResults);
            state.Truncated = true;
        }
        else
        {
            state.Truncated = Volatile.Read(ref ctx.Truncated) != 0;
        }

        state.Hits = all;
        SafeReport(progress, new ScanProgress(workTotal, workTotal, all.Count));
    }

    private static void WorkerLoop(MpMcRing<ChunkJob> queue, ScanContext ctx, int workerIndex)
    {
        var localHits = new List<ScanHit>();
        try
        {
            using var pool = new NativePool();
            while (true)
            {
                if (ctx.Cancellation.IsCancellationRequested || Volatile.Read(ref ctx.Failed) != 0)
                    break;

                if (queue.TryDequeue(out ChunkJob job))
                {
                    ProcessChunk(ctx, pool, in job, localHits);
                    continue;
                }

                if (Volatile.Read(ref ctx.ProducerDone) != 0)
                {
                    if (!queue.TryDequeue(out ChunkJob leftover))
                        break;

                    ProcessChunk(ctx, pool, in leftover, localHits);
                    continue;
                }

                Thread.Yield();
            }
        }
        catch (Exception ex)
        {
            ctx.Errors[workerIndex] = ex;
            Volatile.Write(ref ctx.Failed, 1);
        }
        finally
        {
            ctx.WorkerHits[workerIndex] = localHits;
        }
    }

    private static void ProcessChunk(
        ScanContext ctx,
        NativePool pool,
        in ChunkJob job,
        List<ScanHit> localHits)
    {
        if (ctx.Cancellation.IsCancellationRequested || Volatile.Read(ref ctx.Failed) != 0)
            return;

        using PoolLease lease = pool.Rent((nuint)job.ReadLength);
        Span<byte> buffer = lease.AsSpan();
        bool read = ctx.Session.TryReadMemory(
            job.Address,
            buffer[..job.ReadLength],
            out int bytesRead,
            out int readError);
        Interlocked.Add(ref ctx.BytesScanned, job.Length);

        if (!read || bytesRead <= 0)
        {
            if (readError != 0)
                Interlocked.CompareExchange(ref ctx.FirstReadError, readError, 0);
            return;
        }

        Interlocked.Add(ref ctx.BytesRead, bytesRead);

        ParsedQuery query = ctx.Query;
        int patternLength = query.PatternLength;
        int maxStart = Math.Min(job.Length, bytesRead - patternLength + 1);
        if (maxStart <= 0)
            return;

        ReadOnlySpan<byte> data = buffer[..bytesRead];
        if (query.IsRange)
        {
            int offset = 0;
            while (offset < maxStart)
            {
                if ((offset & 0x3FFF) == 0 &&
                    (ctx.Cancellation.IsCancellationRequested || Volatile.Read(ref ctx.Failed) != 0))
                {
                    return;
                }

                ReadOnlySpan<byte> candidate = data.Slice(offset, patternLength);
                if (query.RangeContains(candidate))
                {
                    int slot = Interlocked.Increment(ref ctx.TotalHits);
                    if (slot > ctx.MaxResults)
                    {
                        Volatile.Write(ref ctx.Truncated, 1);
                        break;
                    }

                    localHits.Add(new ScanHit(job.Address + offset, query.ReadRaw(candidate)));
                }

                offset++;
            }

            return;
        }

        int search = 0;
        while (search < maxStart)
        {
            if (ctx.Cancellation.IsCancellationRequested || Volatile.Read(ref ctx.Failed) != 0)
                return;

            int found = query.FindNextMatch(data, search);
            if (found < 0 || found >= maxStart)
                break;

            int slot = Interlocked.Increment(ref ctx.TotalHits);
            if (slot > ctx.MaxResults)
            {
                Volatile.Write(ref ctx.Truncated, 1);
                break;
            }

            localHits.Add(new ScanHit(job.Address + found, query.IsNumeric ? query.NumericRaw : 0));
            search = found + 1;
        }
    }

    private static void SafeReport(Action<ScanProgress>? progress, ScanProgress value)
    {
        if (progress is null)
            return;

        try
        {
            progress(value);
        }
        catch
        {
            // Progress observers must not fail a scan.
        }
    }

    private struct ChunkJob
    {
        public long Address;
        public int Length;
        public int ReadLength;
    }

    private sealed class ScanContext
    {
        public required ProcessSession Session { get; init; }
        public required ParsedQuery Query { get; init; }
        public required int MaxResults { get; init; }
        public required CancellationToken Cancellation { get; init; }
        public required List<ScanHit>[] WorkerHits { get; init; }
        public required Exception?[] Errors { get; init; }
        public long WorkTotal;
        public long BytesScanned;
        public long BytesRead;
        public int FirstReadError;
        public int TotalHits;
        public int Truncated;
        public int ProducerDone;
        public int Failed;
    }

    private sealed class RefineProgressState
    {
        public long Processed;
        public long Total;
        public int Hits;
    }

    private sealed class RefreshProgressState
    {
        public long Processed;
        public long Total;
    }

    private sealed class ProgressReporter : IDisposable
    {
        private readonly Timer? _timer;

        public ProgressReporter(
            Action<ScanProgress> callback,
            int intervalMs,
            Func<ScanProgress> snapshot)
        {
            _timer = new Timer(
                static state =>
                {
                    var (cb, snap) = ((Action<ScanProgress>, Func<ScanProgress>))state!;
                    try
                    {
                        cb(snap());
                    }
                    catch
                    {
                        // ignore observer errors
                    }
                },
                (callback, snapshot),
                intervalMs,
                intervalMs);
        }

        public void Dispose() => _timer?.Dispose();
    }

    /// <summary>Parsed numeric/value/pattern query for one scan session.</summary>
    internal sealed class ParsedQuery
    {
        private ParsedQuery(
            ScanValueType type,
            string valueText,
            byte[] patternValues,
            byte[] patternMask,
            bool hasWildcards,
            bool isNumeric,
            ulong numericRaw,
            bool isRange = false,
            ulong rangeMinRaw = 0,
            ulong rangeMaxRaw = 0)
        {
            Type = type;
            ValueText = valueText;
            PatternValues = patternValues;
            PatternMask = patternMask;
            HasWildcards = hasWildcards;
            IsNumeric = isNumeric;
            NumericRaw = numericRaw;
            IsRange = isRange;
            RangeMinRaw = rangeMinRaw;
            RangeMaxRaw = rangeMaxRaw;
        }

        public ScanValueType Type { get; }
        public string ValueText { get; }
        public byte[] PatternValues { get; }
        public byte[] PatternMask { get; }
        public bool HasWildcards { get; }
        public bool IsNumeric { get; }
        public ulong NumericRaw { get; }
        public bool IsRange { get; }
        public ulong RangeMinRaw { get; }
        public ulong RangeMaxRaw { get; }
        public int PatternLength => PatternValues.Length;

        public static ParsedQuery Parse(ScanValueType type, string valueText)
        {
            if (string.IsNullOrEmpty(valueText))
                throw new ArgumentException("Scan value must not be empty.", nameof(valueText));

            if (IsNumericType(type))
                return ParseNumeric(type, valueText);

            if (type == ScanValueType.Utf8String)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(valueText);
                if (bytes.Length == 0 || bytes.Length > 4096)
                    throw new ArgumentException("UTF-8 scan string must be between 1 and 4096 bytes.", nameof(valueText));
                return new ParsedQuery(type, valueText, bytes, AllOnes(bytes.Length), false, false, 0);
            }

            if (type == ScanValueType.Utf16String)
            {
                byte[] bytes = Encoding.Unicode.GetBytes(valueText);
                if (bytes.Length == 0 || bytes.Length > 4096)
                    throw new ArgumentException("UTF-16 scan string must be between 1 and 2048 characters.", nameof(valueText));
                return new ParsedQuery(type, valueText, bytes, AllOnes(bytes.Length), false, false, 0);
            }

            if (type == ScanValueType.BytePattern)
                return ParseBytePattern(valueText);

            throw new ArgumentException($"Unsupported scan value type: {type}.", nameof(type));
        }

        private static ParsedQuery ParseNumeric(ScanValueType type, string valueText)
        {
            string text = valueText.Trim();
            int width = NumericWidth(type);
            int rangeIndex = text.IndexOf("..", StringComparison.Ordinal);
            if (rangeIndex >= 0)
            {
                string minText = text[..rangeIndex].Trim();
                string maxText = text[(rangeIndex + 2)..].Trim();
                if (minText.Length == 0 || maxText.Length == 0)
                    throw new ArgumentException($"Range '{valueText}' needs both minimum and maximum (use e.g. 36.5..37.5).", nameof(valueText));

                ulong minRaw = ParseNumericRaw(type, minText, valueText);
                ulong maxRaw = ParseNumericRaw(type, maxText, valueText);
                if (CompareRaw(type, minRaw, maxRaw) > 0)
                    throw new ArgumentException($"Range minimum must not be greater than maximum ('{valueText}').", nameof(valueText));

                byte[] rangeBytes = new byte[width];
                for (int i = 0; i < width; i++)
                    rangeBytes[i] = (byte)(minRaw >> (8 * i));
                return new ParsedQuery(type, valueText, rangeBytes, AllOnes(width), false, true, 0, true, minRaw, maxRaw);
            }

            ulong raw = ParseNumericRaw(type, text, valueText);
            byte[] bytes = new byte[width];
            for (int i = 0; i < width; i++)
                bytes[i] = (byte)(raw >> (8 * i));

            ulong masked = width == 8 ? raw : raw & ((1UL << (width * 8)) - 1);
            return new ParsedQuery(type, valueText, bytes, AllOnes(width), false, true, masked);
        }

        private static ulong ParseNumericRaw(ScanValueType type, string text, string valueText)
        {
            switch (type)
            {
                case ScanValueType.U8:
                    return ParseUnsigned(text, byte.MaxValue, type);
                case ScanValueType.I8:
                    return unchecked((ulong)(byte)ParseSigned(text, sbyte.MinValue, sbyte.MaxValue, type));
                case ScanValueType.U16:
                    return ParseUnsigned(text, ushort.MaxValue, type);
                case ScanValueType.I16:
                    return unchecked((ulong)(ushort)ParseSigned(text, short.MinValue, short.MaxValue, type));
                case ScanValueType.U32:
                    return ParseUnsigned(text, uint.MaxValue, type);
                case ScanValueType.I32:
                    return unchecked((ulong)(uint)ParseSigned(text, int.MinValue, int.MaxValue, type));
                case ScanValueType.U64:
                    if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong raw64))
                        throw new ArgumentException($"Value '{valueText}' is not a valid {type}.", nameof(valueText));
                    return raw64;
                case ScanValueType.I64:
                    if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed64))
                        throw new ArgumentException($"Value '{valueText}' is not a valid {type}.", nameof(valueText));
                    return unchecked((ulong)signed64);
                case ScanValueType.F32:
                    if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                        throw new ArgumentException($"Value '{valueText}' is not a valid {type}.", nameof(valueText));
                    return BitConverter.SingleToUInt32Bits(f);
                case ScanValueType.F64:
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                        throw new ArgumentException($"Value '{valueText}' is not a valid {type}.", nameof(valueText));
                    return unchecked((ulong)BitConverter.DoubleToInt64Bits(d));
                default:
                    throw new ArgumentException($"Unsupported numeric type: {type}.", nameof(valueText));
            }
        }

        public bool RangeContains(ReadOnlySpan<byte> bytes) => RangeContainsRaw(ReadRaw(bytes));

        public bool RangeContainsRaw(ulong raw)
        {
            if (Type == ScanValueType.F32 && float.IsNaN(BitConverter.UInt32BitsToSingle((uint)raw)))
                return false;
            if (Type == ScanValueType.F64 && double.IsNaN(BitConverter.Int64BitsToDouble(unchecked((long)raw))))
                return false;
            return CompareRaw(Type, raw, RangeMinRaw) >= 0 && CompareRaw(Type, raw, RangeMaxRaw) <= 0;
        }

        private static ParsedQuery ParseBytePattern(string valueText)
        {
            string[] tokens = valueText.Split(
                [' ', '\t', '\r', '\n', ','],
                StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                throw new ArgumentException("Byte pattern must contain at least one token.", nameof(valueText));
            if (tokens.Length > 4096)
                throw new ArgumentException("Byte pattern is too long (max 4096 tokens).", nameof(valueText));

            byte[] values = new byte[tokens.Length];
            byte[] mask = new byte[tokens.Length];
            int literalCount = 0;

            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i];
                if (token is "?" or "??" or "*")
                {
                    mask[i] = 0;
                    continue;
                }

                if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    token = token[2..];

                if (token.Length != 2 ||
                    !byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value))
                {
                    throw new ArgumentException($"Invalid byte pattern token '{tokens[i]}' (use hex like '48 8B ?? 05').", nameof(valueText));
                }

                values[i] = value;
                mask[i] = 1;
                literalCount++;
            }

            if (literalCount == 0)
                throw new ArgumentException("Byte pattern must contain at least one literal byte.", nameof(valueText));

            return new ParsedQuery(
                ScanValueType.BytePattern,
                valueText,
                values,
                mask,
                literalCount != tokens.Length,
                false,
                0);
        }

        private static byte[] AllOnes(int length)
        {
            byte[] mask = new byte[length];
            Array.Fill(mask, (byte)1);
            return mask;
        }

        private static bool IsNumericType(ScanValueType type) =>
            type is ScanValueType.U8 or ScanValueType.I8 or ScanValueType.U16 or ScanValueType.I16
                or ScanValueType.U32 or ScanValueType.I32 or ScanValueType.U64 or ScanValueType.I64
                or ScanValueType.F32 or ScanValueType.F64;

        private static int NumericWidth(ScanValueType type) => type switch
        {
            ScanValueType.U8 or ScanValueType.I8 => 1,
            ScanValueType.U16 or ScanValueType.I16 => 2,
            ScanValueType.U32 or ScanValueType.I32 or ScanValueType.F32 => 4,
            ScanValueType.U64 or ScanValueType.I64 or ScanValueType.F64 => 8,
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };

        private static ulong ParseUnsigned(string text, ulong max, ScanValueType type)
        {
            if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value) || value > max)
                throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
            return value;
        }

        private static long ParseSigned(string text, long min, long max, ScanValueType type)
        {
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ||
                value < min || value > max)
            {
                throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
            }

            return value;
        }

        public ulong ReadRaw(ReadOnlySpan<byte> bytes)
        {
            int width = PatternLength;
            ulong raw = 0;
            for (int i = width - 1; i >= 0; i--)
                raw = (raw << 8) | bytes[i];
            return width == 8 ? raw : raw & ((1UL << (width * 8)) - 1);
        }

        public bool MatchesAt(ReadOnlySpan<byte> data, int offset)
        {
            int length = PatternLength;
            if (offset < 0 || offset + length > data.Length)
                return false;

            if (!HasWildcards)
                return data.Slice(offset, length).SequenceEqual(PatternValues);

            for (int i = 0; i < length; i++)
            {
                if (PatternMask[i] != 0 && data[offset + i] != PatternValues[i])
                    return false;
            }

            return true;
        }

        /// <summary>Find the next full-pattern match at or after startOffset; returns -1 if none.</summary>
        public int FindNextMatch(ReadOnlySpan<byte> data, int startOffset)
        {
            int length = PatternLength;
            if (length == 0 || data.Length < length || startOffset < 0 || startOffset > data.Length - length)
                return -1;

            int anchor = 0;
            while (anchor < length && PatternMask[anchor] == 0)
                anchor++;
            if (anchor >= length)
                return -1;

            byte anchorByte = PatternValues[anchor];
            int searchIndex = startOffset + anchor;
            while (searchIndex < data.Length)
            {
                int hit = SimdSpan.IndexOf(data[searchIndex..], anchorByte);
                if (hit < 0)
                    return -1;

                int candidate = searchIndex + hit - anchor;
                if (candidate + length > data.Length)
                    return -1;

                if (candidate >= startOffset && MatchesAt(data, candidate))
                    return candidate;

                searchIndex = searchIndex + hit + 1;
            }

            return -1;
        }

        public bool Compare(ScanCompare compare, ulong previousRaw, ulong currentRaw)
        {
            if (!IsNumeric)
                throw new InvalidOperationException("Numeric comparison requested for a non-numeric scan.");

            return compare switch
            {
                ScanCompare.Exact => IsRange ? RangeContainsRaw(currentRaw) : currentRaw == NumericRaw,
                ScanCompare.Changed => currentRaw != previousRaw,
                ScanCompare.Unchanged => currentRaw == previousRaw,
                ScanCompare.Increased => CompareValues(currentRaw, previousRaw) > 0,
                ScanCompare.Decreased => CompareValues(currentRaw, previousRaw) < 0,
                _ => throw new ArgumentOutOfRangeException(nameof(compare)),
            };
        }

        private int CompareValues(ulong left, ulong right) => CompareRaw(Type, left, right);

        private static int CompareRaw(ScanValueType type, ulong left, ulong right)
        {
            switch (type)
            {
                case ScanValueType.U8:
                    return ((byte)left).CompareTo((byte)right);
                case ScanValueType.I8:
                    return unchecked((sbyte)(byte)left).CompareTo(unchecked((sbyte)(byte)right));
                case ScanValueType.U16:
                    return ((ushort)left).CompareTo((ushort)right);
                case ScanValueType.I16:
                    return unchecked((short)(ushort)left).CompareTo(unchecked((short)(ushort)right));
                case ScanValueType.U32:
                    return ((uint)left).CompareTo((uint)right);
                case ScanValueType.I32:
                    return unchecked((int)(uint)left).CompareTo(unchecked((int)(uint)right));
                case ScanValueType.U64:
                    return left.CompareTo(right);
                case ScanValueType.I64:
                    return unchecked((long)left).CompareTo(unchecked((long)right));
                case ScanValueType.F32:
                {
                    float a = BitConverter.UInt32BitsToSingle((uint)left);
                    float b = BitConverter.UInt32BitsToSingle((uint)right);
                    return CompareFloat(a, b);
                }
                case ScanValueType.F64:
                {
                    double a = BitConverter.Int64BitsToDouble(unchecked((long)left));
                    double b = BitConverter.Int64BitsToDouble(unchecked((long)right));
                    return CompareDouble(a, b);
                }
                default:
                    throw new InvalidOperationException($"Type {type} is not numeric.");
            }
        }

        private static int CompareFloat(float left, float right)
        {
            if (float.IsNaN(left) || float.IsNaN(right))
                return 0;
            return left < right ? -1 : left > right ? 1 : 0;
        }

        private static int CompareDouble(double left, double right)
        {
            if (double.IsNaN(left) || double.IsNaN(right))
                return 0;
            return left < right ? -1 : left > right ? 1 : 0;
        }
    }
}
