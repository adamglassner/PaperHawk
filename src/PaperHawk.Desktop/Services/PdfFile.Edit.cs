using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PaperHawk.Services;

/// <summary>One piece of text drawn on a page (a PDF text object), with its look.</summary>
public sealed record PdfTextPiece(int Index, string Text, Rect Box, double Size, string Font, bool Bold, bool Italic, Color Color,
    double OriginX, double OriginY, double Ux, double Uy, double Vx, double Vy, Rect PdfBox);

/// <summary>A paragraph of a page's own text, made of text objects (what "Edit text" changes). <see cref="Box"/> is in
/// page units as shown; the rest is in PDF points (page space).</summary>
public sealed class PdfParagraph
{
    public required int Page { get; init; }
    public required List<PdfTextPiece> Pieces { get; init; }
    public required List<string> Lines { get; init; }
    public required Rect Box { get; init; }
    public string Text => string.Join(" ", Lines.Select(l => l.Trim())).Trim();
    /// <summary>Text with the short lines kept on their own (addresses, lists).</summary>
    public required string EditText { get; init; }
    public double Size => Pieces[0].Size;
    public string Font => Pieces[0].Font;
    public bool Bold => Pieces[0].Bold;
    public bool Italic => Pieces[0].Italic;
    public Color Color => Pieces[0].Color;
    public int[] Objects => Pieces.Select(p => p.Index).ToArray();
    /// <summary>Where the first line starts (baseline), its direction and the distance between lines, in points.</summary>
    public required double OriginX { get; init; }
    public required double OriginY { get; init; }
    public required double Width { get; init; }
    public required double LineGap { get; init; }
}

/// <summary>How replaced text looks. <see cref="Family"/> is a Windows font family.</summary>
public sealed record TextStyle(string Family, double Size, bool Bold, bool Italic, Color Color, TextAlignment Align = TextAlignment.Left);

/// <summary>One "Edit text" change: the paragraph's text objects are removed and the new text is set in their place.</summary>
public sealed record TextEdit(PdfParagraph Paragraph, string Text, TextStyle Style);

/// <summary>A picture on a page (for exports).</summary>
public sealed record PdfPicture(int Page, Rect Box, byte[] Png, int PixelWidth, int PixelHeight);

public sealed partial class PdfFile
{
    private const int ObjText = 1, ObjImage = 3;

    /// <summary>The page's text objects grouped into lines and paragraphs, top to bottom.</summary>
    public static List<PdfParagraph> Paragraphs(byte[] bytes, int pageIndex)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            try { return ReadParagraphs(doc, pageIndex); }
            finally { CloseDoc(doc, data); }
        }
    }

    private static List<PdfParagraph> ReadParagraphs(IntPtr doc, int pageIndex)
    {
        var page = Native.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero) return [];
        var textPage = Native.FPDFText_LoadPage(page);
        try
        {
            var pieces = ReadPieces(page, textPage);
            return Group(pageIndex, pieces);
        }
        finally
        {
            if (textPage != IntPtr.Zero) Native.FPDFText_ClosePage(textPage);
            Native.FPDF_ClosePage(page);
        }
    }

    /// <summary>Maps a page-space rectangle (points) to shown page units, rotation included.</summary>
    private static Rect Shown(IntPtr page, double left, double bottom, double right, double top)
    {
        double w = Native.FPDF_GetPageWidthF(page), h = Native.FPDF_GetPageHeightF(page);
        const int Precision = 16;
        int sx = (int)Math.Round(w * Precision), sy = (int)Math.Round(h * Precision);
        double k = UnitsPerPoint / Precision;
        Native.FPDF_PageToDevice(page, 0, 0, sx, sy, 0, left, top, out int x1, out int y1);
        Native.FPDF_PageToDevice(page, 0, 0, sx, sy, 0, right, bottom, out int x2, out int y2);
        return new Rect(new Point(x1 * k, y1 * k), new Point(x2 * k, y2 * k));
    }

    /// <summary>Shown page units to page space (points).</summary>
    private static Point ToPageSpace(IntPtr page, Point shown)
    {
        double w = Native.FPDF_GetPageWidthF(page), h = Native.FPDF_GetPageHeightF(page);
        const int Precision = 16;
        int sx = (int)Math.Round(w * Precision), sy = (int)Math.Round(h * Precision);
        Native.FPDF_DeviceToPage(page, 0, 0, sx, sy, 0, (int)Math.Round(shown.X / UnitsPerPoint * Precision), (int)Math.Round(shown.Y / UnitsPerPoint * Precision), out double px, out double py);
        return new Point(px, py);
    }

    private static List<PdfTextPiece> ReadPieces(IntPtr page, IntPtr textPage)
    {
        var list = new List<PdfTextPiece>();
        int count = Native.FPDFPage_CountObjects(page);
        var nameBuffer = new byte[256];
        for (int i = 0; i < count; i++)
        {
            var obj = Native.FPDFPage_GetObject(page, i);
            if (obj == IntPtr.Zero || Native.FPDFPageObj_GetType(obj) != ObjText) continue;
            if (Native.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t) == 0 || r <= l || t <= b) continue;
            string text = TextOf(obj, textPage);
            if (text.Trim().Length == 0) continue;
            double size = 0;
            if (Native.FPDFTextObj_GetFontSize(obj, out float fs) != 0) size = fs;
            double ux = 1, uy = 0, vx = 0, vy = 1, ox = l, oy = b;
            if (Native.FPDFPageObj_GetMatrix(obj, out var m) != 0)
            {
                double su = Math.Sqrt(m.A * m.A + m.B * m.B), sv = Math.Sqrt(m.C * m.C + m.D * m.D);
                if (su > 1e-6 && sv > 1e-6)
                {
                    ux = m.A / su; uy = m.B / su; vx = m.C / sv; vy = m.D / sv;
                    if (size > 0) size *= sv;
                    ox = m.E; oy = m.F;
                }
            }
            double extent = Math.Abs(vx) > Math.Abs(vy) ? r - l : t - b;
            // Fall back to the box when the size looks wrong (some PDFs scale text in odd ways).
            if (size <= 0 || size > extent * 2.2 || size < extent * 0.35) size = extent * 0.82;
            if (ox < l - size * 2 || ox > r + size * 2 || oy < b - size * 2 || oy > t + size * 2) { ox = l; oy = b + extent * 0.2; }
            string font = "";
            bool bold = false, italic = false;
            var f = Native.FPDFTextObj_GetFont(obj);
            if (f != IntPtr.Zero)
            {
                uint n = Native.FPDFFont_GetFontName(f, nameBuffer, (uint)nameBuffer.Length);
                if (n > 1) font = System.Text.Encoding.ASCII.GetString(nameBuffer, 0, (int)Math.Min(n - 1, nameBuffer.Length));
                int weight = Native.FPDFFont_GetWeight(f);
                bold = weight >= 600 || font.Contains("Bold", StringComparison.OrdinalIgnoreCase) || font.Contains("Black", StringComparison.OrdinalIgnoreCase) || font.Contains("Heavy", StringComparison.OrdinalIgnoreCase);
                if (Native.FPDFFont_GetItalicAngle(f, out int angle) != 0 && angle != 0) italic = true;
                if (font.Contains("Italic", StringComparison.OrdinalIgnoreCase) || font.Contains("Oblique", StringComparison.OrdinalIgnoreCase)) italic = true;
            }
            var color = Colors.Black;
            if (Native.FPDFPageObj_GetFillColor(obj, out uint cr, out uint cg, out uint cb, out uint ca) != 0) color = Color.FromRgb((byte)cr, (byte)cg, (byte)cb);
            list.Add(new PdfTextPiece(i, text, Shown(page, l, b, r, t), Math.Round(size, 2), CleanFontName(font), bold, italic, color, ox, oy, ux, uy, vx, vy, new Rect(l, b, r - l, t - b)));
        }
        return list;
    }

    private static string TextOf(IntPtr obj, IntPtr textPage)
    {
        if (textPage == IntPtr.Zero) return "";
        uint needed = Native.FPDFTextObj_GetText(obj, textPage, IntPtr.Zero, 0);
        if (needed <= 2) return "";
        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            uint got = Native.FPDFTextObj_GetText(obj, textPage, buffer, needed);
            var s = Marshal.PtrToStringUni(buffer, (int)Math.Max(0, got / 2 - 1)) ?? "";
            return new string(s.Select(c => c is '\r' or '\n' or '\t' || char.IsControl(c) ? ' ' : c).ToArray());
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>"ABCDEF+Calibri-Bold" → "Calibri-Bold".</summary>
    private static string CleanFontName(string name)
    {
        int plus = name.IndexOf('+');
        if (plus == 6) name = name[(plus + 1)..];
        return name;
    }

    /// <summary>Groups text pieces into lines, then lines into paragraphs.</summary>
    internal static List<PdfParagraph> Group(int page, List<PdfTextPiece> pieces)
    {
        // Lines: pieces whose middles share a row and that sit close together.
        var lines = new List<List<PdfTextPiece>>();
        foreach (var p in pieces.OrderBy(p => Math.Round(p.Box.Top / 2)).ThenBy(p => p.Box.Left))
        {
            double mid = p.Box.Top + p.Box.Height / 2;
            List<PdfTextPiece>? target = null;
            foreach (var line in lines)
            {
                var last = line[^1];
                var box = Union(line.Select(x => x.Box));
                bool sameRow = mid > box.Top && mid < box.Bottom && Math.Abs(last.Size - p.Size) <= Math.Max(last.Size, p.Size) * 0.35;
                bool near = p.Box.Left - box.Right < Math.Max(p.Size, last.Size) * UnitsPerPoint * 3 && p.Box.Right > box.Left - p.Size * UnitsPerPoint;
                if (sameRow && near) { target = line; break; }
            }
            if (target == null) lines.Add([p]);
            else target.Add(p);
        }
        foreach (var line in lines) line.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));
        lines.Sort((a, b) => Union(a.Select(x => x.Box)).Top.CompareTo(Union(b.Select(x => x.Box)).Top));

        var paragraphs = new List<List<List<PdfTextPiece>>>();
        foreach (var line in lines)
        {
            var box = Union(line.Select(x => x.Box));
            var first = line[0];
            var current = paragraphs.Count > 0 ? paragraphs[^1] : null;
            if (current != null)
            {
                var prev = current[^1];
                var prevBox = Union(prev.Select(x => x.Box));
                var paraBox = Union(current.SelectMany(l => l).Select(x => x.Box));
                double size = first.Size * UnitsPerPoint;
                bool sameLook = Math.Abs(prev[0].Size - first.Size) <= Math.Max(prev[0].Size, first.Size) * 0.2 && prev[0].Bold == first.Bold;
                double gap = box.Top - prevBox.Bottom;
                bool close = gap < size * 0.95 && gap > -size * 0.5;
                bool overlaps = box.Left < paraBox.Right && box.Right > paraBox.Left && Math.Abs(box.Left - paraBox.Left) < size * 4;
                if (sameLook && close && overlaps) { current.Add(line); continue; }
            }
            paragraphs.Add([line]);
        }

        var result = new List<PdfParagraph>();
        foreach (var para in paragraphs)
        {
            var all = para.SelectMany(l => l).ToList();
            var box = Union(all.Select(x => x.Box));
            var lineTexts = para.Select(LineText).ToList();
            // Keep line breaks after lines that end well short of the paragraph's right edge.
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < para.Count; i++)
            {
                var t = lineTexts[i].Trim();
                if (i > 0)
                {
                    var prevBox = Union(para[i - 1].Select(x => x.Box));
                    bool shortLine = prevBox.Right < box.Right - box.Width * 0.28;
                    if (shortLine) sb.Append('\n');
                    else if (sb.Length > 0 && sb[^1] == '-') sb.Length--;
                    else sb.Append(' ');
                }
                sb.Append(t);
            }
            var f = all[0];
            // Width along the text direction, from the page-space boxes.
            double width = all.Max(p => Project(p.PdfBox, f.Ux, f.Uy).Max) - all.Min(p => Project(p.PdfBox, f.Ux, f.Uy).Min);
            var firstLine = para[0];
            double ox = firstLine[0].OriginX, oy = firstLine[0].OriginY;
            double gapPts = f.Size * 1.2;
            if (para.Count > 1)
            {
                var second = para[1][0];
                double d = Math.Abs((second.OriginX - ox) * f.Vx + (second.OriginY - oy) * f.Vy);
                if (d > f.Size * 0.8 && d < f.Size * 3) gapPts = d;
            }
            // Start the paragraph at the left-most line (first lines are often indented).
            double minU = para.Min(l => (l[0].OriginX - ox) * f.Ux + (l[0].OriginY - oy) * f.Uy);
            if (minU < 0) { ox += minU * f.Ux; oy += minU * f.Uy; }
            result.Add(new PdfParagraph
            {
                Page = page, Pieces = all, Lines = lineTexts, Box = box, EditText = sb.ToString(),
                OriginX = ox, OriginY = oy, Width = Math.Max(width, f.Size * 2), LineGap = gapPts,
            });
        }
        return result;
    }

    private static (double Min, double Max) Project(Rect r, double ux, double uy)
    {
        double[] v = [r.Left * ux + r.Top * uy, r.Right * ux + r.Top * uy, r.Left * ux + r.Bottom * uy, r.Right * ux + r.Bottom * uy];
        return (v.Min(), v.Max());
    }

    private static string LineText(List<PdfTextPiece> line)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < line.Count; i++)
        {
            var p = line[i];
            if (i > 0)
            {
                double gap = p.Box.Left - line[i - 1].Box.Right;
                if (gap > p.Size * UnitsPerPoint * 0.18 && sb.Length > 0 && sb[^1] != ' ' && !p.Text.StartsWith(' ')) sb.Append(' ');
            }
            sb.Append(p.Text);
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), " {2,}", " ");
    }

    private static Rect Union(IEnumerable<Rect> rects)
    {
        Rect u = Rect.Empty;
        foreach (var r in rects) u.Union(r);
        return u;
    }

    // ===== Changing text =====

    /// <summary>Replaces paragraphs of text: removes their text objects and sets the new text in the same spot,
    /// wrapped to the paragraph's width, in a matching Windows font (embedded).</summary>
    public static byte[] EditText(byte[] bytes, IReadOnlyList<TextEdit> edits)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            var fonts = new Dictionary<string, IntPtr>();
            try
            {
                foreach (var group in edits.GroupBy(e => e.Paragraph.Page))
                {
                    var page = Native.FPDF_LoadPage(doc, group.Key);
                    if (page == IntPtr.Zero) throw new InvalidOperationException($"Page {group.Key + 1} couldn't be read.");
                    try
                    {
                        // Collect every object first: indexes shift as objects are removed.
                        var remove = new List<IntPtr>();
                        foreach (var e in group)
                            foreach (int i in e.Paragraph.Objects)
                            {
                                var obj = Native.FPDFPage_GetObject(page, i);
                                if (obj != IntPtr.Zero && Native.FPDFPageObj_GetType(obj) == ObjText) remove.Add(obj);
                            }
                        foreach (var obj in remove.Distinct())
                            if (Native.FPDFPage_RemoveObject(page, obj) != 0) Native.FPDFPageObj_Destroy(obj);
                        foreach (var e in group) SetText(doc, page, e, fonts);
                        if (Native.FPDFPage_GenerateContent(page) == 0) throw new InvalidOperationException("pdfium couldn't rewrite the page.");
                    }
                    finally { Native.FPDF_ClosePage(page); }
                }
                return SaveCopy(doc, Native.FPDF_NO_INCREMENTAL);
            }
            finally
            {
                foreach (var f in fonts.Values) Native.FPDFFont_Close(f);
                CloseDoc(doc, data);
            }
        }
    }

    private static void SetText(IntPtr doc, IntPtr page, TextEdit e, Dictionary<string, IntPtr> fonts)
    {
        var p = e.Paragraph;
        var s = e.Style;
        var first = p.Pieces[0];
        if (e.Text.Trim().Length == 0) return;
        string key = $"{s.Family}|{s.Bold}|{s.Italic}";
        if (!fonts.TryGetValue(key, out var font))
        {
            font = LoadFont(doc, s);
            fonts[key] = font;
        }
        var lines = Wrap(e.Text, s, p.Width);
        double gap = Math.Max(p.LineGap * s.Size / Math.Max(1, p.Size), s.Size * 1.05);
        for (int i = 0; i < lines.Count; i++)
        {
            var (line, width) = lines[i];
            if (line.Length == 0) continue;
            var obj = Native.FPDFPageObj_CreateTextObj(doc, font, (float)s.Size);
            if (obj == IntPtr.Zero) throw new InvalidOperationException("pdfium couldn't make the text.");
            Native.FPDFText_SetText(obj, line);
            Native.FPDFPageObj_SetFillColor(obj, s.Color.R, s.Color.G, s.Color.B, 255);
            double shift = s.Align switch { TextAlignment.Center => (p.Width - width) / 2, TextAlignment.Right => p.Width - width, _ => 0 };
            double x = p.OriginX + first.Ux * shift - first.Vx * gap * i;
            double y = p.OriginY + first.Uy * shift - first.Vy * gap * i;
            Native.FPDFPageObj_Transform(obj, first.Ux, first.Uy, first.Vx, first.Vy, x, y);
            Native.FPDFPage_InsertObject(page, obj);
        }
    }

    private static IntPtr LoadFont(IntPtr doc, TextStyle s)
    {
        var path = FontFile(s.Family, s.Bold, s.Italic);
        if (path != null)
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                var f = Native.FPDFText_LoadFont(doc, bytes, (uint)bytes.Length, Native.FPDF_FONT_TRUETYPE, 1);
                if (f != IntPtr.Zero) return f;
            }
            catch (IOException) { /* fall back to a standard font */ }
            catch (UnauthorizedAccessException) { }
        }
        string standard = StandardFont(s.Family, s.Bold, s.Italic);
        var std = Native.FPDFText_LoadStandardFont(doc, standard);
        return std != IntPtr.Zero ? std : throw new InvalidOperationException("No font could be loaded for the new text.");
    }

    private static string StandardFont(string family, bool bold, bool italic)
    {
        string f = family.ToLowerInvariant();
        if (f.Contains("times") || f.Contains("georgia") || f.Contains("garamond") || f.Contains("serif") && !f.Contains("sans") || f.Contains("cambria") || f.Contains("book"))
            return bold && italic ? "Times-BoldItalic" : bold ? "Times-Bold" : italic ? "Times-Italic" : "Times-Roman";
        if (f.Contains("courier") || f.Contains("mono") || f.Contains("consol"))
            return bold && italic ? "Courier-BoldOblique" : bold ? "Courier-Bold" : italic ? "Courier-Oblique" : "Courier";
        return bold && italic ? "Helvetica-BoldOblique" : bold ? "Helvetica-Bold" : italic ? "Helvetica-Oblique" : "Helvetica";
    }

    /// <summary>The .ttf/.otf file Windows uses for a family and style (not .ttc collections, which pdfium can't embed).</summary>
    public static string? FontFile(string family, bool bold, bool italic)
    {
        try
        {
            var tf = new Typeface(new FontFamily(family), italic ? FontStyles.Italic : FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            if (!tf.TryGetGlyphTypeface(out var gt)) return null;
            var path = gt.FontUri.LocalPath;
            if (!File.Exists(path) || path.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase)) return null;
            return path;
        }
        catch { return null; }
    }

    /// <summary>Measures text in a Windows font, in points at <paramref name="size"/>.</summary>
    public static double Measure(string text, string family, double size, bool bold, bool italic)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily(family), italic ? FontStyles.Italic : FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            size, Brushes.Black, 1.0);
        return ft.WidthIncludingTrailingWhitespace;
    }

    internal static List<(string Text, double Width)> Wrap(string text, TextStyle s, double width)
    {
        var result = new List<(string, double)>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var words = raw.Split(' ');
            string line = "";
            foreach (var w in words)
            {
                var candidate = line.Length == 0 ? w : line + " " + w;
                if (line.Length > 0 && Measure(candidate, s.Family, s.Size, s.Bold, s.Italic) > width * 1.02)
                {
                    result.Add((line, Measure(line, s.Family, s.Size, s.Bold, s.Italic)));
                    line = w;
                }
                else line = candidate;
            }
            result.Add((line, Measure(line, s.Family, s.Size, s.Bold, s.Italic)));
        }
        return result;
    }

    /// <summary>The Windows font family closest to a PDF font name ("Calibri-Bold" → "Calibri").</summary>
    public static string MatchFamily(string pdfFont)
    {
        string name = pdfFont.Split('-', ',')[0].Replace("MT", "").Replace("PS", "").Trim();
        string lower = name.ToLowerInvariant();
        if (lower.StartsWith("helvetica") || lower.StartsWith("arial")) return "Arial";
        if (lower.StartsWith("times")) return "Times New Roman";
        if (lower.StartsWith("courier")) return "Courier New";
        if (lower.Length == 0) return "Arial";
        // Split CamelCase names ("TimesNewRoman", "SegoeUI") and look for an installed family.
        var spaced = System.Text.RegularExpressions.Regex.Replace(name, "(?<=[a-z])(?=[A-Z])", " ");
        foreach (var candidate in new[] { name, spaced })
            if (Fonts.SystemFontFamilies.Any(f => string.Equals(f.Source, candidate, StringComparison.OrdinalIgnoreCase))) return candidate;
        if (lower.Contains("serif") && !lower.Contains("sans")) return "Times New Roman";
        if (lower.Contains("mono") || lower.Contains("code")) return "Consolas";
        return "Arial";
    }

    // ===== Pictures, flattening, pages without text =====

    /// <summary>The pictures on a page, as PNGs, with where they are (page units as shown).</summary>
    public static List<PdfPicture> Pictures(byte[] bytes, int pageIndex, int maxPictures = 40)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            var list = new List<PdfPicture>();
            try
            {
                var page = Native.FPDF_LoadPage(doc, pageIndex);
                if (page == IntPtr.Zero) return list;
                try
                {
                    int count = Native.FPDFPage_CountObjects(page);
                    for (int i = 0; i < count && list.Count < maxPictures; i++)
                    {
                        var obj = Native.FPDFPage_GetObject(page, i);
                        if (obj == IntPtr.Zero || Native.FPDFPageObj_GetType(obj) != ObjImage) continue;
                        if (Native.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t) == 0 || r - l < 8 || t - b < 8) continue;
                        var bmp = Native.FPDFImageObj_GetRenderedBitmap(doc, page, obj);
                        if (bmp == IntPtr.Zero) continue;
                        try
                        {
                            var source = ToBitmapSource(bmp);
                            if (source == null) continue;
                            list.Add(new PdfPicture(pageIndex, Shown(page, l, b, r, t), Printing.Encode(source, jpeg: false), source.PixelWidth, source.PixelHeight));
                        }
                        finally { Native.FPDFBitmap_Destroy(bmp); }
                    }
                }
                finally { Native.FPDF_ClosePage(page); }
            }
            finally { CloseDoc(doc, data); }
            return list;
        }
    }

    private static BitmapSource? ToBitmapSource(IntPtr bmp)
    {
        int w = Native.FPDFBitmap_GetWidth(bmp), h = Native.FPDFBitmap_GetHeight(bmp), stride = Native.FPDFBitmap_GetStride(bmp);
        int format = Native.FPDFBitmap_GetFormat(bmp);
        if (w <= 0 || h <= 0 || w * h > 40_000_000) return null;
        var buffer = Native.FPDFBitmap_GetBuffer(bmp);
        var raw = new byte[stride * h];
        Marshal.Copy(buffer, raw, 0, raw.Length);
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4, s = y * stride;
                switch (format)
                {
                    case 1: pixels[o] = pixels[o + 1] = pixels[o + 2] = raw[s + x]; pixels[o + 3] = 255; break; // gray
                    case 2: pixels[o] = raw[s + x * 3]; pixels[o + 1] = raw[s + x * 3 + 1]; pixels[o + 2] = raw[s + x * 3 + 2]; pixels[o + 3] = 255; break; // BGR
                    case 3: pixels[o] = raw[s + x * 4]; pixels[o + 1] = raw[s + x * 4 + 1]; pixels[o + 2] = raw[s + x * 4 + 2]; pixels[o + 3] = 255; break; // BGRx
                    default: pixels[o] = raw[s + x * 4]; pixels[o + 1] = raw[s + x * 4 + 1]; pixels[o + 2] = raw[s + x * 4 + 2]; pixels[o + 3] = raw[s + x * 4 + 3]; break; // BGRA
                }
            }
        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        src.Freeze();
        return src;
    }

    /// <summary>Draws a page with its text left out (the background for PowerPoint slides with editable text on top).</summary>
    public static BitmapSource RenderWithoutText(byte[] bytes, int pageIndex, double scale)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            try
            {
                var page = Native.FPDF_LoadPage(doc, pageIndex);
                if (page == IntPtr.Zero) throw new InvalidOperationException($"Page {pageIndex + 1} couldn't be read.");
                try
                {
                    for (int i = Native.FPDFPage_CountObjects(page) - 1; i >= 0; i--)
                    {
                        var obj = Native.FPDFPage_GetObject(page, i);
                        if (obj != IntPtr.Zero && Native.FPDFPageObj_GetType(obj) == ObjText && Native.FPDFPage_RemoveObject(page, obj) != 0)
                            Native.FPDFPageObj_Destroy(obj);
                    }
                    Native.FPDFPage_GenerateContent(page);
                    double pw = Native.FPDF_GetPageWidthF(page), ph = Native.FPDF_GetPageHeightF(page);
                    int w = Math.Max(1, (int)Math.Round(pw * scale)), h = Math.Max(1, (int)Math.Round(ph * scale));
                    var bitmap = Native.FPDFBitmap_Create(w, h, 1);
                    if (bitmap == IntPtr.Zero) throw new OutOfMemoryException("Not enough memory to draw the page.");
                    try
                    {
                        Native.FPDFBitmap_FillRect(bitmap, 0, 0, w, h, 0xFFFFFFFF);
                        Native.FPDF_RenderPageBitmap(bitmap, page, 0, 0, w, h, 0, Native.FPDF_ANNOT);
                        int stride = Native.FPDFBitmap_GetStride(bitmap);
                        var pixels = new byte[w * h * 4];
                        var buffer = Native.FPDFBitmap_GetBuffer(bitmap);
                        for (int y = 0; y < h; y++) Marshal.Copy(buffer + y * stride, pixels, y * w * 4, w * 4);
                        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
                        bmp.Freeze();
                        return bmp;
                    }
                    finally { Native.FPDFBitmap_Destroy(bitmap); }
                }
                finally { Native.FPDF_ClosePage(page); }
            }
            finally { CloseDoc(doc, data); }
        }
    }

    /// <summary>Makes form fields and comments part of the page (they can't be changed afterwards).</summary>
    public static byte[] Flatten(byte[] bytes, ISet<int>? pages = null)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            try
            {
                int count = Native.FPDF_GetPageCount(doc);
                for (int i = 0; i < count; i++)
                {
                    if (pages != null && !pages.Contains(i)) continue;
                    var page = Native.FPDF_LoadPage(doc, i);
                    if (page == IntPtr.Zero) continue;
                    try { Native.FPDFPage_Flatten(page, 1); }
                    finally { Native.FPDF_ClosePage(page); }
                }
                return SaveCopy(doc, Native.FPDF_NO_INCREMENTAL);
            }
            finally { CloseDoc(doc, data); }
        }
    }

    /// <summary>True when the PDF is tagged for screen readers.</summary>
    public static bool IsTagged(byte[] bytes)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            try { return Native.FPDFCatalog_IsTagged(doc) != 0; }
            finally { CloseDoc(doc, data); }
        }
    }

    /// <summary>One element of the accessibility tag tree: its type (P, H1, Figure…), alt text and children.</summary>
    public sealed record TagNode(string Type, string Title, string AltText, List<TagNode> Children);

    /// <summary>The tag tree of every page (empty for untagged PDFs).</summary>
    public static List<(int Page, List<TagNode> Tags)> Tags(byte[] bytes, int maxPages = 200)
    {
        lock (Gate)
        {
            var result = new List<(int, List<TagNode>)>();
            var (doc, data) = OpenDoc(bytes, null);
            try
            {
                int count = Math.Min(maxPages, Native.FPDF_GetPageCount(doc));
                for (int i = 0; i < count; i++)
                {
                    var page = Native.FPDF_LoadPage(doc, i);
                    if (page == IntPtr.Zero) continue;
                    var tree = Native.FPDF_StructTree_GetForPage(page);
                    try
                    {
                        if (tree == IntPtr.Zero) continue;
                        var nodes = new List<TagNode>();
                        int n = Native.FPDF_StructTree_CountChildren(tree);
                        int budget = 3000;
                        for (int k = 0; k < n; k++)
                        {
                            var el = Native.FPDF_StructTree_GetChildAtIndex(tree, k);
                            if (el != IntPtr.Zero) nodes.Add(ReadTag(el, 0, ref budget));
                        }
                        if (nodes.Count > 0) result.Add((i, nodes));
                    }
                    finally
                    {
                        if (tree != IntPtr.Zero) Native.FPDF_StructTree_Close(tree);
                        Native.FPDF_ClosePage(page);
                    }
                }
            }
            finally { CloseDoc(doc, data); }
            return result;
        }
    }

    private static TagNode ReadTag(IntPtr el, int depth, ref int budget)
    {
        budget--;
        string type = StructString(el, Native.FPDF_StructElement_GetType);
        string title = StructString(el, Native.FPDF_StructElement_GetTitle);
        string alt = StructString(el, Native.FPDF_StructElement_GetAltText);
        var children = new List<TagNode>();
        if (depth < 12 && budget > 0)
        {
            int n = Native.FPDF_StructElement_CountChildren(el);
            for (int k = 0; k < n && budget > 0; k++)
            {
                var c = Native.FPDF_StructElement_GetChildAtIndex(el, k);
                if (c != IntPtr.Zero) children.Add(ReadTag(c, depth + 1, ref budget));
            }
        }
        return new TagNode(type, title, alt, children);
    }

    private delegate uint StructGetter(IntPtr element, IntPtr buffer, uint length);

    private static string StructString(IntPtr el, StructGetter getter)
    {
        uint needed = getter(el, IntPtr.Zero, 0);
        if (needed <= 2 || needed > 1 << 20) return "";
        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            uint got = getter(el, buffer, needed);
            return Marshal.PtrToStringUni(buffer, (int)Math.Max(0, got / 2 - 1)) ?? "";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool HasWidgets(IntPtr page)
    {
        int n = Native.FPDFPage_GetAnnotCount(page);
        for (int i = 0; i < n; i++)
        {
            var a = Native.FPDFPage_GetAnnot(page, i);
            if (a == IntPtr.Zero) continue;
            int subtype = Native.FPDFAnnot_GetSubtype(a);
            Native.FPDFPage_CloseAnnot(a);
            if (subtype == 20) return true; // FPDF_ANNOT_WIDGET
        }
        return false;
    }

    private static partial class Native
    {
        public const uint FPDF_NO_INCREMENTAL = 2;
        [DllImport(Dll)] public static extern int FPDFPage_GetAnnotCount(IntPtr page);
        [DllImport(Dll)] public static extern IntPtr FPDFPage_GetAnnot(IntPtr page, int index);
        [DllImport(Dll)] public static extern int FPDFAnnot_GetSubtype(IntPtr annot);
        [DllImport(Dll)] public static extern void FPDFPage_CloseAnnot(IntPtr annot);
        public const int FPDF_FONT_TRUETYPE = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct Matrix { public float A, B, C, D, E, F; }

        [DllImport(Dll)] public static extern int FPDFPage_CountObjects(IntPtr page);
        [DllImport(Dll)] public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);
        [DllImport(Dll)] public static extern int FPDFPageObj_GetType(IntPtr obj);
        [DllImport(Dll)] public static extern int FPDFPageObj_GetBounds(IntPtr obj, out float left, out float bottom, out float right, out float top);
        [DllImport(Dll)] public static extern int FPDFPageObj_GetMatrix(IntPtr obj, out Matrix matrix);
        [DllImport(Dll)] public static extern int FPDFPageObj_GetFillColor(IntPtr obj, out uint r, out uint g, out uint b, out uint a);
        [DllImport(Dll)] public static extern int FPDFPageObj_SetFillColor(IntPtr obj, uint r, uint g, uint b, uint a);
        [DllImport(Dll)] public static extern void FPDFPageObj_Transform(IntPtr obj, double a, double b, double c, double d, double e, double f);
        [DllImport(Dll)] public static extern void FPDFPageObj_Destroy(IntPtr obj);
        [DllImport(Dll)] public static extern int FPDFPage_RemoveObject(IntPtr page, IntPtr obj);
        [DllImport(Dll)] public static extern void FPDFPage_InsertObject(IntPtr page, IntPtr obj);
        [DllImport(Dll)] public static extern int FPDFPage_GenerateContent(IntPtr page);
        [DllImport(Dll)] public static extern int FPDFPage_Flatten(IntPtr page, int flag);
        [DllImport(Dll)] public static extern uint FPDFTextObj_GetText(IntPtr obj, IntPtr textPage, IntPtr buffer, uint length);
        [DllImport(Dll)] public static extern int FPDFTextObj_GetFontSize(IntPtr obj, out float size);
        [DllImport(Dll)] public static extern IntPtr FPDFTextObj_GetFont(IntPtr obj);
        [DllImport(Dll)] public static extern uint FPDFFont_GetFontName(IntPtr font, byte[] buffer, uint length);
        [DllImport(Dll)] public static extern int FPDFFont_GetWeight(IntPtr font);
        [DllImport(Dll)] public static extern int FPDFFont_GetItalicAngle(IntPtr font, out int angle);
        [DllImport(Dll)] public static extern void FPDFFont_Close(IntPtr font);
        [DllImport(Dll)] public static extern IntPtr FPDFText_LoadFont(IntPtr doc, byte[] data, uint size, int fontType, int cid);
        [DllImport(Dll, CharSet = CharSet.Ansi, BestFitMapping = false)] public static extern IntPtr FPDFText_LoadStandardFont(IntPtr doc, string font);
        [DllImport(Dll)] public static extern IntPtr FPDFPageObj_CreateTextObj(IntPtr doc, IntPtr font, float size);
        [DllImport(Dll)] public static extern int FPDFText_SetText(IntPtr obj, [MarshalAs(UnmanagedType.LPWStr)] string text);
        [DllImport(Dll)] public static extern IntPtr FPDFImageObj_GetRenderedBitmap(IntPtr doc, IntPtr page, IntPtr obj);
        [DllImport(Dll)] public static extern int FPDFBitmap_GetWidth(IntPtr bitmap);
        [DllImport(Dll)] public static extern int FPDFBitmap_GetHeight(IntPtr bitmap);
        [DllImport(Dll)] public static extern int FPDFBitmap_GetFormat(IntPtr bitmap);
        [DllImport(Dll)] public static extern int FPDF_DeviceToPage(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int deviceX, int deviceY, out double pageX, out double pageY);
        [DllImport(Dll)] public static extern int FPDFCatalog_IsTagged(IntPtr doc);
        [DllImport(Dll)] public static extern IntPtr FPDF_StructTree_GetForPage(IntPtr page);
        [DllImport(Dll)] public static extern void FPDF_StructTree_Close(IntPtr tree);
        [DllImport(Dll)] public static extern int FPDF_StructTree_CountChildren(IntPtr tree);
        [DllImport(Dll)] public static extern IntPtr FPDF_StructTree_GetChildAtIndex(IntPtr tree, int index);
        [DllImport(Dll)] public static extern uint FPDF_StructElement_GetType(IntPtr element, IntPtr buffer, uint length);
        [DllImport(Dll)] public static extern uint FPDF_StructElement_GetTitle(IntPtr element, IntPtr buffer, uint length);
        [DllImport(Dll)] public static extern uint FPDF_StructElement_GetAltText(IntPtr element, IntPtr buffer, uint length);
        [DllImport(Dll)] public static extern int FPDF_StructElement_CountChildren(IntPtr element);
        [DllImport(Dll)] public static extern IntPtr FPDF_StructElement_GetChildAtIndex(IntPtr element, int index);
    }
}
