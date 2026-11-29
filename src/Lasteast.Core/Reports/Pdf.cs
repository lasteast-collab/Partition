using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Lasteast.Core.Reports;

/// <summary>
/// The parts of a TrueType font a PDF writer needs: glyph lookup (cmap 4/12), advance widths and metrics.
/// The whole font file is embedded, so every language the font covers prints (Arial / Segoe UI: Latin, Cyrillic, Hebrew, Arabic).
/// </summary>
public sealed class TrueTypeFont
{
    public byte[] Data { get; }
    public int UnitsPerEm { get; }
    public int Ascent { get; }
    public int Descent { get; }
    private readonly ushort[] _advance;
    private readonly Dictionary<int, ushort> _cmap = new();

    public TrueTypeFont(byte[] data)
    {
        Data = data;
        var tables = new Dictionary<string, (int Off, int Len)>();
        if (U32(0) is not (0x00010000 or 0x74727565)) throw new FormatException("not a TrueType font (TTC/CFF fonts are not supported)");
        int n = U16(4);
        for (var i = 0; i < n; i++)
        {
            var r = 12 + i * 16;
            tables[Encoding.ASCII.GetString(data, r, 4)] = ((int)U32(r + 8), (int)U32(r + 12));
        }
        int T(string tag) => tables.TryGetValue(tag, out var t) ? t.Off : throw new FormatException($"font has no '{tag}' table");
        var head = T("head");
        UnitsPerEm = U16(head + 18);
        var hhea = T("hhea");
        Ascent = (short)U16(hhea + 4);
        Descent = (short)U16(hhea + 6);
        int metrics = U16(hhea + 34);
        int glyphs = U16(T("maxp") + 4);
        _advance = new ushort[glyphs];
        var hmtx = T("hmtx");
        for (var g = 0; g < glyphs; g++) _advance[g] = U16(hmtx + Math.Min(g, metrics - 1) * 4);
        ReadCmap(T("cmap"));
    }

    private ushort U16(int o) => (ushort)(Data[o] << 8 | Data[o + 1]);
    private uint U32(int o) => (uint)(Data[o] << 24 | Data[o + 1] << 16 | Data[o + 2] << 8 | Data[o + 3]);

    private void ReadCmap(int cmap)
    {
        int n = U16(cmap + 2), best4 = -1, best12 = -1;
        for (var i = 0; i < n; i++)
        {
            int platform = U16(cmap + 4 + i * 8), encoding = U16(cmap + 6 + i * 8);
            var sub = cmap + (int)U32(cmap + 8 + i * 8);
            if (platform == 3 && encoding == 10 && U16(sub) == 12) best12 = sub;
            else if (platform is 3 or 0 && U16(sub) == 4 && best4 < 0) best4 = sub;
        }
        if (best12 >= 0)
        {
            var groups = (int)U32(best12 + 12);
            for (var g = 0; g < groups; g++)
            {
                var r = best12 + 16 + g * 12;
                uint start = U32(r), end = U32(r + 4), gid = U32(r + 8);
                for (var c = start; c <= end && c - start < 0x10000; c++) _cmap[(int)c] = (ushort)(gid + (c - start));
            }
            return;
        }
        if (best4 < 0) throw new FormatException("font has no Unicode cmap");
        var seg = U16(best4 + 6) / 2;
        int ends = best4 + 14, starts = ends + seg * 2 + 2, deltas = starts + seg * 2, ranges = deltas + seg * 2;
        for (var s = 0; s < seg; s++)
        {
            int end = U16(ends + s * 2), start = U16(starts + s * 2), delta = (short)U16(deltas + s * 2), ro = U16(ranges + s * 2);
            for (var c = start; c <= end && c != 0xFFFF; c++)
            {
                int gid;
                if (ro == 0) gid = (c + delta) & 0xFFFF;
                else
                {
                    var at = ranges + s * 2 + ro + (c - start) * 2;
                    gid = U16(at);
                    if (gid != 0) gid = (gid + delta) & 0xFFFF;
                }
                if (gid != 0) _cmap[c] = (ushort)gid;
            }
        }
    }

    public ushort Glyph(int codepoint) => _cmap.TryGetValue(codepoint, out var g) ? g : (ushort)0;
    public bool Has(int codepoint) => _cmap.ContainsKey(codepoint);
    public int Advance(ushort glyph) => glyph < _advance.Length ? _advance[glyph] : 0;

    /// <summary>Width of already-shaped visual text in points.</summary>
    public double Width(string visual, double size)
    {
        double w = 0;
        foreach (var r in visual.EnumerateRunes()) w += Advance(Glyph(r.Value));
        return w * size / UnitsPerEm;
    }
}

/// <summary>Minimal right-to-left support for report text: Arabic letter shaping and a simplified bidi reordering.</summary>
public static class RtlText
{
    // first presentation form (isolated) of each Arabic letter, and whether it joins on both sides
    private static readonly Dictionary<char, (char Iso, bool Dual)> Forms = new()
    {
        ['\u0621'] = ('\uFE80', false), ['\u0622'] = ('\uFE81', false), ['\u0623'] = ('\uFE83', false), ['\u0624'] = ('\uFE85', false),
        ['\u0625'] = ('\uFE87', false), ['\u0626'] = ('\uFE89', true), ['\u0627'] = ('\uFE8D', false), ['\u0628'] = ('\uFE8F', true),
        ['\u0629'] = ('\uFE93', false), ['\u062A'] = ('\uFE95', true), ['\u062B'] = ('\uFE99', true), ['\u062C'] = ('\uFE9D', true),
        ['\u062D'] = ('\uFEA1', true), ['\u062E'] = ('\uFEA5', true), ['\u062F'] = ('\uFEA9', false), ['\u0630'] = ('\uFEAB', false),
        ['\u0631'] = ('\uFEAD', false), ['\u0632'] = ('\uFEAF', false), ['\u0633'] = ('\uFEB1', true), ['\u0634'] = ('\uFEB5', true),
        ['\u0635'] = ('\uFEB9', true), ['\u0636'] = ('\uFEBD', true), ['\u0637'] = ('\uFEC1', true), ['\u0638'] = ('\uFEC5', true),
        ['\u0639'] = ('\uFEC9', true), ['\u063A'] = ('\uFECD', true), ['\u0641'] = ('\uFED1', true), ['\u0642'] = ('\uFED5', true),
        ['\u0643'] = ('\uFED9', true), ['\u0644'] = ('\uFEDD', true), ['\u0645'] = ('\uFEE1', true), ['\u0646'] = ('\uFEE5', true),
        ['\u0647'] = ('\uFEE9', true), ['\u0648'] = ('\uFEED', false), ['\u0649'] = ('\uFEEF', false), ['\u064A'] = ('\uFEF1', true),
    };
    private static readonly Dictionary<char, char> LamAlef = new() { ['\u0622'] = '\uFEF5', ['\u0623'] = '\uFEF7', ['\u0625'] = '\uFEF9', ['\u0627'] = '\uFEFB' };

    private static bool Transparent(char c) => c is >= '\u064B' and <= '\u065F' or '\u0670';
    private static bool JoinsNext(char c) => c == '\u0640' || Forms.TryGetValue(c, out var f) && f.Dual;
    private static bool Joins(char c) => c == '\u0640' || Forms.ContainsKey(c);

    /// <summary>Arabic-Indic digits and the Arabic decimal/thousands separators: numbers, drawn left to right.</summary>
    private static bool IsArabicNumber(char c) => c is >= '\u0660' and <= '\u066C' or >= '\u06F0' and <= '\u06F9';
    public static bool IsRtl(char c) => !IsArabicNumber(c) && (c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF');
    private static bool IsLtr(char c) => IsArabicNumber(c) || char.IsLetterOrDigit(c) && !IsRtl(c);

    /// <summary>Replaces Arabic letters by their contextual presentation forms (logical order kept).</summary>
    public static string Shape(string s)
    {
        if (!s.Any(c => Forms.ContainsKey(c))) return s;
        char Prev(int i) { for (var j = i - 1; j >= 0; j--) if (!Transparent(s[j])) return s[j]; return '\0'; }
        int NextIndex(int i) { for (var j = i + 1; j < s.Length; j++) if (!Transparent(s[j])) return j; return -1; }
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (!Forms.TryGetValue(c, out var f)) { sb.Append(c); continue; }
            var joinPrev = JoinsNext(Prev(i));
            var ni = NextIndex(i);
            if (c == '\u0644' && ni >= 0 && LamAlef.TryGetValue(s[ni], out var lig))
            {
                sb.Append((char)(lig + (joinPrev ? 1 : 0)));
                for (var k = i + 1; k < ni; k++) sb.Append(s[k]); // diacritics on the lam
                i = ni;
                continue;
            }
            var joinNext = f.Dual && ni >= 0 && Joins(s[ni]);
            sb.Append((char)(f.Iso + (f.Dual ? (joinPrev, joinNext) switch { (true, true) => 3, (true, false) => 1, (false, true) => 2, _ => 0 } : joinPrev ? 1 : 0)));
        }
        return sb.ToString();
    }

    private static char Mirror(char c) => c switch { '(' => ')', ')' => '(', '[' => ']', ']' => '[', '<' => '>', '>' => '<', '{' => '}', '}' => '{', '\u00AB' => '\u00BB', '\u00BB' => '\u00AB', _ => c };

    /// <summary>Logical → visual (left-to-right drawing) order for one line, with a paragraph direction.</summary>
    public static string Visual(string logical, bool rtlParagraph)
    {
        var s = Shape(logical);
        if (!rtlParagraph && !s.Any(IsRtl)) return s;
        // runs of strong direction; neutrals take the direction of their surroundings when both sides agree
        var dir = new int[s.Length]; // 1 = rtl, -1 = ltr, 0 = neutral
        for (var i = 0; i < s.Length; i++) dir[i] = IsRtl(s[i]) ? 1 : IsLtr(s[i]) ? -1 : 0;
        var para = rtlParagraph ? 1 : -1;
        for (var i = 0; i < s.Length; i++)
        {
            if (dir[i] != 0) continue;
            var j = i;
            while (j < s.Length && dir[j] == 0) j++;
            var before = i > 0 ? dir[i - 1] : para;
            var after = j < s.Length ? dir[j] : para;
            var d = before == after ? before : para;
            for (var k = i; k < j; k++) dir[k] = d;
            i = j - 1;
        }
        var runs = new List<(int Dir, string Text)>();
        for (var i = 0; i < s.Length;)
        {
            var j = i;
            while (j < s.Length && dir[j] == dir[i]) j++;
            var text = s[i..j];
            if (dir[i] == 1) text = new string(text.Reverse().Select(Mirror).ToArray());
            runs.Add((dir[i], text));
            i = j;
        }
        if (rtlParagraph) runs.Reverse();
        return string.Concat(runs.Select(r => r.Text));
    }
}

/// <summary>
/// A small PDF 1.4 writer: A4 pages of text lines in one embedded TrueType font (Type0 / Identity-H with a ToUnicode map,
/// so the text can be searched and copied). Enough for reports; no images.
/// </summary>
public sealed class PdfWriter
{
    public const double PageWidth = 595.28, PageHeight = 841.89, Margin = 40;
    private readonly TrueTypeFont _font;
    private readonly bool _rtl;
    private readonly List<StringBuilder> _pages = new();
    private readonly SortedDictionary<ushort, int> _used = new();
    private double _y;

    public PdfWriter(TrueTypeFont font, bool rightToLeft)
    {
        _font = font;
        _rtl = rightToLeft;
        NewPage();
    }

    public TrueTypeFont Font => _font;
    public double ContentWidth => PageWidth - 2 * Margin;

    public void NewPage()
    {
        _pages.Add(new StringBuilder());
        _y = PageHeight - Margin;
    }

    private void Need(double height)
    {
        if (_y - height < Margin) NewPage();
    }

    public void Space(double points) { _y -= points; if (_y < Margin) NewPage(); }

    /// <summary>Draws visual-order text at an x from the left edge of the content area.</summary>
    private void Draw(string visual, double x, double size, (double R, double G, double B) color)
    {
        if (visual.Length == 0) return;
        var hex = new StringBuilder();
        foreach (var r in visual.EnumerateRunes())
        {
            var g = _font.Glyph(r.Value);
            _used.TryAdd(g, r.Value);
            hex.Append(g.ToString("X4"));
        }
        var p = _pages[^1];
        p.Append(Inv($"{color.R:0.###} {color.G:0.###} {color.B:0.###} rg BT /F1 {size:0.##} Tf {Margin + x:0.##} {_y:0.##} Td <{hex}> Tj ET\n"));
    }

    private static string Inv(FormattableString f) => f.ToString(CultureInfo.InvariantCulture);

    /// <summary>Wraps and draws a paragraph, aligned to the reading direction's start.</summary>
    public void Paragraph(string text, double size = 10, (double, double, double)? color = null, double indent = 0)
    {
        var lineHeight = size * 1.35;
        foreach (var line in Wrap(text, size, ContentWidth - indent))
        {
            Need(lineHeight);
            _y -= size;
            var visual = RtlText.Visual(line, _rtl);
            var x = _rtl ? ContentWidth - indent - _font.Width(visual, size) : indent;
            Draw(visual, x, size, color ?? (0.1, 0.14, 0.19));
            _y -= lineHeight - size;
        }
    }

    public void Heading(string text, double size = 14)
    {
        Need(size * 2.2);
        Space(size * 0.5);
        Paragraph(text, size, (0.05, 0.2, 0.45));
    }

    /// <summary>One table row; column widths are fractions of the content width, mirrored for right-to-left reports.</summary>
    public void Row(IReadOnlyList<string> cells, IReadOnlyList<double> widths, double size = 8.5, bool header = false)
    {
        var lineHeight = size * 1.5;
        Need(lineHeight);
        _y -= size;
        double start = 0;
        for (var i = 0; i < cells.Count && i < widths.Count; i++)
        {
            var w = widths[i] * ContentWidth;
            var visual = Fit(RtlText.Visual(cells[i] ?? "", _rtl), size, w - 4);
            var x = _rtl ? ContentWidth - start - w + (w - 2 - _font.Width(visual, size)) : start + 2;
            Draw(visual, x, size, header ? (0.05, 0.2, 0.45) : (0.1, 0.14, 0.19));
            start += w;
        }
        _y -= lineHeight - size;
        if (header)
        {
            _pages[^1].Append(Inv($"0.8 0.84 0.89 RG 0.5 w {Margin:0.##} {_y + 2:0.##} m {PageWidth - Margin:0.##} {_y + 2:0.##} l S\n"));
        }
    }

    private string Fit(string visual, double size, double width)
    {
        if (_font.Width(visual, size) <= width) return visual;
        var s = visual;
        while (s.Length > 1 && _font.Width(s + "…", size) > width) s = _rtl && RtlText.IsRtl(s[0]) ? s[1..] : s[..^1];
        return _rtl && s.Length > 0 && RtlText.IsRtl(s[0]) ? "…" + s : s + "…";
    }

    private IEnumerable<string> Wrap(string text, double size, double width)
    {
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            var line = new StringBuilder();
            foreach (var word in para.Split(' '))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && _font.Width(RtlText.Shape(candidate), size) > width)
                {
                    yield return line.ToString();
                    line.Clear().Append(word);
                }
                else line.Clear().Append(candidate);
            }
            yield return line.ToString();
        }
    }

    public byte[] Build(string title)
    {
        var objects = new List<byte[]>();
        int Add(byte[] body) { objects.Add(body); return objects.Count; }
        byte[] A(string s) => Encoding.ASCII.GetBytes(s);
        byte[] Stream(string dict, byte[] data)
        {
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(data);
            var compressed = ms.ToArray();
            return [.. A($"<< {dict} /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n"), .. compressed, .. A("\nendstream")];
        }

        // reserve: 1 catalog, 2 pages, 3 font, 4 cidfont, 5 descriptor, 6 fontfile, 7 tounicode, 8 info
        for (var i = 0; i < 8; i++) Add(Array.Empty<byte>());
        var scale = 1000.0 / _font.UnitsPerEm;
        var widths = new StringBuilder();
        foreach (var g in _used.Keys) widths.Append(Inv($"{g} [{Math.Round(_font.Advance(g) * scale)}] "));
        var cmap = new StringBuilder("/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def " +
                                     "/CMapName /Adobe-Identity-UCS def /CMapType 2 def 1 begincodespacerange <0000> <FFFF> endcodespacerange\n");
        foreach (var chunk in _used.Chunk(100))
        {
            cmap.Append(chunk.Length).Append(" beginbfchar\n");
            foreach (var (g, u) in chunk)
                cmap.Append($"<{g:X4}> <{string.Concat(Encoding.BigEndianUnicode.GetBytes(char.ConvertFromUtf32(u)).Select(b => b.ToString("X2")))}>\n");
            cmap.Append("endbfchar\n");
        }
        cmap.Append("endcmap CMapName currentdict /CMap defineresource pop end end");

        var pageIds = new List<int>();
        foreach (var p in _pages)
        {
            var content = Add(Stream("", Encoding.ASCII.GetBytes(p.ToString())));
            pageIds.Add(Add(A(Inv($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Resources << /Font << /F1 3 0 R >> >> /Contents {content} 0 R >>"))));
        }
        objects[0] = A("<< /Type /Catalog /Pages 2 0 R >>");
        objects[1] = A($"<< /Type /Pages /Kids [{string.Join(" ", pageIds.Select(i => $"{i} 0 R"))}] /Count {pageIds.Count} >>");
        objects[2] = A("<< /Type /Font /Subtype /Type0 /BaseFont /LasteastReportFont /Encoding /Identity-H /DescendantFonts [4 0 R] /ToUnicode 7 0 R >>");
        objects[3] = A($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /LasteastReportFont /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
                       $"/FontDescriptor 5 0 R /CIDToGIDMap /Identity /DW 500 /W [{widths}] >>");
        objects[4] = A(Inv($"<< /Type /FontDescriptor /FontName /LasteastReportFont /Flags 32 /FontBBox [-1000 -1000 2000 2000] /ItalicAngle 0 /Ascent {Math.Round(_font.Ascent * scale)} /Descent {Math.Round(_font.Descent * scale)} /CapHeight 700 /StemV 80 /FontFile2 6 0 R >>"));
        objects[5] = Stream($"/Length1 {_font.Data.Length}", _font.Data);
        objects[6] = Stream("", Encoding.ASCII.GetBytes(cmap.ToString()));
        var t = string.Concat(Encoding.BigEndianUnicode.GetBytes(title).Select(b => b.ToString("X2")));
        objects[7] = A($"<< /Title <FEFF{t}> /Producer (Lasteast Partition) /CreationDate (D:{DateTime.UtcNow:yyyyMMddHHmmss}Z) >>");

        using var outp = new MemoryStream();
        void W(byte[] b) => outp.Write(b);
        W(A("%PDF-1.4\n%âãÏÓ\n"));
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(outp.Position);
            W(A($"{i + 1} 0 obj\n"));
            W(objects[i]);
            W(A("\nendobj\n"));
        }
        var xref = outp.Position;
        var sb = new StringBuilder($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R /Info 8 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        W(A(sb.ToString()));
        return outp.ToArray();
    }
}
