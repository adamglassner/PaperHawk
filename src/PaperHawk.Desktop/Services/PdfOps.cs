using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfPageModel = PdfSharp.Pdf.PdfPage;
using PdfDoc = PdfSharp.Pdf.PdfDocument;

namespace PaperHawk.Services;

public enum OverlayKind { Text, Image, Ink, Box, InvisibleText }

/// <summary>Something drawn onto a page for good (Fill &amp; Sign text and signatures, text boxes, pictures, watermarks,
/// page numbers, OCR text). <see cref="Area"/> is in page units as the page is shown.</summary>
public sealed class Overlay
{
    public required int Page { get; init; }
    public required OverlayKind Kind { get; init; }
    public required Rect Area { get; init; }
    public string Text { get; init; } = "";
    /// <summary>Font size in PDF points.</summary>
    public double FontSize { get; init; } = 12;
    public string Font { get; init; } = "Segoe UI";
    public bool Bold { get; init; }
    public Color Color { get; init; } = Colors.Black;
    public double Opacity { get; init; } = 1;
    /// <summary>Degrees clockwise around the middle of <see cref="Area"/> (watermarks).</summary>
    public double Angle { get; init; }
    public TextAlignment Align { get; init; } = TextAlignment.Left;
    /// <summary>PNG or JPEG bytes for <see cref="OverlayKind.Image"/>.</summary>
    public byte[]? Image { get; init; }
    /// <summary>Lines for <see cref="OverlayKind.Ink"/>, in page units.</summary>
    public IReadOnlyList<Point[]> Strokes { get; init; } = [];
    /// <summary>Line width in points (ink, box outline).</summary>
    public double StrokeWidth { get; init; } = 2;
    public bool Filled { get; init; } = true;
}

public enum MarkupKind { Highlight, Underline, StrikeOut, Note, Ink, Square }

/// <summary>A comment to add to a page (a real PDF annotation that other PDF apps show too).</summary>
public sealed class NewAnnotation
{
    public required int Page { get; init; }
    public required MarkupKind Kind { get; init; }
    /// <summary>Text lines for highlights, underlines and strike-throughs; the spot for a note; the box for a square.</summary>
    public required Rect[] Rects { get; init; }
    public string Author { get; init; } = "";
    public string Text { get; init; } = "";
    public IReadOnlyList<Point[]> Strokes { get; init; } = [];
    public Color Color { get; init; } = Color.FromRgb(255, 214, 51);
    public double Width { get; init; } = 2;
}

/// <summary>A comment read from a PDF.</summary>
public sealed record PdfAnnotationInfo(int Page, int Index, string Subtype, string Author, string Contents, DateTime? Date, Rect Area);

public sealed record PdfInfo(string Title, string Author, string Subject, string Keywords, string Creator, string Producer,
    DateTime? Created, DateTime? Modified, string Version);

/// <summary>Who may do what with a password-protected PDF.</summary>
public sealed record PdfPermissions(bool Print = true, bool Copy = true, bool Edit = true, bool Comment = true);

/// <summary>
/// Every change PaperHawk makes to a PDF, done with PDFsharp. Each takes the PDF's bytes and returns the changed PDF's
/// bytes, which keeps undo simple (see <see cref="PdfSession"/>). Page numbers are 0-based here.
/// Positions are in page units as the page is shown on screen; they're converted to PDF space here, rotation included.
/// </summary>
public static class PdfOps
{
    private static PdfDoc Open(byte[] bytes, PdfDocumentOpenMode mode = PdfDocumentOpenMode.Modify)
        => PdfReader.Open(new MemoryStream(bytes), mode);

    private static byte[] Save(PdfDoc doc)
    {
        var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
    }

    public static int PageCount(byte[] bytes) => Open(bytes, PdfDocumentOpenMode.Import).PageCount;

    // ===== Geometry =====

    /// <summary>How a page is shown: its crop box in PDF space, its rotation, and where XGraphics puts its origin.</summary>
    private readonly record struct Geom(double X1, double Y1, double W, double H, int Rotate, double MediaX1, double MediaY2)
    {
        public double ShownWidth => Rotate % 180 == 0 ? W : H;
        public double ShownHeight => Rotate % 180 == 0 ? H : W;
    }

    private static Geom GeomOf(PdfPageModel page)
    {
        var media = page.MediaBox;
        var crop = page.Elements.ContainsKey("/CropBox") ? page.CropBox : media;
        if (crop.IsEmpty || crop.Width <= 0) crop = media;
        int r = ((page.Rotate % 360) + 360) % 360;
        // XGraphics flips y using the page height as PDFsharp reports it, which is the media box *width* for pages
        // rotated 90° or 270°. Matching that keeps drawings where they were placed on rotated pages.
        double flip = media.Y1 + page.Height.Point;
        return new Geom(crop.X1, crop.Y1, crop.Width, crop.Height, r, media.X1, flip);
    }

    /// <summary>Shown point (points, top-left origin) to PDF user space (bottom-left origin).</summary>
    private static XPoint ToPdf(Geom g, double vx, double vy) => g.Rotate switch
    {
        90 => new XPoint(g.X1 + vy, g.Y1 + vx),
        180 => new XPoint(g.X1 + g.W - vx, g.Y1 + vy),
        270 => new XPoint(g.X1 + g.W - vy, g.Y1 + g.H - vx),
        _ => new XPoint(g.X1 + vx, g.Y1 + g.H - vy),
    };

    /// <summary>PDF user space to shown point (points, top-left origin).</summary>
    private static Point ToShown(Geom g, double px, double py) => g.Rotate switch
    {
        90 => new Point(py - g.Y1, px - g.X1),
        180 => new Point(g.X1 + g.W - px, py - g.Y1),
        270 => new Point(g.Y1 + g.H - py, g.X1 + g.W - px),
        _ => new Point(px - g.X1, g.Y1 + g.H - py),
    };

    private static double Pt(double units) => units / PdfFile.UnitsPerPoint;
    private static Rect Pt(Rect r) => new(Pt(r.X), Pt(r.Y), Pt(r.Width), Pt(r.Height));

    /// <summary>Makes XGraphics draw in shown coordinates (points, top-left origin, rotation undone).</summary>
    private static void UseShownSpace(XGraphics gfx, Geom g)
    {
        var origin = ToPdf(g, 0, 0);
        gfx.TranslateTransform(origin.X - g.MediaX1, g.MediaY2 - origin.Y);
        if (g.Rotate != 0) gfx.RotateTransform(-g.Rotate);
    }

    // ===== Pages =====

    public static byte[] Rotate(byte[] bytes, IEnumerable<int> pages, int degrees)
    {
        var doc = Open(bytes);
        foreach (int i in pages.Distinct())
            doc.Pages[i].Rotate = (((doc.Pages[i].Rotate + degrees) % 360) + 360) % 360;
        return Save(doc);
    }

    public static byte[] Delete(byte[] bytes, IEnumerable<int> pages)
    {
        var doc = Open(bytes);
        var list = pages.Distinct().OrderByDescending(i => i).ToList();
        if (list.Count >= doc.PageCount) throw new InvalidOperationException("A PDF needs at least one page, so PaperHawk can't delete every page.");
        foreach (int i in list) doc.Pages.RemoveAt(i);
        return Save(doc);
    }

    /// <summary>Puts the pages in a new order (every index once).</summary>
    public static byte[] Reorder(byte[] bytes, IReadOnlyList<int> order)
    {
        var doc = Open(bytes);
        int n = doc.PageCount;
        if (order.Count != n || order.Distinct().Count() != n) throw new ArgumentException("The new order must list every page once.");
        // Selection-sort style moves keep the document (bookmarks, forms) intact.
        var current = Enumerable.Range(0, n).ToList();
        for (int target = 0; target < n; target++)
        {
            int from = current.IndexOf(order[target]);
            if (from == target) continue;
            doc.Pages.MovePage(from, target);
            int moved = current[from];
            current.RemoveAt(from);
            current.Insert(target, moved);
        }
        return Save(doc);
    }

    public static byte[] InsertBlank(byte[] bytes, int at, int count = 1)
    {
        var doc = Open(bytes);
        var like = doc.Pages[Math.Clamp(at - 1, 0, doc.PageCount - 1)];
        for (int k = 0; k < count; k++)
        {
            var page = doc.InsertPage(at + k);
            page.Width = XUnit.FromPoint(like.MediaBox.Width);
            page.Height = XUnit.FromPoint(like.MediaBox.Height);
        }
        return Save(doc);
    }

    /// <summary>Inserts every page of <paramref name="other"/> before page <paramref name="at"/>.</summary>
    public static byte[] Insert(byte[] bytes, int at, byte[] other)
    {
        var doc = Open(bytes);
        var src = Open(other, PdfDocumentOpenMode.Import);
        for (int i = 0; i < src.PageCount; i++) doc.InsertPage(at + i, src.Pages[i]);
        return Save(doc);
    }

    /// <summary>A new PDF with just these pages, in this order.</summary>
    public static byte[] Extract(byte[] bytes, IEnumerable<int> pages)
    {
        var src = Open(bytes, PdfDocumentOpenMode.Import);
        var dst = new PdfDoc();
        dst.Info.Title = src.Info.Title;
        dst.Info.Author = src.Info.Author;
        foreach (int i in pages) dst.AddPage(src.Pages[i]);
        return Save(dst);
    }

    /// <summary>Splits into parts of <paramref name="pagesPerPart"/> pages.</summary>
    public static List<byte[]> Split(byte[] bytes, int pagesPerPart)
    {
        int n = PageCount(bytes);
        var parts = new List<byte[]>();
        for (int start = 0; start < n; start += pagesPerPart)
            parts.Add(Extract(bytes, Enumerable.Range(start, Math.Min(pagesPerPart, n - start))));
        return parts;
    }

    /// <summary>One PDF from several PDFs and pictures, in order. Pictures become pages that fit Letter paper.</summary>
    public static byte[] Combine(IEnumerable<(string Name, byte[] Bytes)> files)
    {
        var dst = new PdfDoc();
        var keep = new List<MemoryStream>();
        foreach (var (name, data) in files)
        {
            if (IsPdf(data))
            {
                var src = Open(data, PdfDocumentOpenMode.Import);
                for (int i = 0; i < src.PageCount; i++) dst.AddPage(src.Pages[i]);
            }
            else
            {
                AddImagePage(dst, data, fitLetter: true, keep);
            }
        }
        if (dst.PageCount == 0) throw new InvalidOperationException("There was nothing to combine.");
        var result = Save(dst);
        foreach (var ms in keep) ms.Dispose();
        return result;
    }

    public static bool IsPdf(byte[] data) => data.Length > 4 && data[0] == '%' && data[1] == 'P' && data[2] == 'D' && data[3] == 'F';

    private static void AddImagePage(PdfDoc doc, byte[] imageBytes, bool fitLetter, List<MemoryStream> keep)
    {
        var ms = new MemoryStream(imageBytes);
        keep.Add(ms);
        var img = XImage.FromStream(ms);
        double iw = img.PixelWidth, ih = img.PixelHeight;
        var page = doc.AddPage();
        if (fitLetter)
        {
            bool landscape = iw > ih;
            double pw = landscape ? 792 : 612, ph = landscape ? 612 : 792, margin = 36;
            page.Width = XUnit.FromPoint(pw);
            page.Height = XUnit.FromPoint(ph);
            double s = Math.Min((pw - margin * 2) / iw, (ph - margin * 2) / ih);
            double w = iw * s, h = ih * s;
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(img, (pw - w) / 2, (ph - h) / 2, w, h);
        }
        else
        {
            // One pixel = one point at 96 DPI scale: a 1200-pixel-wide picture makes a 900-point page.
            double w = iw * 0.75, h = ih * 0.75;
            page.Width = XUnit.FromPoint(w);
            page.Height = XUnit.FromPoint(h);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(img, 0, 0, w, h);
        }
    }

    // ===== Creating =====

    public static byte[] FromImages(IEnumerable<byte[]> images, bool fitLetter = true)
    {
        var doc = new PdfDoc();
        var keep = new List<MemoryStream>();
        foreach (var img in images) AddImagePage(doc, img, fitLetter, keep);
        if (doc.PageCount == 0) throw new InvalidOperationException("Pick at least one picture.");
        var result = Save(doc);
        foreach (var ms in keep) ms.Dispose();
        return result;
    }

    /// <summary>Pictures as full pages of the given size (points).</summary>
    public static byte[] FromPictures(IEnumerable<(byte[] Image, double Width, double Height)> pictures, string title = "Untitled")
    {
        var doc = new PdfDoc();
        doc.Info.Title = title;
        var keep = new List<MemoryStream>();
        foreach (var (image, w, h) in pictures)
        {
            var ms = new MemoryStream(image);
            keep.Add(ms);
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(w);
            page.Height = XUnit.FromPoint(h);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(XImage.FromStream(ms), 0, 0, w, h);
        }
        var result = Save(doc);
        foreach (var ms in keep) ms.Dispose();
        return result;
    }

    /// <summary>Blank pages; sizes in points (Letter is 612 × 792).</summary>
    public static byte[] Blank(int pages, double width = 612, double height = 792)
    {
        var doc = new PdfDoc();
        doc.Info.Title = "Untitled";
        for (int i = 0; i < Math.Max(1, pages); i++)
        {
            var p = doc.AddPage();
            p.Width = XUnit.FromPoint(width);
            p.Height = XUnit.FromPoint(height);
        }
        return Save(doc);
    }

    /// <summary>Plain text set in pages (Letter, 1-inch margins), wrapping long lines.</summary>
    public static byte[] FromText(string text, string title = "Untitled", double fontSize = 11, string font = "Segoe UI")
    {
        var doc = new PdfDoc();
        doc.Info.Title = title;
        var xfont = new XFont(font, fontSize);
        const double margin = 72, pw = 612, ph = 792;
        double lineHeight = fontSize * 1.45, maxWidth = pw - margin * 2;
        XGraphics? gfx = null;
        double y = 0;
        void NewPage()
        {
            gfx?.Dispose();
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(pw);
            page.Height = XUnit.FromPoint(ph);
            gfx = XGraphics.FromPdfPage(page);
            y = margin;
        }
        NewPage();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var words = raw.Replace("\t", "    ").Split(' ');
            var line = "";
            void Flush(string l)
            {
                if (y + lineHeight > ph - margin) NewPage();
                gfx!.DrawString(l, xfont, XBrushes.Black, new XRect(margin, y, maxWidth, lineHeight), XStringFormats.TopLeft);
                y += lineHeight;
            }
            foreach (var w in words)
            {
                var candidate = line.Length == 0 ? w : line + " " + w;
                if (gfx!.MeasureString(candidate, xfont).Width > maxWidth && line.Length > 0) { Flush(line); line = w; }
                else line = candidate;
            }
            Flush(line);
        }
        gfx?.Dispose();
        return Save(doc);
    }

    // ===== Drawing on pages =====

    public static byte[] Stamp(byte[] bytes, IEnumerable<Overlay> overlays)
    {
        var doc = Open(bytes);
        var keep = new List<MemoryStream>();
        foreach (var group in overlays.GroupBy(o => o.Page))
        {
            var page = doc.Pages[group.Key];
            var g = GeomOf(page);
            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            UseShownSpace(gfx, g);
            foreach (var o in group) Draw(gfx, o, keep);
        }
        var result = Save(doc);
        foreach (var ms in keep) ms.Dispose();
        return result;
    }

    private static XColor X(Color c, double opacity = 1) => XColor.FromArgb((int)Math.Round(c.A * Math.Clamp(opacity, 0, 1)), c.R, c.G, c.B);

    private static void Draw(XGraphics gfx, Overlay o, List<MemoryStream> keep)
    {
        var area = Pt(o.Area);
        var state = gfx.Save();
        if (o.Angle != 0)
        {
            var c = new XPoint(area.X + area.Width / 2, area.Y + area.Height / 2);
            gfx.RotateAtTransform(o.Angle, c);
        }
        switch (o.Kind)
        {
            case OverlayKind.Text:
            {
                var font = new XFont(o.Font, o.FontSize, o.Bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);
                var brush = new XSolidBrush(X(o.Color, o.Opacity));
                double lh = font.GetHeight();
                var format = o.Align switch { TextAlignment.Center => XStringFormats.TopCenter, TextAlignment.Right => XStringFormats.TopRight, _ => XStringFormats.TopLeft };
                double y = area.Y;
                foreach (var line in o.Text.Replace("\r\n", "\n").Split('\n'))
                {
                    gfx.DrawString(line, font, brush, new XRect(area.X, y, Math.Max(1, area.Width), lh), format);
                    y += lh;
                }
                break;
            }
            case OverlayKind.InvisibleText:
            {
                if (o.Text.Trim().Length == 0 || area.Width <= 0 || area.Height <= 0) break;
                var font = new XFont("Arial", Math.Max(1, area.Height * 0.86));
                var size = gfx.MeasureString(o.Text, font);
                gfx.TranslateTransform(area.X, area.Y);
                if (size.Width > 0) gfx.ScaleTransform(area.Width / size.Width, 1);
                gfx.DrawString(o.Text, font, new XSolidBrush(XColor.FromArgb(0, 0, 0, 0)), new XRect(0, 0, Math.Max(1, size.Width), area.Height), XStringFormats.TopLeft);
                break;
            }
            case OverlayKind.Image when o.Image != null:
            {
                var ms = new MemoryStream(o.Image);
                keep.Add(ms);
                gfx.DrawImage(XImage.FromStream(ms), area.X, area.Y, area.Width, area.Height);
                break;
            }
            case OverlayKind.Ink:
            {
                var pen = new XPen(X(o.Color, o.Opacity), o.StrokeWidth) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round };
                foreach (var stroke in o.Strokes)
                {
                    var pts = stroke.Select(p => new XPoint(Pt(p.X), Pt(p.Y))).ToArray();
                    if (pts.Length == 1) gfx.DrawEllipse(new XSolidBrush(X(o.Color, o.Opacity)), pts[0].X - o.StrokeWidth / 2, pts[0].Y - o.StrokeWidth / 2, o.StrokeWidth, o.StrokeWidth);
                    else if (pts.Length > 1) gfx.DrawLines(pen, pts);
                }
                break;
            }
            case OverlayKind.Box:
            {
                if (o.Filled) gfx.DrawRectangle(new XSolidBrush(X(o.Color, o.Opacity)), area.X, area.Y, area.Width, area.Height);
                else gfx.DrawRectangle(new XPen(X(o.Color, o.Opacity), o.StrokeWidth), area.X, area.Y, area.Width, area.Height);
                break;
            }
        }
        gfx.Restore(state);
    }

    // ===== Comments (annotations) =====

    private static string PdfDate(DateTime d)
    {
        var off = TimeZoneInfo.Local.GetUtcOffset(d);
        return "D:" + d.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            + (off < TimeSpan.Zero ? "-" : "+") + off.ToString("hh", CultureInfo.InvariantCulture) + "'" + off.ToString("mm", CultureInfo.InvariantCulture) + "'";
    }

    private static DateTime? ParsePdfDate(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s.StartsWith("D:", StringComparison.Ordinal)) s = s[2..];
        if (s.Length < 8) return null;
        string digits = new(s.TakeWhile(char.IsDigit).ToArray());
        string[] formats = ["yyyyMMddHHmmss", "yyyyMMddHHmm", "yyyyMMddHH", "yyyyMMdd"];
        foreach (var f in formats)
            if (digits.Length >= f.Length && DateTime.TryParseExact(digits[..f.Length], f, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return d;
        return null;
    }

    private static PdfArray Floats(PdfDoc doc, IEnumerable<double> values)
    {
        var a = new PdfArray(doc);
        foreach (var v in values) a.Elements.Add(new PdfReal(Math.Round(v, 3)));
        return a;
    }

    private static PdfArray ColorArray(PdfDoc doc, Color c) => Floats(doc, [c.R / 255.0, c.G / 255.0, c.B / 255.0]);

    private static PdfArray AnnotsOf(PdfDoc doc, PdfPageModel page)
    {
        var annots = page.Elements.GetArray("/Annots");
        if (annots == null)
        {
            annots = new PdfArray(doc);
            page.Elements["/Annots"] = annots;
        }
        return annots;
    }

    public static byte[] AddAnnotations(byte[] bytes, IEnumerable<NewAnnotation> items)
    {
        var doc = Open(bytes);
        foreach (var a in items)
        {
            var page = doc.Pages[a.Page];
            var g = GeomOf(page);
            var d = new PdfDictionary(doc);
            d.Elements.SetName("/Type", "/Annot");
            var corners = new List<XPoint>();
            switch (a.Kind)
            {
                case MarkupKind.Highlight:
                case MarkupKind.Underline:
                case MarkupKind.StrikeOut:
                {
                    d.Elements.SetName("/Subtype", a.Kind switch { MarkupKind.Highlight => "/Highlight", MarkupKind.Underline => "/Underline", _ => "/StrikeOut" });
                    var quads = new List<double>();
                    foreach (var r0 in a.Rects)
                    {
                        var r = Pt(r0);
                        var ul = ToPdf(g, r.Left, r.Top); var ur = ToPdf(g, r.Right, r.Top);
                        var ll = ToPdf(g, r.Left, r.Bottom); var lr = ToPdf(g, r.Right, r.Bottom);
                        quads.AddRange([ul.X, ul.Y, ur.X, ur.Y, ll.X, ll.Y, lr.X, lr.Y]);
                        corners.AddRange([ul, ur, ll, lr]);
                    }
                    d.Elements["/QuadPoints"] = Floats(doc, quads);
                    break;
                }
                case MarkupKind.Note:
                {
                    d.Elements.SetName("/Subtype", "/Text");
                    d.Elements.SetName("/Name", "/Comment");
                    var r = Pt(a.Rects[0]);
                    corners.Add(ToPdf(g, r.Left, r.Top));
                    corners.Add(ToPdf(g, r.Left + 20, r.Top + 20));
                    break;
                }
                case MarkupKind.Ink:
                {
                    d.Elements.SetName("/Subtype", "/Ink");
                    var list = new PdfArray(doc);
                    foreach (var stroke in a.Strokes)
                    {
                        var pts = stroke.Select(p => ToPdf(g, Pt(p.X), Pt(p.Y))).ToList();
                        if (pts.Count == 1) pts.Add(new XPoint(pts[0].X + 0.5, pts[0].Y));
                        list.Elements.Add(Floats(doc, pts.SelectMany(p => new[] { p.X, p.Y })));
                        corners.AddRange(pts);
                    }
                    d.Elements["/InkList"] = list;
                    var bs = new PdfDictionary(doc);
                    bs.Elements.SetInteger("/W", (int)Math.Max(1, Math.Round(a.Width)));
                    d.Elements["/BS"] = bs;
                    break;
                }
                case MarkupKind.Square:
                {
                    d.Elements.SetName("/Subtype", "/Square");
                    var r = Pt(a.Rects[0]);
                    corners.Add(ToPdf(g, r.Left, r.Top));
                    corners.Add(ToPdf(g, r.Right, r.Bottom));
                    var bs = new PdfDictionary(doc);
                    bs.Elements.SetInteger("/W", (int)Math.Max(1, Math.Round(a.Width)));
                    d.Elements["/BS"] = bs;
                    break;
                }
            }
            if (corners.Count == 0) continue;
            double pad = a.Kind is MarkupKind.Ink or MarkupKind.Square ? a.Width + 1 : 0;
            double x1 = corners.Min(p => p.X) - pad, y1 = corners.Min(p => p.Y) - pad, x2 = corners.Max(p => p.X) + pad, y2 = corners.Max(p => p.Y) + pad;
            d.Elements["/Rect"] = Floats(doc, [x1, y1, x2, y2]);
            d.Elements["/C"] = ColorArray(doc, a.Color);
            d.Elements.SetString("/T", a.Author);
            d.Elements.SetString("/Contents", a.Text);
            d.Elements.SetString("/M", PdfDate(DateTime.Now));
            d.Elements.SetString("/CreationDate", PdfDate(DateTime.Now));
            d.Elements.SetInteger("/F", 4);
            d.Elements["/P"] = page.Reference;
            doc.Internals.AddObject(d);
            AnnotsOf(doc, page).Elements.Add(d.Reference);
        }
        return Save(doc);
    }

    private static PdfDictionary? Resolve(PdfItem? item) => item switch
    {
        PdfReference r => r.Value as PdfDictionary,
        PdfDictionary d => d,
        _ => null,
    };

    private static readonly HashSet<string> SkippedSubtypes = ["/Link", "/Widget", "/Popup"];

    public static List<PdfAnnotationInfo> ReadAnnotations(byte[] bytes)
    {
        var list = new List<PdfAnnotationInfo>();
        var doc = Open(bytes, PdfDocumentOpenMode.Import);
        for (int p = 0; p < doc.PageCount; p++)
        {
            var page = doc.Pages[p];
            var annots = page.Elements.GetArray("/Annots");
            if (annots == null) continue;
            var g = GeomOf(page);
            for (int i = 0; i < annots.Elements.Count; i++)
            {
                var d = Resolve(annots.Elements[i]);
                if (d == null) continue;
                string subtype = d.Elements.GetName("/Subtype");
                if (SkippedSubtypes.Contains(subtype)) continue;
                var rect = d.Elements.GetArray("/Rect");
                Rect area = Rect.Empty;
                if (rect != null && rect.Elements.Count >= 4)
                {
                    var a = ToShown(g, rect.Elements.GetReal(0), rect.Elements.GetReal(1));
                    var b = ToShown(g, rect.Elements.GetReal(2), rect.Elements.GetReal(3));
                    area = new Rect(new Point(a.X * PdfFile.UnitsPerPoint, a.Y * PdfFile.UnitsPerPoint), new Point(b.X * PdfFile.UnitsPerPoint, b.Y * PdfFile.UnitsPerPoint));
                }
                list.Add(new PdfAnnotationInfo(p, i, subtype.TrimStart('/'), d.Elements.GetString("/T"), d.Elements.GetString("/Contents"), ParsePdfDate(d.Elements.GetString("/M")), area));
            }
        }
        return list;
    }

    public static byte[] RemoveAnnotation(byte[] bytes, int page, int index)
    {
        var doc = Open(bytes);
        var annots = doc.Pages[page].Elements.GetArray("/Annots") ?? throw new InvalidOperationException("That comment is no longer there.");
        annots.Elements.RemoveAt(index);
        return Save(doc);
    }

    public static byte[] SetAnnotationText(byte[] bytes, int page, int index, string text)
    {
        var doc = Open(bytes);
        var annots = doc.Pages[page].Elements.GetArray("/Annots") ?? throw new InvalidOperationException("That comment is no longer there.");
        var d = Resolve(annots.Elements[index]) ?? throw new InvalidOperationException("That comment is no longer there.");
        d.Elements.SetString("/Contents", text);
        d.Elements.SetString("/M", PdfDate(DateTime.Now));
        return Save(doc);
    }

    // ===== Document information =====

    public static PdfInfo ReadInfo(byte[] bytes)
    {
        var doc = Open(bytes, PdfDocumentOpenMode.Import);
        var i = doc.Info;
        DateTime? Date(string key) => ParsePdfDate(i.Elements.GetString(key));
        int v = doc.Version;
        return new PdfInfo(i.Title ?? "", i.Author ?? "", i.Subject ?? "", i.Keywords ?? "", i.Creator ?? "", i.Producer ?? "",
            Date("/CreationDate"), Date("/ModDate"), v >= 10 ? $"{v / 10}.{v % 10}" : "1.4");
    }

    public static byte[] SetInfo(byte[] bytes, string title, string author, string subject, string keywords)
    {
        var doc = Open(bytes);
        doc.Info.Title = title;
        doc.Info.Author = author;
        doc.Info.Subject = subject;
        doc.Info.Keywords = keywords;
        return Save(doc);
    }

    /// <summary>The bookmarks: title, 0-based page and depth.</summary>
    public static List<(string Title, int Page, int Level)> ReadOutline(byte[] bytes)
    {
        var result = new List<(string, int, int)>();
        var doc = Open(bytes, PdfDocumentOpenMode.Import);
        // Bookmarks point at pages by reference; PDFsharp keeps one reference object per PDF object.
        var pageRefs = new Dictionary<PdfReference, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < doc.PageCount; i++) if (doc.Pages[i].Reference is { } r) pageRefs[r] = i;
        var root = doc.Internals.Catalog.Elements.GetDictionary("/Outlines");
        if (root == null) return result;
        void Walk(PdfDictionary? item, int level)
        {
            int guard = 0;
            while (item != null && guard++ < 5000 && result.Count < 5000)
            {
                string title = item.Elements.GetString("/Title");
                int page = -1;
                var dest = item.Elements["/Dest"];
                if (dest == null && item.Elements.GetDictionary("/A") is { } action) dest = action.Elements["/D"];
                if (dest is PdfReference dr) dest = dr.Value;
                if (dest is PdfArray arr && arr.Elements.Count > 0 && arr.Elements[0] is PdfReference pr)
                {
                    if (pageRefs.TryGetValue(pr, out int idx)) page = idx;
                    else for (int k = 0; k < doc.PageCount; k++) if (ReferenceEquals(pr.Value, doc.Pages[k])) { page = k; break; }
                }
                if (title.Length > 0) result.Add((title, page, level));
                Walk(item.Elements.GetDictionary("/First"), level + 1);
                item = item.Elements.GetDictionary("/Next");
            }
        }
        Walk(root.Elements.GetDictionary("/First"), 0);
        return result;
    }

    // ===== Protecting =====

    public static byte[] Protect(byte[] bytes, string userPassword, string? ownerPassword, PdfPermissions permissions)
    {
        var doc = Open(bytes);
        var s = doc.SecuritySettings;
        s.UserPassword = userPassword;
        s.OwnerPassword = string.IsNullOrEmpty(ownerPassword) ? userPassword + "\u0001owner" : ownerPassword;
        s.PermitPrint = permissions.Print;
        s.PermitFullQualityPrint = permissions.Print;
        s.PermitExtractContent = permissions.Copy;
        s.PermitModifyDocument = permissions.Edit;
        s.PermitAssembleDocument = permissions.Edit;
        s.PermitAnnotations = permissions.Comment;
        s.PermitFormsFill = permissions.Comment || permissions.Edit;
        return Save(doc);
    }

    /// <summary>Removes the document information (title, author…) and optionally every comment.</summary>
    public static byte[] RemoveHiddenInfo(byte[] bytes, bool removeInfo, bool removeComments)
    {
        var doc = Open(bytes);
        if (removeInfo)
        {
            foreach (var key in doc.Info.Elements.Keys.ToList()) doc.Info.Elements.Remove(key);
            doc.Internals.Catalog.Elements.Remove("/Metadata");
        }
        if (removeComments)
        {
            foreach (var page in doc.Pages)
            {
                var annots = page.Elements.GetArray("/Annots");
                if (annots == null) continue;
                for (int i = annots.Elements.Count - 1; i >= 0; i--)
                {
                    var d = Resolve(annots.Elements[i]);
                    string subtype = d?.Elements.GetName("/Subtype") ?? "";
                    if (subtype is not "/Link" and not "/Widget") annots.Elements.RemoveAt(i);
                }
            }
        }
        return Save(doc);
    }

    // ===== Size =====

    /// <summary>Rewrites the PDF with the strongest lossless compression.</summary>
    public static byte[] Compress(byte[] bytes)
    {
        var doc = Open(bytes);
        doc.Options.NoCompression = false;
        doc.Options.CompressContentStreams = true;
        doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        doc.Options.UseFlateDecoderForJpegImages = PdfUseFlateDecoderForJpegImages.Automatic;
        doc.Options.EnableCcittCompressionForBilevelImages = true;
        var result = Save(doc);
        return result.Length < bytes.Length ? result : bytes;
    }

    /// <summary>
    /// Turns pages into pictures: for the smallest file size, and for redaction (black boxes are painted into the
    /// picture, so what was under them is gone for good). <paramref name="pages"/> null means every page.
    /// </summary>
    public static byte[] Rasterize(byte[] bytes, ISet<int>? pages, double dpi, int jpegQuality, IReadOnlyDictionary<int, List<Rect>>? blackBoxes = null)
    {
        using var file = PdfFile.Load(bytes);
        var src = Open(bytes, PdfDocumentOpenMode.Import);
        var dst = new PdfDoc();
        dst.Info.Title = src.Info.Title;
        dst.Info.Author = src.Info.Author;
        var keep = new List<MemoryStream>();
        double scale = dpi / 72.0;
        for (int i = 0; i < src.PageCount; i++)
        {
            bool redact = blackBoxes != null && blackBoxes.TryGetValue(i, out var boxes) && boxes.Count > 0;
            if (pages != null && !pages.Contains(i) && !redact)
            {
                dst.AddPage(src.Pages[i]);
                continue;
            }
            var (pixels, w, h) = file.RenderPixels(i, scale);
            if (redact)
            {
                foreach (var r in blackBoxes![i])
                {
                    int x0 = (int)Math.Floor(Pt(r.X) * scale), y0 = (int)Math.Floor(Pt(r.Y) * scale);
                    int x1 = (int)Math.Ceiling(Pt(r.Right) * scale), y1 = (int)Math.Ceiling(Pt(r.Bottom) * scale);
                    for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
                        for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
                        {
                            int o = (y * w + x) * 4;
                            pixels[o] = pixels[o + 1] = pixels[o + 2] = 0;
                            pixels[o + 3] = 255;
                        }
                }
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            BitmapEncoder enc = redact && jpegQuality >= 100 ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 10, 100) };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            var ms = new MemoryStream();
            enc.Save(ms);
            ms.Position = 0;
            keep.Add(ms);
            var size = file.PageSizes[i];
            double pw = Pt(size.Width), ph = Pt(size.Height);
            var page = dst.AddPage();
            page.Width = XUnit.FromPoint(pw);
            page.Height = XUnit.FromPoint(ph);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(XImage.FromStream(ms), 0, 0, pw, ph);
        }
        var result = Save(dst);
        foreach (var ms in keep) ms.Dispose();
        return result;
    }
}
