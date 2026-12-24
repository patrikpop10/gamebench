using System.Buffers.Binary;
using System.Diagnostics;
using Anvil.Collections;
using Anvil.Memory;

namespace GameBench.Engine;

public sealed record PointerChain(int Depth, IReadOnlyList<long> Addresses);

public sealed record PointerScanResult(
    long TargetAddress,
    int MaxDepth,
    IReadOnlyList<PointerChain> Chains,
    long BytesScanned);

/// <summary>
/// Exact pointer-chain search over writable readable memory. Each level scans memory for 8-byte
/// aligned pointer values equal to the previous level's pointer slots; chains are ordered base
/// (deepest) to nearest-target pointer slot. Uses Anvil FlatMap (SwissTable) for the level index
/// and NativePool leases for chunk buffers.
/// </summary>
public sealed class PointerScanner
{
    private readonly int _chunkSize;

    public PointerScanner(int chunkSize = 4 * 1024 * 1024)
    {
        if (chunkSize < 8)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        _chunkSize = chunkSize & ~7;
    }

    public PointerScanResult Scan(
        ProcessSession session,
        long targetAddress,
        int maxDepth = 3,
        int maxResults = 50,
        Action<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (targetAddress <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetAddress), "Target address must be positive.");
        if (maxDepth is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "maxDepth must be between 1 and 8.");
        if (maxResults is < 1 or > 5000)
            throw new ArgumentOutOfRangeException(nameof(maxResults), "maxResults must be between 1 and 5000.");

        var regions = new List<MemoryRegion>();
        long writableBytes = 0;
        foreach (MemoryRegion region in session.ReadableRegions)
        {
            if (!region.IsWritable || region.Size < 8)
                continue;
            regions.Add(region);
            writableBytes += region.Size;
        }

        var chains = new List<PointerChain>();
        if (regions.Count == 0 || writableBytes == 0)
            return new PointerScanResult(targetAddress, maxDepth, chains, 0);

        long totalWork = writableBytes * maxDepth;
        long workDone = 0;
        long lastProgressMs = -1000;
        var stopwatch = Stopwatch.StartNew();

        void Report(bool force)
        {
            if (progress is null)
                return;
            long elapsed = stopwatch.ElapsedMilliseconds;
            if (!force && elapsed - lastProgressMs < 100)
                return;
            lastProgressMs = elapsed;
            try
            {
                progress(new ScanProgress(workDone, totalWork, chains.Count));
            }
            catch
            {
                // progress observers must not fail a scan
            }
        }

        var frontierTargets = new List<ulong> { unchecked((ulong)targetAddress) };
        var frontierPrefixes = new List<long[]> { Array.Empty<long>() };
        using var pool = new NativePool();

        for (int depth = 1; depth <= maxDepth && frontierTargets.Count > 0; depth++)
        {
            using var index = new FlatMap<ulong, int, U64>((nuint)Math.Max(16, frontierTargets.Count * 2));
            for (int i = 0; i < frontierTargets.Count; i++)
                index[frontierTargets[i]] = i;

            var nextTargets = new List<ulong>();
            var nextPrefixes = new List<long[]>();
            bool limitReached = false;

            foreach (MemoryRegion region in regions)
            {
                for (long address = region.Start; address < region.End; address += _chunkSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (limitReached)
                        break;

                    int length = (int)Math.Min(_chunkSize, region.End - address);
                    using PoolLease lease = pool.Rent((nuint)length);
                    Span<byte> buffer = lease.AsSpan().Slice(0, length);

                    if (!session.TryReadMemory(address, buffer, out int bytesRead) || bytesRead < 8)
                    {
                        workDone += length;
                        Report(false);
                        continue;
                    }

                    workDone += length;
                    int usable = bytesRead & ~7;
                    for (int offset = 0; offset < usable; offset += 8)
                    {
                        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset, 8));
                        if (!index.TryGetValue(value, out int frontierIndex))
                            continue;

                        long pointerSite = address + offset;
                        long[] prefix = frontierPrefixes[frontierIndex];
                        var chainAddresses = new long[prefix.Length + 1];
                        chainAddresses[0] = pointerSite;
                        Array.Copy(prefix, 0, chainAddresses, 1, prefix.Length);
                        chains.Add(new PointerChain(depth, chainAddresses));
                        nextTargets.Add(unchecked((ulong)pointerSite));
                        nextPrefixes.Add(chainAddresses);

                        if (chains.Count >= maxResults)
                        {
                            limitReached = true;
                            break;
                        }
                    }

                    Report(false);
                }

                if (limitReached)
                    break;
            }

            frontierTargets = nextTargets;
            frontierPrefixes = nextPrefixes;
            Report(true);

            if (limitReached)
                break;
        }

        return new PointerScanResult(targetAddress, maxDepth, chains, workDone);
    }
}
