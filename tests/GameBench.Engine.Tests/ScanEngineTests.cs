using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Anvil.Memory;
using GameBench.Engine;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace GameBench.Engine.Tests;

public class ScanEngineTests
{
    private const long U32Offset = 0x100;
    private const long SecondU32Offset = 0x104;
    private const long StringOffset = 0x200;
    private const long Utf16Offset = 0x280;
    private const long PatternOffset = 0x300;
    private const long FloatOffset = 0x400;
    private const long DoubleOffset = 0x408;
    private const long U64Offset = 0x108;
    private const long PointerOneOffset = 0x600;
    private const long PointerTwoOffset = 0x610;

    [Fact]
    public void ListProcesses_And_Open_FindFixture()
    {
        using var fixture = new FixtureProcess();
        IReadOnlyList<ProcessInfo> processes = ProcessSession.ListProcesses();

        ProcessInfo? fixtureProcess = null;
        foreach (ProcessInfo process in processes)
        {
            if (process.Pid == fixture.Pid)
            {
                fixtureProcess = process;
                break;
            }
        }

        Assert.NotNull(fixtureProcess);
        Assert.Contains("GameBench.ScanFixture", fixtureProcess!.Cmdline);
        Assert.Contains("dotnet", fixtureProcess.Executable, StringComparison.OrdinalIgnoreCase);
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        Assert.Equal(fixture.Pid, session.Pid);
        Assert.NotEmpty(session.Name);
        Assert.True(session.ReadableRegions.Count > 0);
        Assert.True(session.ReadableBytes > 0);
        Assert.Equal(session.Regions.Count, session.Summary.TotalRegions);
        Assert.Equal(session.ReadableRegions.Count, session.Summary.ReadableRegions);
    }

    [Fact]
    public void ReadWriteMemory_RoundTrips()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        long address = fixture.BaseAddress + SecondU32Offset;
        var buffer = new byte[4];

        Assert.Equal(4, session.ReadMemory(address, buffer));
        Assert.Equal(0x2468ACE0u, BinaryPrimitives.ReadUInt32LittleEndian(buffer));

        byte[] replacement = [0x78, 0x56, 0x34, 0x12];
        session.WriteMemory(address, replacement);

        Assert.Equal(4, session.ReadMemory(address, buffer));
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(buffer));
    }

    [Fact]
    public void InitialScan_FindsTypedStringsAndWildcardPattern()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 256 * 1024, progressIntervalMs: 20, maxWorkers: 4);

        ScanSessionState u32 = engine.StartScan(
            session,
            "u32",
            ScanValueType.U32,
            unchecked((uint)0x13579BDF).ToString(CultureInfo.InvariantCulture),
            maxResults: 10_000);

        Assert.Contains(u32.Hits, hit => hit.Address == fixture.BaseAddress + U32Offset);
        Assert.False(u32.Truncated);

        ScanSessionState u64 = engine.StartScan(
            session,
            "u64",
            ScanValueType.U64,
            0xFEDCBA9876543210UL.ToString(CultureInfo.InvariantCulture),
            maxResults: 10_000);

        Assert.Contains(u64.Hits, hit => hit.Address == fixture.BaseAddress + U64Offset);

        ScanSessionState pattern = engine.StartScan(
            session,
            "pattern",
            ScanValueType.BytePattern,
            "DE AD ?? EF",
            maxResults: 10_000);

        Assert.Contains(pattern.Hits, hit => hit.Address == fixture.BaseAddress + PatternOffset);

        ScanSessionState utf8 = engine.StartScan(
            session,
            "utf8",
            ScanValueType.Utf8String,
            "GameBenchUniqMarker-7f3a",
            maxResults: 10_000);

        Assert.Contains(utf8.Hits, hit => hit.Address == fixture.BaseAddress + StringOffset);

        ScanSessionState utf16 = engine.StartScan(
            session,
            "utf16",
            ScanValueType.Utf16String,
            "GameBenchUTF16-91c2",
            maxResults: 10_000);

        Assert.Contains(utf16.Hits, hit => hit.Address == fixture.BaseAddress + Utf16Offset);

        ScanSessionState f32 = engine.StartScan(
            session,
            "f32",
            ScanValueType.F32,
            "123.5",
            maxResults: 10_000);

        Assert.Contains(f32.Hits, hit => hit.Address == fixture.BaseAddress + FloatOffset);

        ScanSessionState f64 = engine.StartScan(
            session,
            "f64",
            ScanValueType.F64,
            "456.75",
            maxResults: 10_000);

        Assert.Contains(f64.Hits, hit => hit.Address == fixture.BaseAddress + DoubleOffset);
    }

    [Fact]
    public void PatternLongerThanChunk_StillFindsAcrossChunkBoundaries()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        long markerAddress = fixture.BaseAddress + StringOffset;
        var engine = new ScanEngine(
            chunkSize: 8,
            progressIntervalMs: 50,
            maxWorkers: 2,
            regionFilter: region => region.Start <= markerAddress && markerAddress < region.End);

        ScanSessionState state = engine.StartScan(
            session,
            "tiny-chunk",
            ScanValueType.Utf8String,
            "GameBenchUniqMarker-7f3a",
            maxResults: 100);

        Assert.Contains(state.Hits, hit => hit.Address == fixture.BaseAddress + StringOffset);
    }

    [Fact]
    public void Refine_TracksIncreasedUnchangedChangedAndExact()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 512 * 1024, progressIntervalMs: 20, maxWorkers: 2);

        ScanSessionState state = engine.StartScan(
            session,
            "refine",
            ScanValueType.U32,
            unchecked((uint)0x13579BDF).ToString(CultureInfo.InvariantCulture),
            maxResults: 10_000);

        long target = fixture.BaseAddress + U32Offset;
        Assert.Contains(state.Hits, hit => hit.Address == target);

        // Change the target value to a larger one.
        const uint increasedValue = 0x13579C00;
        session.WriteMemory(target, BitConverter.GetBytes(increasedValue));

        engine.RefineScan(session, state, ScanCompare.Increased, null);
        Assert.Contains(state.Hits, hit => hit.Address == target);
        Assert.Contains(state.Hits, hit => hit.RawValue == increasedValue);

        engine.RefineScan(session, state, ScanCompare.Unchanged, null);
        Assert.Contains(state.Hits, hit => hit.Address == target);

        engine.RefineScan(session, state, ScanCompare.Changed, null);
        Assert.DoesNotContain(state.Hits, hit => hit.Address == target);

        // Exact refine against a newly written value.
        long exactTarget = fixture.BaseAddress + SecondU32Offset;
        ScanSessionState exactState = engine.StartScan(
            session,
            "exact",
            ScanValueType.U32,
            0x2468ACE0u.ToString(CultureInfo.InvariantCulture),
            maxResults: 10_000);
        Assert.Contains(exactState.Hits, hit => hit.Address == exactTarget);

        const uint newValue = 0xCAFEBABE;
        session.WriteMemory(exactTarget, BitConverter.GetBytes(newValue));
        engine.RefineScan(
            session,
            exactState,
            ScanCompare.Exact,
            newValue.ToString(CultureInfo.InvariantCulture));

        Assert.Contains(exactState.Hits, hit => hit.Address == exactTarget);
        Assert.Equal(newValue, exactState.Hits.Single(hit => hit.Address == exactTarget).RawValue);
    }

    [Fact]
    public void WritableScope_RefreshValues_And_UndoRefine()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 512 * 1024, progressIntervalMs: 20, maxWorkers: 2);
        long target = fixture.BaseAddress + U32Offset;
        const uint initial = 0x13579BDF;

        ScanSessionState state = engine.StartScan(
            session,
            "writable",
            ScanValueType.U32,
            initial.ToString(CultureInfo.InvariantCulture),
            maxResults: 10_000,
            scope: ScanScope.WritableOnly);

        Assert.Equal(ScanScope.WritableOnly, state.Scope);
        Assert.Equal(0, state.HistoryDepth);
        Assert.NotEmpty(state.Regions);
        Assert.Contains(state.Hits, hit => hit.Address == target && hit.RawValue == initial);
        foreach (ScanHit hit in state.Hits)
        {
            MemoryRegion? region = session.Regions.FirstOrDefault(
                candidate => candidate.Start <= hit.Address && hit.Address < candidate.End);
            Assert.NotNull(region);
            Assert.True(region!.IsWritable, $"WritableOnly returned a hit outside writable memory: 0x{hit.Address:X}");
        }

        // Change the value and refine Changed: the target survives with its new raw value and history captures the old state.
        const uint changed = initial + 10;
        session.WriteMemory(target, BitConverter.GetBytes(changed));
        engine.RefineScan(session, state, ScanCompare.Changed, null);
        Assert.Equal(1, state.HistoryDepth);
        Assert.Contains(state.Hits, hit => hit.Address == target && hit.RawValue == changed);

        // RefreshValues re-reads live values and reports how many changed relative to the stored baseline.
        const uint changedAgain = changed + 25;
        session.WriteMemory(target, BitConverter.GetBytes(changedAgain));
        ScanRefreshResult refresh = engine.RefreshValues(session, state);
        Assert.True(refresh.ChangedCount >= 1);
        Assert.Equal(0, refresh.UnreadableCount);
        Assert.Contains(state.Hits, hit => hit.Address == target && hit.RawValue == changedAgain);

        // UndoRestore brings back the pre-refine hit list/baseline, so a later live refresh sees the current memory as changed.
        Assert.True(engine.UndoRefine(state));
        Assert.Equal(0, state.HistoryDepth);
        Assert.Contains(state.Hits, hit => hit.Address == target && hit.RawValue == initial);
        Assert.False(engine.UndoRefine(state));

        ScanRefreshResult refreshAfterUndo = engine.RefreshValues(session, state);
        Assert.Contains(state.Hits, hit => hit.Address == target && hit.RawValue == changedAgain);
        Assert.True(refreshAfterUndo.ChangedCount >= 1);
    }

    [Fact]
    public void NumericRangeScan_MatchesInclusiveValuesAndRefines()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 512 * 1024, progressIntervalMs: 20, maxWorkers: 2);

        long floatAddress = fixture.BaseAddress + FloatOffset;
        ScanSessionState f32 = engine.StartScan(
            session,
            "range-f32",
            ScanValueType.F32,
            "123.49..123.51",
            maxResults: 50_000,
            scope: ScanScope.WritableOnly);
        Assert.Contains(f32.Hits, hit => hit.Address == floatAddress);
        uint raw123 = f32.Hits.Single(hit => hit.Address == floatAddress).RawValue is var raw && raw <= uint.MaxValue
            ? (uint)raw
            : 0;
        Assert.Equal(123.5f, BitConverter.UInt32BitsToSingle(raw123));

        session.WriteMemory(floatAddress, BitConverter.GetBytes(130.25f));
        engine.RefineScan(session, f32, ScanCompare.Increased, null);
        Assert.Contains(f32.Hits, hit => hit.Address == floatAddress);

        long doubleAddress = fixture.BaseAddress + DoubleOffset;
        ScanSessionState f64 = engine.StartScan(
            session,
            "range-f64",
            ScanValueType.F64,
            "456.74..456.76",
            maxResults: 50_000,
            scope: ScanScope.WritableOnly);
        Assert.Contains(f64.Hits, hit => hit.Address == doubleAddress);

        long u32Address = fixture.BaseAddress + U32Offset;
        ScanSessionState u32 = engine.StartScan(
            session,
            "range-u32",
            ScanValueType.U32,
            "324508000..324509000",
            maxResults: 50_000,
            scope: ScanScope.WritableOnly);
        ScanHit target = Assert.Single(u32.Hits, hit => hit.Address == u32Address);
        Assert.Equal(0x13579BDFu, (uint)target.RawValue);

        Assert.Throws<ArgumentException>(() =>
            engine.StartScan(session, "bad-range", ScanValueType.F32, "10..5", maxResults: 100));
    }

    [Fact]
    public void MaxResults_CapsHitsAndMarksTruncated()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 256 * 1024, progressIntervalMs: 20, maxWorkers: 2);

        ScanSessionState state = engine.StartScan(session, "cap", ScanValueType.U8, "0", maxResults: 10);

        Assert.Equal(10, state.Hits.Count);
        Assert.True(state.Truncated);
    }

    [Fact]
    public void CanceledScan_Throws()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 256 * 1024, progressIntervalMs: 20, maxWorkers: 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            engine.StartScan(
                session,
                "cancel",
                ScanValueType.U8,
                "1",
                maxResults: 100,
                progress: null,
                cancellationToken: cts.Token));
    }

    [Fact]
    public void Progress_IsReported()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 128 * 1024, progressIntervalMs: 10, maxWorkers: 2);
        var updates = new List<ScanProgress>();

        engine.StartScan(
            session,
            "progress",
            ScanValueType.U8,
            "0",
            maxResults: 5,
            progress: p => updates.Add(p));

        Assert.NotEmpty(updates);
        Assert.Contains(updates, p => p.HitCount > 0);
        Assert.Equal(5, updates[^1].HitCount);
    }

    [Fact]
    public void Scan_DoesNotLeakNativeBlocks()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var engine = new ScanEngine(chunkSize: 128 * 1024, progressIntervalMs: 20, maxWorkers: 2);

        long before = NativeBlock.LiveBlocks;
        engine.StartScan(
            session,
            "leak",
            ScanValueType.U32,
            unchecked((uint)0x13579BDF).ToString(CultureInfo.InvariantCulture),
            maxResults: 100);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.Equal(before, NativeBlock.LiveBlocks);
    }

    [Fact]
    public void ValueCodec_RoundTripsNumericTypes()
    {
        Assert.Equal(0xABUL, ValueCodec.ParseNumeric(ScanValueType.U8, "171"));
        Assert.Equal("171", ValueCodec.FormatNumeric(ScanValueType.U8, 0xAB));
        Assert.Equal(unchecked((ulong)(byte)unchecked((sbyte)-5)), ValueCodec.ParseNumeric(ScanValueType.I8, "-5"));
        Assert.Equal("-5", ValueCodec.FormatNumeric(ScanValueType.I8, ValueCodec.ParseNumeric(ScanValueType.I8, "-5")));
        Assert.Equal(1234567UL, ValueCodec.ParseNumeric(ScanValueType.U32, "1234567"));
        Assert.Equal("-1234567", ValueCodec.FormatNumeric(ScanValueType.I32, ValueCodec.ParseNumeric(ScanValueType.I32, "-1234567")));
        Assert.Equal("123.5", ValueCodec.FormatNumeric(ScanValueType.F32, ValueCodec.ParseNumeric(ScanValueType.F32, "123.5")));
        Assert.Equal("456.75", ValueCodec.FormatNumeric(ScanValueType.F64, ValueCodec.ParseNumeric(ScanValueType.F64, "456.75")));
        Assert.Equal(0x1122334455667788UL, ValueCodec.ParseNumeric(ScanValueType.U64, "1234605616436508552"));
        Assert.Equal("-1", ValueCodec.FormatNumeric(ScanValueType.I64, ValueCodec.ParseNumeric(ScanValueType.I64, "-1")));

        ulong raw = ValueCodec.ParseNumeric(ScanValueType.U32, "305419896");
        byte[] bytes = ValueCodec.NumericToBytes(ScanValueType.U32, raw);
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, bytes);
        Assert.Equal(raw, ValueCodec.ReadRaw(bytes, 4));

        Assert.Throws<ArgumentException>(() => ValueCodec.ParseNumeric(ScanValueType.U8, "256"));
        Assert.Throws<ArgumentException>(() => ValueCodec.ParseNumeric(ScanValueType.U32, "nope"));
        Assert.Throws<ArgumentException>(() => ValueCodec.ParseNumeric(ScanValueType.Utf8String, "1"));
    }

    [Fact]
    public void PointerScanner_FindsChainToTarget()
    {
        using var fixture = new FixtureProcess();
        ProcessSession session = ProcessSession.Open(fixture.Pid);
        var scanner = new PointerScanner(chunkSize: 512 * 1024);
        long target = fixture.BaseAddress + U32Offset;

        PointerScanResult result = scanner.Scan(session, target, maxDepth: 2, maxResults: 100);

        Assert.Equal(target, result.TargetAddress);
        Assert.True(result.BytesScanned > 0);
        Assert.Contains(
            result.Chains,
            chain =>
                chain.Depth == 1 &&
                chain.Addresses.Count == 1 &&
                chain.Addresses[0] == fixture.BaseAddress + PointerOneOffset);
        Assert.Contains(
            result.Chains,
            chain =>
                chain.Depth == 2 &&
                chain.Addresses.Count == 2 &&
                chain.Addresses[0] == fixture.BaseAddress + PointerTwoOffset &&
                chain.Addresses[1] == fixture.BaseAddress + PointerOneOffset);
    }

    [Fact]
    public void SnapshotStore_SaveLoadDiffAndCorruption()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gamebench-snap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var older = new ScanSnapshot
            {
                Label = "before",
                Pid = 1234,
                ValueType = ScanValueType.U32,
                SavedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000),
                Entries = [new SnapshotEntry(0x1000, 1), new SnapshotEntry(0x3000, 3)],
            };
            var newer = new ScanSnapshot
            {
                Label = "after",
                Pid = 1234,
                ValueType = ScanValueType.U32,
                SavedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_010_000),
                Entries = [new SnapshotEntry(0x1000, 2), new SnapshotEntry(0x2000, 4)],
            };

            string pathOlder = Path.Combine(dir, "older.gbs");
            string pathNewer = Path.Combine(dir, "newer.gbs");
            SnapshotStore.Save(pathOlder, older);
            SnapshotStore.Save(pathNewer, newer);

            ScanSnapshot loaded = SnapshotStore.Load(pathOlder);
            Assert.Equal("before", loaded.Label);
            Assert.Equal(1234, loaded.Pid);
            Assert.Equal(ScanValueType.U32, loaded.ValueType);
            Assert.Equal(older.SavedAt.ToUnixTimeMilliseconds(), loaded.SavedAt.ToUnixTimeMilliseconds());
            Assert.Equal(older.Entries, loaded.Entries);

            SnapshotDiff diff = SnapshotStore.Diff(loaded, SnapshotStore.Load(pathNewer));
            Assert.Single(diff.Changed);
            Assert.Equal(new SnapshotChange(0x1000, 1, 2), diff.Changed[0]);
            Assert.Single(diff.Added);
            Assert.Equal(new SnapshotEntry(0x2000, 4), diff.Added[0]);
            Assert.Single(diff.Removed);
            Assert.Equal(new SnapshotEntry(0x3000, 3), diff.Removed[0]);

            // Corrupt one payload byte -> CRC check must fail.
            byte[] bytes = File.ReadAllBytes(pathOlder);
            bytes[10] ^= 0xFF;
            File.WriteAllBytes(pathOlder, bytes);
            Assert.Throws<InvalidDataException>(() => SnapshotStore.Load(pathOlder));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DescribeMemoryAccessError_ExplainsPtracePermission()
    {
        string message = ProcessSession.DescribeMemoryAccessError(4242, 1);

        Assert.Contains("permission denied", message);
        Assert.Contains("4242", message);
        Assert.Contains("ptrace_scope", message);
        Assert.Contains("CAP_SYS_PTRACE", message);
        Assert.Contains("no longer exists", ProcessSession.DescribeMemoryAccessError(4242, 3));
    }

    [Fact]
    public void InvalidInput_IsRejected()
    {
        Assert.Throws<ArgumentException>(() =>
            new ScanEngine().StartScan(
                ProcessSession.Open(Environment.ProcessId),
                "bad",
                ScanValueType.U32,
                "not-a-number",
                maxResults: 10));

        Assert.Throws<ArgumentException>(() =>
            new ScanEngine().StartScan(
                ProcessSession.Open(Environment.ProcessId),
                "bad-pattern",
                ScanValueType.BytePattern,
                "?? ??",
                maxResults: 10));
    }

    private sealed class FixtureProcess : IDisposable
    {
        private readonly Process _process;

        public int Pid => _process.Id;
        public long BaseAddress { get; }

        public FixtureProcess()
        {
            string dll = FindFixtureDll();
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(dll);

            _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start GameBench.ScanFixture.");
            string? line = _process.StandardOutput.ReadLine();
            if (line is null)
            {
                string err = _process.StandardError.ReadToEnd();
                _process.Dispose();
                throw new InvalidOperationException($"Fixture produced no output: {err}");
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[0] != "READY")
            {
                _process.Kill(entireProcessTree: true);
                throw new InvalidOperationException($"Unexpected fixture output: {line}");
            }

            BaseAddress = Convert.ToInt64(parts[2], 16);
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.StandardInput.Close();
                    if (!_process.WaitForExit(1500))
                    {
                        _process.Kill(entireProcessTree: true);
                        _process.WaitForExit(1500);
                    }
                }
            }
            catch
            {
                // best-effort cleanup
            }
            finally
            {
                _process.Dispose();
            }
        }

        private static string FindFixtureDll()
        {
            string baseDir = AppContext.BaseDirectory;
            string config = baseDir.Contains(
                $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal)
                ? "Release"
                : "Debug";

            DirectoryInfo? cursor = new(baseDir);
            while (cursor is not null)
            {
                if (File.Exists(Path.Combine(cursor.FullName, "GameBench.slnx")))
                {
                    string binRoot = Path.Combine(cursor.FullName, "tests", "GameBench.ScanFixture", "bin", config);
                    if (Directory.Exists(binRoot))
                    {
                        foreach (string candidateDir in Directory.EnumerateDirectories(binRoot))
                        {
                            string candidate = Path.Combine(candidateDir, "GameBench.ScanFixture.dll");
                            if (File.Exists(candidate))
                                return candidate;
                        }
                    }

                    string direct = Path.Combine(binRoot, "net11.0", "GameBench.ScanFixture.dll");
                    if (File.Exists(direct))
                        return direct;
                }

                cursor = cursor.Parent;
            }

            throw new FileNotFoundException("GameBench.ScanFixture.dll was not found. Build the solution first.");
        }
    }
}
