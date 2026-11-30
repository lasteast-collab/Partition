using System.Globalization;
using System.Text;

namespace Lasteast.Core.Recovery;

/// <summary>Recovery report and file-list export (CSV, opens in Excel), and a safe in-memory preview of a found file.</summary>
public static class RecoveryReports
{
    private static string Csv(string? s) => s is null ? "" : s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    /// <summary>All found files with their state (what the scan saw), recovered or not.</summary>
    public static string FileList(IEnumerable<RecoverableFile> files, string source)
    {
        var sb = new StringBuilder();
        sb.Append("# Lasteast Partition file recovery list,").Append(Csv(source)).Append(',').Append(DateTime.Now.ToString("s", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Path,Size,Deleted,Modified,Created,State,Note\r\n");
        foreach (var f in files)
            sb.Append(Csv(f.FullPath)).Append(',').Append(f.Size.ToString(CultureInfo.InvariantCulture)).Append(',').Append(f.IsDeleted ? "yes" : "no").Append(',')
              .Append(f.Modified?.ToString("s", CultureInfo.InvariantCulture)).Append(',').Append(f.Created?.ToString("s", CultureInfo.InvariantCulture)).Append(',')
              .Append(f.Recoverability).Append(',').Append(Csv(f.Note)).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>The report written next to recovered files: what was asked, what was copied, what failed and why.</summary>
    public static string Report(string source, string destination, IReadOnlyList<RecoverableFile> requested, RecoveryReport result, DateTimeOffset started)
    {
        var failed = result.Errors.Select(e => e.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        sb.Append("# Lasteast Partition recovery report\r\n");
        sb.Append("# Source,").Append(Csv(source)).Append("\r\n");
        sb.Append("# Destination,").Append(Csv(destination)).Append("\r\n");
        sb.Append("# Started,").Append(started.ToString("s", CultureInfo.InvariantCulture)).Append(",Finished,").Append(DateTimeOffset.Now.ToString("s", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("# Recovered,").Append(result.Recovered).Append(",Failed,").Append(result.Failed).Append(",Bytes,").Append(result.Bytes).Append("\r\n");
        sb.Append("# The source was only read. Recovered files are copies; check them before deleting anything else.\r\n");
        sb.Append("Path,Size,State before,Result,Error\r\n");
        foreach (var f in requested)
        {
            var err = result.Errors.FirstOrDefault(e => string.Equals(e.File, f.FullPath, StringComparison.OrdinalIgnoreCase) || e.File.EndsWith(f.Name, StringComparison.OrdinalIgnoreCase)).Error;
            var ok = err is null && !failed.Contains(f.FullPath);
            sb.Append(Csv(f.FullPath)).Append(',').Append(f.Size.ToString(CultureInfo.InvariantCulture)).Append(',').Append(f.Recoverability).Append(',')
              .Append(ok ? "recovered" : "failed").Append(',').Append(Csv(err)).Append("\r\n");
        }
        return sb.ToString();
    }

    public enum PreviewKind { None, Text, Image, Hex }

    public sealed record Preview(PreviewKind Kind, string? Text, byte[]? Bytes, bool Truncated);

    private static readonly string[] TextExt = { ".txt", ".log", ".csv", ".xml", ".json", ".ini", ".md", ".html", ".htm", ".cfg", ".yaml", ".yml", ".ps1", ".bat", ".cmd", ".reg" };
    private static readonly string[] ImageExt = { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".ico" };

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> of a found file into memory (nothing is written anywhere) and decides how
    /// to show it: text, picture or a hex dump of the first bytes.
    /// </summary>
    public static Preview Make(IRecoveryReader reader, RecoverableFile file, int maxBytes = 4 << 20, CancellationToken ct = default)
    {
        if (file.Recoverability == Recoverability.Unrecoverable || file.Size == 0) return new Preview(PreviewKind.None, null, null, false);
        var ext = Path.GetExtension(file.Name).ToLowerInvariant();
        var limit = ImageExt.Contains(ext) ? maxBytes : Math.Min(maxBytes, 256 * 1024);
        using var ms = new LimitedStream(limit);
        try { reader.Extract(file, ms, ct); }
        catch (LimitedStream.FullException) { }
        var data = ms.ToArray();
        var truncated = data.Length < file.Size;
        if (ImageExt.Contains(ext) && !truncated) return new Preview(PreviewKind.Image, null, data, false);
        if (TextExt.Contains(ext) || LooksLikeText(data))
        {
            var text = DecodeText(data);
            return new Preview(PreviewKind.Text, text.Length > 100_000 ? text[..100_000] : text, null, truncated || text.Length > 100_000);
        }
        return new Preview(PreviewKind.Hex, HexDump(data.AsSpan(0, Math.Min(data.Length, 1024))), null, data.Length > 1024);
    }

    private static bool LooksLikeText(byte[] d)
    {
        var n = Math.Min(d.Length, 4096);
        if (n == 0) return false;
        var bad = 0;
        for (var i = 0; i < n; i++) if (d[i] < 9 || d[i] is > 13 and < 32) bad++;
        return bad * 100 / n < 2;
    }

    private static string DecodeText(byte[] d)
    {
        if (d.Length >= 2 && d[0] == 0xFF && d[1] == 0xFE) return Encoding.Unicode.GetString(d, 2, d.Length - 2);
        if (d.Length >= 2 && d[0] == 0xFE && d[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(d, 2, d.Length - 2);
        return new UTF8Encoding(false).GetString(d).TrimStart('﻿');
    }

    public static string HexDump(ReadOnlySpan<byte> d)
    {
        var sb = new StringBuilder();
        for (var o = 0; o < d.Length; o += 16)
        {
            var row = d.Slice(o, Math.Min(16, d.Length - o));
            sb.Append(o.ToString("X8")).Append("  ");
            for (var i = 0; i < 16; i++) sb.Append(i < row.Length ? row[i].ToString("X2") + " " : "   ");
            sb.Append(' ');
            foreach (var b in row) sb.Append(b is >= 32 and < 127 ? (char)b : '.');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>A memory stream that stops (by exception) once it holds <c>limit</c> bytes.</summary>
    private sealed class LimitedStream(int limit) : MemoryStream
    {
        public sealed class FullException : Exception;
        public override void Write(byte[] buffer, int offset, int count)
        {
            var room = limit - (int)Length;
            if (count > room) { base.Write(buffer, offset, Math.Max(0, room)); throw new FullException(); }
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var room = limit - (int)Length;
            if (buffer.Length > room) { base.Write(buffer[..Math.Max(0, room)]); throw new FullException(); }
            base.Write(buffer);
        }
    }
}
