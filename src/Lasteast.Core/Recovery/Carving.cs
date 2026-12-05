using System.Buffers.Binary;
using System.Text;
using Lasteast.Core.RawDisk;

namespace Lasteast.Core.Recovery;

public sealed record CarvedFile(long Offset, long Length, string Kind, string Extension)
{
    /// <summary>Pieces on the device when the file was found fragmented (null: one contiguous piece).</summary>
    public IReadOnlyList<(long Offset, long Length)>? Fragments { get; init; }
    /// <summary>Only the beginning was found; an end-of-image marker is appended so viewers open it.</summary>
    public bool Partial { get; init; }
    public byte[]? Tail { get; init; }
}

/// <summary>
/// File carving: finds files by their content when the file system that described them is gone (formatted, overwritten
/// table, unknown file system). Each format is validated structurally — JPEG segments, PNG chunks with CRC, GIF blocks,
/// ZIP end-of-central-directory, MP4 boxes, PDF trailer — so the length is the file's real length and random data
/// rarely matches. Files are assumed to start on a sector and to be stored in one piece; fragmented files and original
/// names cannot be recovered this way. Read-only.
/// </summary>
public static class Carver
{
    public static readonly IReadOnlyList<string> Kinds = new[] { "JPEG", "PNG", "GIF", "PDF", "ZIP", "MP4" };

    private delegate long? Measure(IBlockDevice dev, long start);

    private static readonly (string Kind, string Ext, byte[] Magic, int MagicOffset, Measure Measure)[] Formats =
    {
        ("JPEG", "jpg", new byte[] { 0xFF, 0xD8, 0xFF }, 0, Jpeg),
        ("PNG", "png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, Png),
        ("GIF", "gif", "GIF8"u8.ToArray(), 0, Gif),
        ("PDF", "pdf", "%PDF-"u8.ToArray(), 0, Pdf),
        ("ZIP", "zip", new byte[] { 0x50, 0x4B, 0x03, 0x04 }, 0, Zip),
        ("MP4", "mp4", "ftyp"u8.ToArray(), 4, Mp4),
    };

    public static IReadOnlyList<CarvedFile> Scan(IBlockDevice dev, IReadOnlySet<string>? kinds, IProgress<RecoveryScanProgress>? progress, CancellationToken ct)
    {
        int ss = Math.Max(512, dev.SectorSize);
        const int Chunk = 4 * 1024 * 1024;
        var buf = new byte[Chunk];
        var found = new List<CarvedFile>();
        var active = Formats.Where(f => kinds is null || kinds.Contains(f.Kind)).ToArray();
        long pos = 0;
        while (pos < dev.Length)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new RecoveryScanProgress(pos, dev.Length, found.Count));
            int len = (int)Math.Min(Chunk, dev.Length - pos);
            dev.Read(pos, buf.AsSpan(0, len));
            long next = pos + len;
            for (int o = 0; o + 16 <= len; o += ss)
            {
                foreach (var f in active)
                {
                    if (!buf.AsSpan(o + f.MagicOffset, f.Magic.Length).SequenceEqual(f.Magic)) continue;
                    long start = pos + o;
                    long? size;
                    try { size = f.Measure(dev, start); }
                    catch (IOException) { size = null; }
                    if (size is not > 0)
                    {
                        // a JPEG or PNG whose header is fine but whose data runs into foreign clusters: try to reassemble it
                        if (f.Kind is not ("JPEG" or "PNG")) continue;
                        CarvedFile? frag;
                        try { frag = f.Kind == "JPEG" ? JpegFragments(dev, start) : PngFragments(dev, start); }
                        catch (IOException) { frag = null; }
                        if (frag is null) continue;
                        found.Add(frag);
                        long fragEnd = (start + frag.Fragments![0].Length + ss - 1) / ss * ss;
                        if (fragEnd >= pos + len) { next = fragEnd; o = len; }
                        else o = (int)(fragEnd - pos) - ss;
                        break;
                    }
                    var ext = f.Kind == "ZIP" ? ZipFlavor(dev, start, size.Value) : f.Kind == "MP4" ? Mp4Flavor(dev, start) : f.Ext;
                    found.Add(new CarvedFile(start, size.Value, f.Kind, ext));
                    // continue after the file (files do not overlap); re-read from there
                    long end = (start + size.Value + ss - 1) / ss * ss;
                    if (end >= pos + len) { next = end; o = len; }
                    else o = (int)(end - pos) - ss;
                    break;
                }
            }
            pos = next;
        }
        progress?.Report(new RecoveryScanProgress(dev.Length, dev.Length, found.Count));
        return found;
    }

    // ---------------------------------------------------------------- reading helpers

    /// <summary>Sequential reader over the device with a small window (keeps memory flat on large files).</summary>
    internal sealed class Cursor(IBlockDevice dev, long start, long limit)
    {
        private readonly byte[] _buf = new byte[1 << 20];
        private long _bufStart = -1;
        private int _bufLen;
        public long Pos = start;
        public long Limit = Math.Min(limit, dev.Length);

        public int Byte(long at)
        {
            if (at >= Limit) return -1;
            if (_bufStart < 0 || at < _bufStart || at >= _bufStart + _bufLen)
            {
                _bufStart = at;
                _bufLen = (int)Math.Min(_buf.Length, Limit - at);
                dev.Read(at, _buf.AsSpan(0, _bufLen));
            }
            return _buf[at - _bufStart];
        }

        public bool Bytes(long at, Span<byte> dst)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                int b = Byte(at + i);
                if (b < 0) return false;
                dst[i] = (byte)b;
            }
            return true;
        }

        public uint U32BE(long at) { Span<byte> b = stackalloc byte[4]; return Bytes(at, b) ? BinaryPrimitives.ReadUInt32BigEndian(b) : uint.MaxValue; }
        public ushort U16BE(long at) { Span<byte> b = stackalloc byte[2]; return Bytes(at, b) ? BinaryPrimitives.ReadUInt16BigEndian(b) : ushort.MaxValue; }
    }

    private const long MiB = 1024 * 1024;

    // ---------------------------------------------------------------- formats

    /// <summary>Walks JPEG segments by their lengths (so an embedded EXIF thumbnail's end marker is skipped), then the entropy data to EOI.</summary>
    private static long? Jpeg(IBlockDevice dev, long start)
    {
        var c = new Cursor(dev, start, start + 128 * MiB);
        long p = start + 2;
        bool sawFrame = false;
        for (int guard = 0; guard < 100_000; guard++)
        {
            if (c.Byte(p) != 0xFF) return null;
            int m = c.Byte(p + 1);
            while (m == 0xFF) { p++; m = c.Byte(p + 1); } // fill bytes
            if (m < 0) return null;
            if (m == 0xD9) return sawFrame ? p + 2 - start : null;
            if (m is >= 0xD0 and <= 0xD7 or 0x01) { p += 2; continue; }
            int len = c.U16BE(p + 2);
            if (len is < 2 or ushort.MaxValue) return null;
            if (m is 0xC0 or 0xC1 or 0xC2 or 0xC3) sawFrame = true;
            p += 2 + len;
            if (m != 0xDA) continue;
            // entropy-coded data: ends at a marker other than stuffed 0x00 and restart markers
            while (true)
            {
                int b = c.Byte(p);
                if (b < 0) return null;
                if (b == 0xFF)
                {
                    int n = c.Byte(p + 1);
                    if (n == 0x00 || n is >= 0xD0 and <= 0xD7) { p += 2; continue; }
                    break; // next marker (EOI, or another scan in progressive JPEGs)
                }
                p++;
            }
        }
        return null;
    }

    public const int Cluster = 4096;

    /// <summary>
    /// Fragmented JPEG (bifragment gap carving). The entropy data is followed until it stops making sense (a marker that
    /// cannot appear there). The file is cut at the last cluster boundary before that point. With restart markers (DRI),
    /// the clusters after the cut are searched for the data that continues the restart-marker sequence to the end of
    /// the image — that rebuilds the whole picture. Without restart markers only the first piece can be identified;
    /// it is returned as a partial picture (top part) and marked as such.
    /// </summary>
    private static CarvedFile? JpegFragments(IBlockDevice dev, long start, long searchBytes = 64 * MiB)
    {
        var c = new Cursor(dev, start, start + 128 * MiB);
        long p = start + 2;
        bool frame = false;
        int restartInterval = 0;
        long entropy = -1;
        for (int guard = 0; guard < 1000 && entropy < 0; guard++)
        {
            if (c.Byte(p) != 0xFF) return null;
            int m = c.Byte(p + 1);
            if (m is < 0 or 0xD9) return null;
            int len = c.U16BE(p + 2);
            if (len is < 2 or ushort.MaxValue) return null;
            if (m is 0xC0 or 0xC1) frame = true;          // baseline / extended sequential only
            if (m is 0xC2 or 0xC3) return null;            // progressive: several scans, not handled
            if (m == 0xDD && len == 4) restartInterval = c.U16BE(p + 4);
            p += 2 + len;
            if (m == 0xDA) entropy = p;
        }
        if (!frame || entropy < 0) return null;

        // follow the entropy data: stuffed bytes, restart markers in sequence, EOI
        long lastGood = entropy;
        int expected = 0;
        long bad = -1;
        for (long q = entropy; q < c.Limit - 1; q++)
        {
            if (c.Byte(q) != 0xFF) continue;
            int n = c.Byte(q + 1);
            if (n == 0x00) { q++; continue; }
            if (n is >= 0xD0 and <= 0xD7 && restartInterval > 0 && n - 0xD0 == expected % 8) { expected++; lastGood = q + 2; q++; continue; }
            if (n == 0xD9) return null; // complete after all: the contiguous parser handles it
            bad = q;
            break;
        }
        if (bad < 0) return null;
        long cut = start + (bad - start) / Cluster * Cluster;
        if (cut <= lastGood || cut - start < 4 * Cluster) return null;

        if (restartInterval > 0)
        {
            for (long g = cut + Cluster; g < Math.Min(dev.Length, cut + searchBytes); g += Cluster)
            {
                var end = ContinueRestartSequence(dev, g, expected);
                if (end is { } eoi)
                    return new CarvedFile(start, cut - start + eoi - g, "JPEG", "jpg")
                    {
                        Fragments = new[] { (start, cut - start), (g, eoi - g) },
                    };
            }
        }
        return new CarvedFile(start, cut - start + 2, "JPEG", "jpg")
        {
            Fragments = new[] { (start, cut - start) }, Partial = true, Tail = new byte[] { 0xFF, 0xD9 },
        };
    }

    /// <summary>
    /// From <paramref name="at"/>, the bytes must be entropy data whose first restart marker is the expected one, then a
    /// correct marker sequence up to EOI. Returns the end (after EOI), or null.
    /// </summary>
    private static long? ContinueRestartSequence(IBlockDevice dev, long at, int expected)
    {
        var c = new Cursor(dev, at, at + 64 * MiB);
        bool first = true;
        for (long q = at; q < c.Limit - 1; q++)
        {
            if (c.Byte(q) != 0xFF) continue;
            int n = c.Byte(q + 1);
            if (n == 0x00) { q++; continue; }
            if (n is >= 0xD0 and <= 0xD7)
            {
                if (n - 0xD0 != expected % 8) return null;
                if (first && q - at > 64 * 1024) return null; // implausibly far for one restart interval
                first = false;
                expected++;
                q++;
                continue;
            }
            if (n == 0xD9) return first ? null : q + 2;
            return null;
        }
        return null;
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static long? Png(IBlockDevice dev, long start)
    {
        var c = new Cursor(dev, start, start + 256 * MiB);
        long p = start + 8;
        for (int i = 0; i < 1_000_000; i++)
        {
            uint len = c.U32BE(p);
            if (len > 0x7FFFFFFF) return null;
            Span<byte> type = stackalloc byte[4];
            if (!c.Bytes(p + 4, type)) return null;
            foreach (var t in type) if (!(t is >= (byte)'A' and <= (byte)'Z' || t is >= (byte)'a' and <= (byte)'z')) return null;
            // CRC over type + data (checked for the small structural chunks; IDAT is trusted to keep it fast)
            if (len <= 4096)
            {
                uint crc = 0xFFFFFFFF;
                for (long k = 0; k < 4 + len; k++) crc = CrcTable[(crc ^ (uint)c.Byte(p + 4 + k)) & 0xFF] ^ (crc >> 8);
                if ((crc ^ 0xFFFFFFFF) != c.U32BE(p + 8 + len)) return null;
            }
            p += 12 + len;
            if (type.SequenceEqual("IEND"u8)) return p - start;
        }
        return null;
    }

    /// <summary>Reads a file as two pieces: <c>[.., cut)</c> where it is, then from <c>gap</c> onwards.</summary>
    private sealed class TwoPieces(long cut, long gap, Cursor first, Cursor second)
    {
        public long Cut = cut, Gap = gap;
        public long Physical(long logical) => logical < Cut ? logical : Gap + (logical - Cut);
        public int Byte(long at) => at < Cut ? first.Byte(at) : second.Byte(Gap + (at - Cut));
        public uint U32BE(long at)
        {
            uint v = 0;
            for (int i = 0; i < 4; i++) { int b = Byte(at + i); if (b < 0) return uint.MaxValue; v = v << 8 | (uint)b; }
            return v;
        }
        public bool TypeOk(long at)
        {
            for (int i = 0; i < 4; i++) { int t = Byte(at + i); if (!(t is >= 'A' and <= 'Z' || t is >= 'a' and <= 'z')) return false; }
            return true;
        }
        public bool CrcOk(long chunk, uint len)
        {
            uint crc = 0xFFFFFFFF;
            for (long k = 0; k < 4 + len; k++)
            {
                int b = Byte(chunk + 4 + k);
                if (b < 0) return false;
                crc = CrcTable[(crc ^ (uint)b) & 0xFF] ^ (crc >> 8);
            }
            return (crc ^ 0xFFFFFFFF) == U32BE(chunk + 8 + len);
        }
        public bool IsIend(long chunk) => Byte(chunk + 4) == 'I' && Byte(chunk + 5) == 'E' && Byte(chunk + 6) == 'N' && Byte(chunk + 7) == 'D';
    }

    private const uint MaxPngChunk = 64 * 1024 * 1024;

    /// <summary>Walks PNG chunks from <paramref name="p"/> checking every CRC. Returns the end after IEND, or the start of the first bad chunk.</summary>
    private static (long? End, long Bad) WalkPng(TwoPieces v, long p)
    {
        for (int i = 0; i < 1_000_000; i++)
        {
            uint len = v.U32BE(p);
            if (len > MaxPngChunk || !v.TypeOk(p + 4) || !v.CrcOk(p, len)) return (null, p);
            bool iend = v.IsIend(p);
            p += 12 + len;
            if (iend) return (p, -1);
        }
        return (null, p);
    }

    /// <summary>
    /// Fragmented PNG (bifragment gap carving). Every chunk carries a CRC, so the first chunk whose CRC fails marks where
    /// the file left its clusters. Each cluster boundary inside that chunk is a possible cut, and each later cluster
    /// (within the search window) a possible continuation. A candidate is accepted only when that chunk's CRC matches
    /// across the join and every following chunk up to IEND checks out too, so a wrong join is never reported as whole.
    /// For a shift distance d the headers after the chunk sit at a fixed place, so they are checked once per d; the CRC
    /// for every cut is then derived arithmetically (CRC-32 combination) instead of re-reading the chunk per cut, which
    /// keeps single multi-megabyte IDAT chunks fast. Without a continuation the verified chunks are returned with an IEND
    /// added and marked as partial (most viewers then show the top part of the picture).
    /// </summary>
    private static CarvedFile? PngFragments(IBlockDevice dev, long start, long searchBytes = 64 * MiB)
    {
        var first = new Cursor(dev, start, start + 256 * MiB);
        var plain = new TwoPieces(long.MaxValue, 0, first, first);
        // IHDR must be intact, otherwise this is not a PNG worth rebuilding
        if (plain.U32BE(start + 8) != 13 || plain.Byte(start + 12) != 'I' || plain.Byte(start + 15) != 'R' || !plain.CrcOk(start + 8, 13)) return null;
        var (end, bad) = WalkPng(plain, start + 8);
        if (end is not null || bad < start + 8 + 25) return null;

        long Boundary(long at) => start + (at - start + Cluster - 1) / Cluster * Cluster;
        var second = new Cursor(dev, 0, dev.Length);
        long limit = Math.Min(dev.Length, bad + searchBytes);

        CarvedFile Whole(long cut, long gap)
        {
            var v = new TwoPieces(cut, gap, first, second);
            var (e, _) = WalkPng(v, bad);
            return new CarvedFile(start, e!.Value - start, "PNG", "png") { Fragments = new[] { (start, cut - start), (gap, v.Physical(e.Value) - gap) } };
        }
        bool Joins(long cut, long gap) => WalkPng(new TwoPieces(cut, gap, first, second), bad).End is not null;

        // 1) the header of the broken chunk is intact: cuts at boundaries in [bad + 8, chunk end)
        uint len = plain.U32BE(bad);
        if (len <= MaxPngChunk && plain.TypeOk(bad + 4) && !plain.IsIend(bad))
        {
            long next = bad + 12 + len;
            var cuts = new List<long>();
            for (long c = Boundary(bad + 8); c < next - 4; c += Cluster) cuts.Add(c); // a cut inside the stored CRC is handled in 2)
            if (cuts.Count > 0)
            {
                // CRC of the first piece's part of the chunk, [bad + 4, cut), for every cut
                var crcA = new uint[cuts.Count];
                uint run = 0;
                long at = bad + 4;
                for (int i = 0; i < cuts.Count; i++)
                {
                    run = Crc.Update(run, first, at, cuts[i]);
                    at = cuts[i];
                    crcA[i] = run;
                }
                long dataEnd = next - 4; // CRC field
                for (long d = Cluster; next + d + 12 <= limit; d += Cluster)
                {
                    if (!HeadersChainToIend(second, next + d)) continue;
                    // physical copy of the chunk shifted by d: X = [bad+4+d, cut+d), Y = [cut+d, dataEnd+d)
                    uint stored = second.U32BE(dataEnd + d);
                    uint crcR = 0;
                    long pos = bad + 4 + d;
                    var crcX = new uint[cuts.Count];
                    for (int i = 0; i < cuts.Count; i++)
                    {
                        crcR = Crc.Update(crcR, second, pos, cuts[i] + d);
                        pos = cuts[i] + d;
                        crcX[i] = crcR;
                    }
                    crcR = Crc.Update(crcR, second, pos, dataEnd + d);
                    for (int i = 0; i < cuts.Count; i++)
                    {
                        // crc(A ‖ Y) = shift_|Y|(crcA ^ crcX) ^ crc(X ‖ Y)
                        long lenY = dataEnd - cuts[i];
                        if ((Crc.Shift(crcA[i] ^ crcX[i], lenY) ^ crcR) != stored) continue;
                        if (Joins(cuts[i], cuts[i] + d)) return Whole(cuts[i], cuts[i] + d);
                    }
                }
            }
        }

        // 2) the cut is in the chunk's framing: its 8-byte header, or (header intact) its stored CRC. At most two boundaries.
        var framing = new List<long>();
        for (long c = Boundary(bad); c < bad + 8; c += Cluster) framing.Add(c);
        if (len <= MaxPngChunk && plain.TypeOk(bad + 4))
            for (long c = Boundary(bad + 8 + len); c < bad + 12 + len; c += Cluster) framing.Add(c);
        foreach (var c in framing)
            for (long g = c + Cluster; g + 12 <= limit; g += Cluster)
            {
                var v = new TwoPieces(c, g, first, second);
                uint l2 = v.U32BE(bad);
                if (l2 > MaxPngChunk || !v.TypeOk(bad + 4)) continue;
                if (!v.IsIend(bad) && !HeadersChainToIend(v, bad + 12 + l2)) continue;
                if (Joins(c, g)) return Whole(c, g);
            }

        // partial: the verified chunks, then IEND — only when they hold some image data
        var hasData = false;
        for (long q = start + 8; q < bad; q += 12 + plain.U32BE(q))
            if (plain.Byte(q + 4) == 'I' && plain.Byte(q + 5) == 'D' && plain.Byte(q + 6) == 'A' && plain.Byte(q + 7) == 'T') { hasData = true; break; }
        if (!hasData) return null;
        return new CarvedFile(start, bad - start + PngIend.Length, "PNG", "png")
        {
            Fragments = new[] { (start, bad - start) }, Partial = true, Tail = PngIend,
        };
    }

    /// <summary>Cheap filter: from <paramref name="p"/>, chunk headers (length and four letters) chain to an IEND within the device.</summary>
    private static bool HeadersChainToIend(Cursor c, long p) => HeadersChainToIend(new TwoPieces(long.MaxValue, 0, c, c), p);

    private static bool HeadersChainToIend(TwoPieces v, long p)
    {
        for (int i = 0; i < 100_000; i++)
        {
            uint len = v.U32BE(p);
            if (len > MaxPngChunk || !v.TypeOk(p + 4)) return false;
            if (v.IsIend(p)) return len == 0;
            p += 12 + len;
        }
        return false;
    }

    /// <summary>CRC-32 (PNG/zlib) with zlib's combination arithmetic.</summary>
    public static class Crc
    {
        private const uint Poly = 0xEDB88320;

        /// <summary>Continues a finished CRC <paramref name="crc"/> over the bytes [from, to) read through <paramref name="c"/>.</summary>
        internal static uint Update(uint crc, Cursor c, long from, long to)
        {
            uint r = crc ^ 0xFFFFFFFF;
            for (long k = from; k < to; k++)
            {
                int b = c.Byte(k);
                if (b < 0) break;
                r = CrcTable[(r ^ (uint)b) & 0xFF] ^ (r >> 8);
            }
            return r ^ 0xFFFFFFFF;
        }

        public static uint Compute(ReadOnlySpan<byte> data)
        {
            uint r = 0xFFFFFFFF;
            foreach (var b in data) r = CrcTable[(r ^ b) & 0xFF] ^ (r >> 8);
            return r ^ 0xFFFFFFFF;
        }

        private static uint MultModP(uint a, uint b)
        {
            uint m = 1u << 31, p = 0;
            while (true)
            {
                if ((a & m) != 0)
                {
                    p ^= b;
                    if ((a & (m - 1)) == 0) break;
                }
                m >>= 1;
                b = (b & 1) != 0 ? (b >> 1) ^ Poly : b >> 1;
            }
            return p;
        }

        private static readonly uint[] X2n = BuildX2n();

        private static uint[] BuildX2n()
        {
            var t = new uint[32];
            uint p = 1u << 30; // x^1
            t[0] = p;
            for (int n = 1; n < 32; n++) t[n] = p = MultModP(p, p);
            return t;
        }

        private static uint X2nModP(long n, int k)
        {
            uint p = 1u << 31; // x^0
            while (n != 0)
            {
                if ((n & 1) != 0) p = MultModP(X2n[k & 31], p);
                n >>= 1;
                k++;
            }
            return p;
        }

        /// <summary>The linear part of appending <paramref name="bytes"/> bytes: crc(A ‖ B) = Shift(crc(A), |B|) ^ crc(B).</summary>
        public static uint Shift(uint crc, long bytes) => MultModP(X2nModP(bytes, 3), crc);

        public static uint Combine(uint crcA, uint crcB, long lengthB) => Shift(crcA, lengthB) ^ crcB;
    }

    private static readonly byte[] PngIend = { 0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    private static long? Gif(IBlockDevice dev, long start)
    {
        var c = new Cursor(dev, start, start + 64 * MiB);
        Span<byte> h = stackalloc byte[6];
        if (!c.Bytes(start, h) || !(h.SequenceEqual("GIF87a"u8) || h.SequenceEqual("GIF89a"u8))) return null;
        int flags = c.Byte(start + 10);
        long p = start + 13 + ((flags & 0x80) != 0 ? 3 * (2 << (flags & 7)) : 0);
        long SkipSubBlocks(long q)
        {
            while (true)
            {
                int n = c.Byte(q);
                if (n < 0) return -1;
                q += 1 + n;
                if (n == 0) return q;
            }
        }
        for (int i = 0; i < 1_000_000; i++)
        {
            int b = c.Byte(p);
            if (b == 0x3B) return p + 1 - start;
            if (b == 0x21) { p = SkipSubBlocks(p + 2); }
            else if (b == 0x2C)
            {
                int f = c.Byte(p + 9);
                p += 10 + ((f & 0x80) != 0 ? 3 * (2 << (f & 7)) : 0) + 1; // descriptor, local table, LZW minimum code size
                p = SkipSubBlocks(p);
            }
            else return null;
            if (p < 0) return null;
        }
        return null;
    }

    /// <summary>PDF ends at its last "%%EOF" before the data stops looking like the same file (incremental updates add more).</summary>
    private static long? Pdf(IBlockDevice dev, long start)
    {
        var c = new Cursor(dev, start, start + 512 * MiB);
        var eof = "%%EOF"u8.ToArray();
        long last = -1;
        int match = 0;
        long zeros = 0;
        for (long p = start + 5; p < c.Limit; p++)
        {
            int b = c.Byte(p);
            if (b < 0) break;
            zeros = b == 0 ? zeros + 1 : 0;
            if (last > 0 && (zeros >= 4096 || p - last > 64 * MiB)) break; // after an end marker, a run of zeros or a long gap ends the file
            match = b == eof[match] ? match + 1 : b == eof[0] ? 1 : 0;
            if (match == eof.Length)
            {
                long end = p + 1;
                if (c.Byte(end) == '\r') end++;
                if (c.Byte(end) == '\n') end++;
                last = end;
                match = 0;
                // a new file header at the next sector boundary ends this one
            }
        }
        return last > 0 ? last - start : null;
    }

    /// <summary>Follows ZIP local headers; the archive ends after the end-of-central-directory record and its comment.</summary>
    private static long? Zip(IBlockDevice dev, long start)
    {
        var c = new Cursor(dev, start, start + 2048 * MiB);
        Span<byte> sig = stackalloc byte[4];
        for (long p = start; p + 22 <= c.Limit; p++)
        {
            if (c.Byte(p) != 0x50 || c.Byte(p + 1) != 0x4B) continue;
            if (!c.Bytes(p, sig)) return null;
            if (sig.SequenceEqual(new byte[] { 0x50, 0x4B, 0x05, 0x06 }))
            {
                Span<byte> rec = stackalloc byte[22];
                c.Bytes(p, rec);
                long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(rec[12..]);
                long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(rec[16..]);
                int comment = BinaryPrimitives.ReadUInt16LittleEndian(rec[20..]);
                // the directory must sit right before this record, relative to the archive start
                if (cdOffset + cdSize != p - start) continue;
                return p + 22 + comment - start;
            }
        }
        return null;
    }

    private static string ZipFlavor(IBlockDevice dev, long start, long length)
    {
        var head = new byte[(int)Math.Min(length, 64 * 1024)];
        dev.Read(start, head);
        var s = Encoding.ASCII.GetString(head);
        return s.Contains("word/") ? "docx" : s.Contains("xl/") ? "xlsx" : s.Contains("ppt/") ? "pptx"
            : s.Contains("mimetypeapplication/epub+zip") ? "epub" : s.Contains("mimetypeapplication/vnd.oasis.opendocument.text") ? "odt" : "zip";
    }

    /// <summary>Sums ISO-BMFF top-level boxes (ftyp, moov, mdat, free …) until the next 8 bytes are not a plausible box.</summary>
    private static long? Mp4(IBlockDevice dev, long start)
    {
        var c = new Cursor(dev, start, start + 64L * 1024 * MiB);
        long p = start;
        bool sawMoov = false, sawMdat = false;
        Span<byte> type = stackalloc byte[4];
        for (int i = 0; i < 10_000; i++)
        {
            long size = c.U32BE(p);
            if (!c.Bytes(p + 4, type)) break;
            bool printable = true;
            foreach (var t in type) printable &= t is >= 0x20 and <= 0x7E;
            if (!printable) break;
            if (size == 1)
            {
                Span<byte> big = stackalloc byte[8];
                if (!c.Bytes(p + 8, big)) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(big);
            }
            if (size < 8 || p + size > c.Limit) break;
            if (i == 0 && !type.SequenceEqual("ftyp"u8)) return null;
            sawMoov |= type.SequenceEqual("moov"u8) || type.SequenceEqual("moof"u8);
            sawMdat |= type.SequenceEqual("mdat"u8);
            p += size;
        }
        return sawMoov && sawMdat ? p - start : null;
    }

    private static string Mp4Flavor(IBlockDevice dev, long start)
    {
        var b = new byte[12];
        dev.Read(start, b);
        var brand = Encoding.ASCII.GetString(b, 8, 4);
        return brand.StartsWith("qt") ? "mov" : brand.StartsWith("3g") ? "3gp" : brand is "M4A " ? "m4a" : brand.StartsWith("heic") || brand.StartsWith("mif1") ? "heic" : "mp4";
    }
}

/// <summary>Presents carved files like any other recovery source (File Recovery's "search by file content").</summary>
public sealed class CarvingRecoveryReader(IBlockDevice device, IReadOnlySet<string>? kinds = null) : IRecoveryReader
{
    private IReadOnlyList<CarvedFile> _found = Array.Empty<CarvedFile>();

    public string FileSystem => "content";
    public string? Label => null;

    public IReadOnlyList<RecoverableFile> Scan(bool includeExisting, IProgress<RecoveryScanProgress>? progress, CancellationToken ct)
    {
        _found = Carver.Scan(device, kinds, progress, ct);
        return _found.Select((f, i) => new RecoverableFile
        {
            Id = i, Folder = "Carved\\" + f.Kind, Name = $"file-{i + 1:00000}-{f.Offset:X}.{f.Extension}", Size = f.Length,
            IsDeleted = true,
            Recoverability = f.Partial ? Recoverability.Poor : Recoverability.Good,
            Note = f.Partial ? "by content · fragmented: only the first part was found"
                 : f.Fragments is { Count: > 1 } fr ? $"by content · reassembled from {fr.Count} pieces" : "by content",
        }).ToList();
    }

    public long Extract(RecoverableFile file, Stream output, CancellationToken ct)
    {
        var f = _found[(int)file.Id];
        var buf = new byte[1 << 20];
        long total = 0;
        foreach (var (offset, length) in f.Fragments ?? new[] { (f.Offset, f.Length) })
        {
            long done = 0;
            while (done < length)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(buf.Length, length - done);
                device.Read(offset + done, buf.AsSpan(0, n));
                output.Write(buf, 0, n);
                done += n;
            }
            total += done;
        }
        if (f.Tail is { } tail) { output.Write(tail); total += tail.Length; }
        return total;
    }
}
