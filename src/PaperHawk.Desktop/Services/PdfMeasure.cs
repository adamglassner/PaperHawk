using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfDoc = PdfSharp.Pdf.PdfDocument;

namespace PaperHawk.Services;

public enum MeasureKind { Distance, Perimeter, Area }

/// <summary>How page distances map to real ones: <see cref="Value"/> <see cref="Unit"/> for every inch on the page
/// (a 1:48 architectural drawing is 4 ft per inch).</summary>
public sealed record MeasureScale(double Value = 1, string Unit = "in")
{
    public static readonly string[] Units = ["in", "ft", "yd", "mi", "mm", "cm", "m", "km", "pt"];

    /// <summary>Real length of a distance given in page units.</summary>
    public double Length(double pageUnits) => pageUnits / 96.0 * Value;
    public double Area(double squarePageUnits) => squarePageUnits / (96.0 * 96.0) * Value * Value;

    public string FormatLength(double pageUnits) => $"{Number(Length(pageUnits))} {Unit}";
    public string FormatArea(double squarePageUnits) => $"{Number(Area(squarePageUnits))} sq {Unit}";
    public string Label => Value == 1 && Unit == "in" ? "Actual size (1 in = 1 in)" : $"1 in = {Number(Value)} {Unit}";

    private static string Number(double v) => v >= 100 ? v.ToString("#,0.#", CultureInfo.CurrentCulture) : v.ToString("0.##", CultureInfo.CurrentCulture);

    /// <summary>Length of a path through the points, and the area of the polygon they make (page units).</summary>
    public static (double Length, double Area) Measure(IReadOnlyList<Point> pts, bool closed)
    {
        double len = 0;
        for (int i = 1; i < pts.Count; i++) len += (pts[i] - pts[i - 1]).Length;
        if (closed && pts.Count > 2) len += (pts[0] - pts[^1]).Length;
        double area = 0;
        if (pts.Count > 2)
        {
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                area += a.X * b.Y - b.X * a.Y;
            }
            area = Math.Abs(area) / 2;
        }
        return (len, area);
    }

    public string Describe(MeasureKind kind, IReadOnlyList<Point> pts)
    {
        var (len, area) = Measure(pts, kind == MeasureKind.Area);
        return kind switch
        {
            MeasureKind.Distance => FormatLength(len),
            MeasureKind.Perimeter => "Perimeter " + FormatLength(len),
            _ => "Area " + FormatArea(area),
        };
    }
}

/// <summary>A measurement to save on a page. <see cref="Points"/> are in page units as shown.</summary>
public sealed class Measurement
{
    public required int Page { get; init; }
    public required MeasureKind Kind { get; init; }
    public required Point[] Points { get; init; }
    public required string Label { get; init; }
    public Color Color { get; init; } = Color.FromRgb(0x1E, 0x6F, 0xD9);
    public string Author { get; init; } = "";
}

public static partial class PdfOps
{
    /// <summary>Saves measurements as line, polyline and polygon comments with the measurement as their text, drawn the
    /// same way in every PDF app.</summary>
    public static byte[] AddMeasurements(byte[] bytes, IEnumerable<Measurement> items)
    {
        var doc = Open(bytes);
        PdfDictionary? font = null;
        foreach (var m in items)
        {
            if (m.Points.Length < 2) continue;
            var page = doc.Pages[m.Page];
            var g = GeomOf(page);
            var pts = m.Points.Select(p => ToPdf(g, Pt(p.X), Pt(p.Y))).ToList();
            var d = new PdfDictionary(doc);
            d.Elements.SetName("/Type", "/Annot");
            var coords = Floats(doc, pts.SelectMany(p => new[] { p.X, p.Y }));
            switch (m.Kind)
            {
                case MeasureKind.Distance:
                    d.Elements.SetName("/Subtype", "/Line");
                    d.Elements["/L"] = Floats(doc, [pts[0].X, pts[0].Y, pts[^1].X, pts[^1].Y]);
                    d.Elements.SetName("/IT", "/LineDimension");
                    var le = new PdfArray(doc);
                    le.Elements.Add(new PdfName("/OpenArrow"));
                    le.Elements.Add(new PdfName("/OpenArrow"));
                    d.Elements["/LE"] = le;
                    break;
                case MeasureKind.Perimeter:
                    d.Elements.SetName("/Subtype", "/PolyLine");
                    d.Elements["/Vertices"] = coords;
                    d.Elements.SetName("/IT", "/PolyLineDimension");
                    break;
                default:
                    d.Elements.SetName("/Subtype", "/Polygon");
                    d.Elements["/Vertices"] = coords;
                    d.Elements.SetName("/IT", "/PolygonDimension");
                    break;
            }
            // Bounds: the shape plus room for the label.
            double fs = 9;
            var labelAt = m.Kind == MeasureKind.Area ? new XPointLike(pts.Average(p => p.X), pts.Average(p => p.Y))
                : m.Kind == MeasureKind.Distance ? new XPointLike((pts[0].X + pts[^1].X) / 2, (pts[0].Y + pts[^1].Y) / 2)
                : new XPointLike(pts[pts.Count / 2].X, pts[pts.Count / 2].Y);
            double labelW = PdfFile.Measure(m.Label, "Arial", fs, false, false) + 6, labelH = fs + 5;
            double x1 = pts.Min(p => p.X), y1 = pts.Min(p => p.Y), x2 = pts.Max(p => p.X), y2 = pts.Max(p => p.Y);
            double reach = Math.Max(labelW, labelH) / 2 + 12;
            x1 = Math.Min(x1, labelAt.X - reach) - 4; y1 = Math.Min(y1, labelAt.Y - reach) - 4;
            x2 = Math.Max(x2, labelAt.X + reach) + 4; y2 = Math.Max(y2, labelAt.Y + reach) + 4;
            d.Elements["/Rect"] = Floats(doc, [x1, y1, x2, y2]);
            d.Elements["/C"] = ColorArray(doc, m.Color);
            if (m.Kind == MeasureKind.Area) d.Elements["/IC"] = ColorArray(doc, Color.FromRgb((byte)(255 - (255 - m.Color.R) / 6), (byte)(255 - (255 - m.Color.G) / 6), (byte)(255 - (255 - m.Color.B) / 6)));
            var bs = new PdfDictionary(doc);
            bs.Elements.SetReal("/W", 1.5);
            d.Elements["/BS"] = bs;
            d.Elements["/T"] = Str(m.Author);
            d.Elements["/Contents"] = Str(m.Label);
            d.Elements.SetString("/M", PdfDate(DateTime.Now));
            d.Elements.SetString("/CreationDate", PdfDate(DateTime.Now));
            d.Elements.SetInteger("/F", 4);
            d.Elements["/P"] = page.Reference;

            // Appearance in page space (its box is the annotation's rectangle).
            font ??= StandardFontDict(doc, "Helvetica", winAnsi: true);
            var sb = new StringBuilder("q\n");
            string rgb = $"{N(m.Color.R / 255.0)} {N(m.Color.G / 255.0)} {N(m.Color.B / 255.0)}";
            sb.Append(rgb).Append(" RG 1.5 w 1 J 1 j\n");
            if (m.Kind == MeasureKind.Area)
            {
                sb.Append($"{rgb} rg /GS1 gs\n");
                sb.Append($"{N(pts[0].X)} {N(pts[0].Y)} m ");
                foreach (var p in pts.Skip(1)) sb.Append($"{N(p.X)} {N(p.Y)} l ");
                sb.Append("h B\n");
            }
            else
            {
                sb.Append($"{N(pts[0].X)} {N(pts[0].Y)} m ");
                foreach (var p in pts.Skip(1)) sb.Append($"{N(p.X)} {N(p.Y)} l ");
                sb.Append("S\n");
                if (m.Kind == MeasureKind.Distance)
                {
                    // Ticks at both ends.
                    var a = pts[0]; var b = pts[^1];
                    double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Max(0.001, Math.Sqrt(dx * dx + dy * dy));
                    double nx = -dy / len * 5, ny = dx / len * 5;
                    sb.Append($"{N(a.X - nx)} {N(a.Y - ny)} m {N(a.X + nx)} {N(a.Y + ny)} l S\n");
                    sb.Append($"{N(b.X - nx)} {N(b.Y - ny)} m {N(b.X + nx)} {N(b.Y + ny)} l S\n");
                }
            }
            // The label: a white tag that reads upright on rotated pages.
            double angle = g.Rotate * Math.PI / 180;
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            sb.Append($"q {N(cos)} {N(sin)} {N(-sin)} {N(cos)} {N(labelAt.X)} {N(labelAt.Y)} cm\n");
            sb.Append($"1 1 1 rg {rgb} RG 0.75 w {N(-labelW / 2)} {N(-labelH / 2)} {N(labelW)} {N(labelH)} re B\n");
            sb.Append($"BT {rgb} rg /Helv {N(fs)} Tf {N(-labelW / 2 + 3)} {N(-fs * 0.36)} Td {PdfLiteral(m.Label)} Tj ET Q\n");
            sb.Append("Q\n");
            var x = new PdfDictionary(doc);
            x.Elements.SetName("/Type", "/XObject");
            x.Elements.SetName("/Subtype", "/Form");
            x.Elements["/BBox"] = Floats(doc, [x1, y1, x2, y2]);
            var res = new PdfDictionary(doc);
            var fonts = new PdfDictionary(doc);
            fonts.Elements["/Helv"] = font.Reference;
            res.Elements["/Font"] = fonts;
            var gsd = new PdfDictionary(doc);
            var gs1 = new PdfDictionary(doc);
            gs1.Elements.SetReal("/ca", 0.25);
            gsd.Elements["/GS1"] = gs1;
            res.Elements["/ExtGState"] = gsd;
            x.Elements["/Resources"] = res;
            x.CreateStream(Encoding.Latin1.GetBytes(sb.ToString()));
            doc.Internals.AddObject(x);
            var ap = new PdfDictionary(doc);
            ap.Elements["/N"] = x.Reference;
            d.Elements["/AP"] = ap;
            doc.Internals.AddObject(d);
            AnnotsOf(doc, page).Elements.Add(d.Reference);
        }
        return Save(doc);
    }

    private readonly record struct XPointLike(double X, double Y);
}
