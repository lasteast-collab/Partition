using System.Diagnostics;
using System.Runtime.InteropServices;
using Lasteast.Core.RawDisk;

namespace Lasteast.Core.Performance;

public sealed record BenchmarkResult(double SeqWriteMBps, double SeqReadMBps, double Rnd4kReadIops, double Rnd4kWriteIops,
    double Rnd4kReadLatencyMs, double Rnd4kWriteLatencyMs, long TestFileBytes, bool CacheBypassed)
{
    /// <summary>Random 4 KiB reads with <see cref="QueueDepth"/> requests in flight (separate handles, one per worker).</summary>
    public double Rnd4kReadIopsQd { get; init; }
    public int QueueDepth { get; init; }
    /// <summary>Latency distribution of the queue-depth-1 random reads.</summary>
    public double ReadLatencyP50Ms { get; init; }
    public double ReadLatencyP99Ms { get; init; }
    public double ReadLatencyMaxMs { get; init; }
}

/// <summary>One saved benchmark (Performance Lab history).</summary>
public sealed record BenchmarkEntry(DateTimeOffset When, string Volume, string? DiskModel, BenchmarkResult Result);

/// <summary>Benchmark history kept as JSON lines, newest last; capped so it never grows without bound.</summary>
public static class BenchmarkHistory
{
    public const int Keep = 200;

    public static void Append(string path, BenchmarkEntry e)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        lines.Add(System.Text.Json.JsonSerializer.Serialize(e));
        File.WriteAllLines(path, lines.Skip(Math.Max(0, lines.Count - Keep)));
    }

    public static IReadOnlyList<BenchmarkEntry> Load(string path)
    {
        if (!File.Exists(path)) return Array.Empty<BenchmarkEntry>();
        var list = new List<BenchmarkEntry>();
        foreach (var l in File.ReadLines(path))
            try { if (System.Text.Json.JsonSerializer.Deserialize<BenchmarkEntry>(l) is { } e) list.Add(e); }
            catch (System.Text.Json.JsonException) { }
        return list;
    }

    /// <summary>Percentage change of a value against the previous run of the same volume (null without one).</summary>
    public static double? Change(double now, double? before) => before is > 0 ? (now - before.Value) / before.Value * 100 : null;

    /// <summary>The value at a percentile (0–100) of sorted samples, nearest-rank.</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var rank = (int)Math.Ceiling(p / 100 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }
}

public sealed record BenchmarkProgress(string Phase, double Fraction);

/// <summary>
/// Measures a volume with a temporary test file: sequential 1 MiB write and read, then random 4 KiB reads and writes at
/// queue depth 1. With <paramref name="bypassCache"/> (Windows) the file is opened unbuffered and write-through so the
/// numbers reflect the drive, not RAM. The test file is always deleted.
/// </summary>
public static class Benchmark
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    public static unsafe BenchmarkResult Run(string folder, long fileBytes, TimeSpan randomDuration, bool bypassCache,
        IProgress<BenchmarkProgress>? progress, CancellationToken ct, int queueDepth = 32)
    {
        const int Block = 1024 * 1024, Small = 4096;
        fileBytes = Math.Max(Block * 16L, fileBytes / Block * Block);
        var path = Path.Combine(folder, $"lasteast-bench-{Guid.NewGuid():N}.tmp");
        var options = FileOptions.WriteThrough | (bypassCache ? NoBuffering : FileOptions.None);
        byte* mem = (byte*)NativeMemory.AlignedAlloc(Block, 4096);
        try
        {
            var buf = new Span<byte>(mem, Block);
            Random.Shared.NextBytes(buf); // incompressible
            double seqW, seqR, rr, rw, rrl, rwl, qd = 0;
            var samples = new List<double>(1 << 16);
            using (var h = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, options, fileBytes))
            {
                var sw = Stopwatch.StartNew();
                for (long off = 0; off < fileBytes; off += Block)
                {
                    ct.ThrowIfCancellationRequested();
                    RandomAccess.Write(h, new ReadOnlySpan<byte>(mem, Block), off);
                    if ((off / Block & 15) == 0) progress?.Report(new("SeqWrite", (double)off / fileBytes));
                }
                if (!bypassCache) RandomAccess.FlushToDisk(h);
                seqW = fileBytes / sw.Elapsed.TotalSeconds / 1e6;

                sw.Restart();
                for (long off = 0; off < fileBytes; off += Block)
                {
                    ct.ThrowIfCancellationRequested();
                    RandomAccess.Read(h, new Span<byte>(mem, Block), off);
                    if ((off / Block & 15) == 0) progress?.Report(new("SeqRead", (double)off / fileBytes));
                }
                seqR = fileBytes / sw.Elapsed.TotalSeconds / 1e6;

                long blocks = fileBytes / Small;
                var rng = new Random(42);
                (rr, rrl) = Random4k(read: true);
                (rw, rwl) = Random4k(read: false);

                (double Iops, double LatencyMs) Random4k(bool read)
                {
                    long n = 0;
                    var t = Stopwatch.StartNew();
                    while (t.Elapsed < randomDuration)
                    {
                        ct.ThrowIfCancellationRequested();
                        long off = rng.NextInt64(blocks) * Small;
                        var t0 = Stopwatch.GetTimestamp();
                        if (read) RandomAccess.Read(h, new Span<byte>(mem, Small), off);
                        else RandomAccess.Write(h, new ReadOnlySpan<byte>(mem, Small), off);
                        if (read && samples.Count < 1 << 20) samples.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                        n++;
                        if ((n & 255) == 0) progress?.Report(new(read ? "RandRead" : "RandWrite", t.Elapsed / randomDuration));
                    }
                    if (!read && !bypassCache) RandomAccess.FlushToDisk(h);
                    var secs = t.Elapsed.TotalSeconds;
                    return (n / secs, secs * 1000 / Math.Max(1, n));
                }
            }
            // Queue depth: synchronous handles serialize their requests, so each worker gets its own handle.
            if (queueDepth > 1)
            {
                long total = 0;
                var t = Stopwatch.StartNew();
                Parallel.For(0, queueDepth, new ParallelOptions { MaxDegreeOfParallelism = queueDepth, CancellationToken = ct }, w =>
                {
                    byte* m = (byte*)NativeMemory.AlignedAlloc(Small, 4096);
                    try
                    {
                        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, options);
                        var rng = new Random(1000 + w);
                        long blocks = fileBytes / Small, n = 0;
                        while (t.Elapsed < randomDuration)
                        {
                            ct.ThrowIfCancellationRequested();
                            RandomAccess.Read(h, new Span<byte>(m, Small), rng.NextInt64(blocks) * Small);
                            n++;
                            if (w == 0 && (n & 255) == 0) progress?.Report(new("RandReadQd", t.Elapsed / randomDuration));
                        }
                        Interlocked.Add(ref total, n);
                    }
                    finally { NativeMemory.AlignedFree(m); }
                });
                qd = total / t.Elapsed.TotalSeconds;
            }
            samples.Sort();
            progress?.Report(new("Done", 1));
            return new BenchmarkResult(seqW, seqR, rr, rw, rrl, rwl, fileBytes, bypassCache)
            {
                Rnd4kReadIopsQd = qd, QueueDepth = queueDepth > 1 ? queueDepth : 1,
                ReadLatencyP50Ms = BenchmarkHistory.Percentile(samples, 50), ReadLatencyP99Ms = BenchmarkHistory.Percentile(samples, 99),
                ReadLatencyMaxMs = samples.Count > 0 ? samples[^1] : 0,
            };
        }
        finally
        {
            NativeMemory.AlignedFree(mem);
            try { File.Delete(path); } catch { }
        }
    }
}

public enum SurfaceState : byte { Unread = 0, Ok = 1, Slow = 2, Error = 3 }

public sealed record SurfaceScanResult(long BytesScanned, long BlockBytes, IReadOnlyList<SurfaceState> Blocks, IReadOnlyList<long> BadSectors, int SlowBlocks, TimeSpan Duration, bool Completed)
{
    public int ErrorBlocks => Blocks.Count(b => b == SurfaceState.Error);
}

public sealed record SurfaceProgress(long Done, long Total, int Errors, int Slow);

/// <summary>
/// Read-only surface test: reads the whole disk in 1 MiB blocks, times each block, and on a read error retries sector
/// by sector to locate the bad sectors. It never writes and never "repairs" (remapping is the drive's job on a write).
/// </summary>
public static class SurfaceScanner
{
    public const int BlockBytes = 1024 * 1024;

    public static SurfaceScanResult Scan(IBlockDevice disk, TimeSpan slowThreshold, IProgress<SurfaceProgress>? progress, CancellationToken ct)
    {
        int ss = disk.SectorSize;
        long blocks = (disk.Length + BlockBytes - 1) / BlockBytes;
        var states = new SurfaceState[blocks];
        var bad = new List<long>();
        int slow = 0, errors = 0;
        var buf = new byte[BlockBytes];
        var sector = new byte[ss];
        var total = Stopwatch.StartNew();
        long b = 0;
        try
        {
            for (; b < blocks; b++)
            {
                ct.ThrowIfCancellationRequested();
                long off = b * BlockBytes;
                int len = (int)Math.Min(BlockBytes, disk.Length - off);
                var sw = Stopwatch.StartNew();
                try
                {
                    disk.Read(off, buf.AsSpan(0, len));
                    states[b] = sw.Elapsed > slowThreshold ? SurfaceState.Slow : SurfaceState.Ok;
                    if (states[b] == SurfaceState.Slow) slow++;
                }
                catch (IOException)
                {
                    states[b] = SurfaceState.Error;
                    errors++;
                    for (long s = off; s < off + len; s += ss)
                    {
                        try { disk.Read(s, sector); }
                        catch (IOException) { bad.Add(s / ss); if (bad.Count > 100_000) break; }
                    }
                }
                if ((b & 63) == 0) progress?.Report(new SurfaceProgress(off + len, disk.Length, errors, slow));
            }
        }
        catch (OperationCanceledException)
        {
            return new SurfaceScanResult(b * (long)BlockBytes, BlockBytes, states, bad, slow, total.Elapsed, false);
        }
        progress?.Report(new SurfaceProgress(disk.Length, disk.Length, errors, slow));
        return new SurfaceScanResult(disk.Length, BlockBytes, states, bad, slow, total.Elapsed, true);
    }
}
