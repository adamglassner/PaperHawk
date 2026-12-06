using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfDoc = PdfSharp.Pdf.PdfDocument;

namespace PaperHawk.Services;

public enum FieldKind { Text, CheckBox, Radio, ComboBox, ListBox, Signature, Button }

/// <summary>One form field widget on a page. Radio buttons in a group share a <see cref="Name"/> and differ by
/// <see cref="OnValue"/>. <see cref="Area"/> is in page units as shown.</summary>
public sealed record FormField(string Name, FieldKind Kind, int Page, Rect Area, string Value, IReadOnlyList<string> Options,
    string OnValue, bool ReadOnly, bool Required, bool Multiline, string Tooltip, double FontSize,
    bool Signed, string SignedBy, string Signer, string SignerEmail)
{
    public bool IsChecked => Kind is FieldKind.CheckBox or FieldKind.Radio && Value.Length > 0 && Value != "Off" && Value == OnValue;
    public string Label => Tooltip.Length > 0 ? Tooltip : Name;
    /// <summary>True for a signature field that isn't signed yet.</summary>
    public bool NeedsSigning => Kind == FieldKind.Signature && !Signed;
}

/// <summary>A field to add with Prepare a form or Request signatures. <see cref="Area"/> is in page units as shown.</summary>
public sealed class NewField
{
    public required FieldKind Kind { get; init; }
    public required string Name { get; init; }
    public required int Page { get; init; }
    public required Rect Area { get; init; }
    public string[] Options { get; init; } = [];
    public string Tooltip { get; init; } = "";
    public bool Required { get; init; }
    public bool Multiline { get; init; }
    /// <summary>Points; 0 means "fit the box".</summary>
    public double FontSize { get; init; }
    public string Value { get; init; } = "";
    /// <summary>Check boxes and radio buttons: the value when selected.</summary>
    public string ExportValue { get; init; } = "Yes";
    /// <summary>Request signatures: who should fill in or sign this field.</summary>
    public string Signer { get; init; } = "";
    public string SignerEmail { get; init; } = "";
}

/// <summary>Interactive form fields (AcroForm): reading, adding, filling in and removing them. PaperHawk writes its own
/// appearance for every field it changes, so the result looks the same in every PDF app.</summary>
public static partial class PdfOps
{
    private const int FfReadOnly = 1, FfRequired = 2, FfMultiline = 1 << 12, FfNoToggleOff = 1 << 14, FfRadio = 1 << 15, FfPush = 1 << 16, FfCombo = 1 << 17;

    /// <summary>A string or name entry, or "" (never throws on odd files).</summary>
    internal static string GS(PdfDictionary? d, string key) => d != null && d.Elements.TryGetString(key, out var v) ? v : "";

    private sealed record Inherited(string FT, int Ff, PdfItem? V, string DA, PdfArray? Opt);

    /// <summary>Calls <paramref name="visit"/> for every terminal field with its full name, its own dictionary, its
    /// widgets and the attributes it inherits.</summary>
    private static void WalkFields(PdfDoc doc, Action<string, PdfDictionary, List<PdfDictionary>, Inherited> visit)
    {
        var acro = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm");
        var fields = acro?.Elements.GetArray("/Fields");
        if (fields == null) return;
        var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        string da = GS(acro, "/DA");
        foreach (var item in fields.Elements) Walk(item, "", new Inherited("", 0, null, da, null), 0);

        void Walk(PdfItem item, string parent, Inherited inh, int depth)
        {
            var d = Resolve(item);
            if (d == null || depth > 20 || !seen.Add(d)) return;
            string t = GS(d, "/T");
            string name = t.Length == 0 ? parent : parent.Length > 0 ? parent + "." + t : t;
            var here = new Inherited(
                d.Elements.ContainsKey("/FT") ? GS(d, "/FT") : inh.FT,
                d.Elements.ContainsKey("/Ff") ? d.Elements.GetInteger("/Ff") : inh.Ff,
                d.Elements.ContainsKey("/V") ? d.Elements["/V"] : inh.V,
                d.Elements.ContainsKey("/DA") ? GS(d, "/DA") : inh.DA,
                d.Elements.GetArray("/Opt") ?? inh.Opt);
            var kids = d.Elements.GetArray("/Kids");
            var kidDicts = kids?.Elements.Select(Resolve).Where(k => k != null).Cast<PdfDictionary>().ToList() ?? [];
            if (kidDicts.Any(k => k.Elements.ContainsKey("/T") || k.Elements.ContainsKey("/Kids")))
            {
                foreach (var k in kids!.Elements) Walk(k, name, here, depth + 1);
                return;
            }
            var widgets = kidDicts.Count > 0 ? kidDicts : [d];
            visit(name, d, widgets, here);
        }
    }

    /// <summary>Widget dictionary → (page, index in the page's annotations).</summary>
    private static Dictionary<PdfDictionary, (int Page, int Index)> WidgetPages(PdfDoc doc)
    {
        var map = new Dictionary<PdfDictionary, (int, int)>(ReferenceEqualityComparer.Instance);
        for (int p = 0; p < doc.PageCount; p++)
        {
            var annots = doc.Pages[p].Elements.GetArray("/Annots");
            if (annots == null) continue;
            for (int i = 0; i < annots.Elements.Count; i++)
                if (Resolve(annots.Elements[i]) is { } a && GS(a, "/Subtype") == "/Widget") map[a] = (p, i);
        }
        return map;
    }

    private static FieldKind KindOf(string ft, int ff) => ft switch
    {
        "/Tx" => FieldKind.Text,
        "/Ch" => (ff & FfCombo) != 0 ? FieldKind.ComboBox : FieldKind.ListBox,
        "/Sig" => FieldKind.Signature,
        "/Btn" => (ff & FfPush) != 0 ? FieldKind.Button : (ff & FfRadio) != 0 ? FieldKind.Radio : FieldKind.CheckBox,
        _ => FieldKind.Text,
    };

    private static string ValueText(PdfItem? v) => v switch
    {
        PdfString s => s.Value,
        PdfName n => n.Value.TrimStart('/'),
        PdfStringObject so => so.Value,
        PdfNameObject no => no.Value.TrimStart('/'),
        PdfArray a => string.Join(", ", a.Elements.Select(ValueText)),
        PdfReference r => ValueText(r.Value),
        _ => "",
    };

    private static string OnValueOf(PdfDictionary widget)
    {
        var n = widget.Elements.GetDictionary("/AP")?.Elements.GetDictionary("/N");
        var on = n?.Elements.Keys.FirstOrDefault(k => k != "/Off");
        return on?.TrimStart('/') ?? "Yes";
    }

    private static double FontSizeOf(string da)
    {
        var m = Regex.Match(da ?? "", @"([\d.]+)\s+Tf");
        return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;
    }

    private static Rect WidgetArea(PdfDictionary widget, Geom g)
    {
        var rect = widget.Elements.GetArray("/Rect");
        if (rect == null || rect.Elements.Count < 4) return Rect.Empty;
        var a = ToShown(g, rect.Elements.GetReal(0), rect.Elements.GetReal(1));
        var b = ToShown(g, rect.Elements.GetReal(2), rect.Elements.GetReal(3));
        return new Rect(new Point(a.X * PdfFile.UnitsPerPoint, a.Y * PdfFile.UnitsPerPoint), new Point(b.X * PdfFile.UnitsPerPoint, b.Y * PdfFile.UnitsPerPoint));
    }

    /// <summary>A shown area (page units) as a PDF rectangle [x1 y1 x2 y2] on a page.</summary>
    internal static double[] ShownToPdfRect(PdfSharp.Pdf.PdfPage page, Rect area)
    {
        var g = GeomOf(page);
        var r = Pt(area);
        var a = ToPdf(g, r.Left, r.Top);
        var b = ToPdf(g, r.Right, r.Bottom);
        return [Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)];
    }

    internal static Rect WidgetAreaShown(PdfSharp.Pdf.PdfPage page, PdfDictionary widget) => WidgetArea(widget, GeomOf(page));

    internal static DateTime? ParseDate(string s) => ParsePdfDate(s);

    /// <summary>Every field widget in the PDF.</summary>
    public static List<FormField> ReadFields(byte[] bytes)
    {
        var list = new List<FormField>();
        var doc = Open(bytes, PdfDocumentOpenMode.Import);
        var pages = WidgetPages(doc);
        WalkFields(doc, (name, field, widgets, inh) =>
        {
            var kind = KindOf(inh.FT, inh.Ff);
            string value = ValueText(inh.V);
            var options = inh.Opt?.Elements.Select(o => o is PdfArray pair && pair.Elements.Count > 0 ? ValueText(pair.Elements[0]) : ValueText(o)).ToList() ?? [];
            bool signed = kind == FieldKind.Signature && (field.Elements.ContainsKey("/V") || GS(field, "/PH_SignedBy").Length > 0);
            string signedBy = GS(field, "/PH_SignedBy");
            if (kind == FieldKind.Signature && signedBy.Length == 0 && Resolve(field.Elements["/V"]) is { } sig) signedBy = GS(sig, "/Name");
            foreach (var w in widgets)
            {
                int page = -1;
                // Only widgets that are on a page count (flattened or orphaned fields are left out).
                if (pages.TryGetValue(w, out var where)) page = where.Page;
                if (page < 0) continue;
                var area = WidgetArea(w, GeomOf(doc.Pages[page]));
                string v = value;
                if (kind is FieldKind.CheckBox or FieldKind.Radio)
                {
                    string state = GS(w, "/AS").TrimStart('/');
                    v = state.Length > 0 ? state : value;
                }
                list.Add(new FormField(name, kind, page, area, v, options, OnValueOf(w), (inh.Ff & FfReadOnly) != 0, (inh.Ff & FfRequired) != 0,
                    (inh.Ff & FfMultiline) != 0, GS(field, "/TU"), FontSizeOf(w.Elements.ContainsKey("/DA") ? GS(w, "/DA") : inh.DA),
                    signed, signedBy, GS(field, "/PH_Signer"), GS(field, "/PH_SignerEmail")));
            }
        });
        return list;
    }

    // ===== Appearances =====

    private static readonly Dictionary<char, byte> WinAnsiExtra = new()
    {
        ['€'] = 0x80, ['‚'] = 0x82, ['ƒ'] = 0x83, ['„'] = 0x84, ['…'] = 0x85, ['†'] = 0x86, ['‡'] = 0x87, ['ˆ'] = 0x88, ['‰'] = 0x89,
        ['Š'] = 0x8A, ['‹'] = 0x8B, ['Œ'] = 0x8C, ['Ž'] = 0x8E, ['‘'] = 0x91, ['’'] = 0x92, ['“'] = 0x93, ['”'] = 0x94, ['•'] = 0x95,
        ['–'] = 0x96, ['—'] = 0x97, ['˜'] = 0x98, ['™'] = 0x99, ['š'] = 0x9A, ['›'] = 0x9B, ['œ'] = 0x9C, ['ž'] = 0x9E, ['Ÿ'] = 0x9F,
    };

    /// <summary>True when every character can be drawn with the standard fonts (WinAnsi).</summary>
    public static bool IsWinAnsi(string s) => s.All(c => c < 0x80 || (c >= 0xA0 && c <= 0xFF) || WinAnsiExtra.ContainsKey(c));

    /// <summary>A PDF string literal in WinAnsi, with ( ) \ escaped.</summary>
    internal static string PdfLiteral(string s)
    {
        var sb = new StringBuilder("(");
        foreach (char c in s)
        {
            byte b = c < 0x80 || (c >= 0xA0 && c <= 0xFF) ? (byte)c : WinAnsiExtra.TryGetValue(c, out var x) ? x : (byte)'?';
            if (b is (byte)'(' or (byte)')' or (byte)'\\') sb.Append('\\').Append((char)b);
            else if (b < 32) sb.Append(' ');
            else if (b > 126) sb.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
            else sb.Append((char)b);
        }
        return sb.Append(')').ToString();
    }

    internal static string N(double v) => Math.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private static PdfString Str(string value) => IsPdfDocText(value) ? new PdfString(value) : new PdfString(value, PdfStringEncoding.Unicode);

    private static bool IsPdfDocText(string s) => s.All(c => c < 0x80 || (c >= 0xA1 && c <= 0xFF && c != 0xAD));

    /// <summary>The form's shared fonts (Helvetica and ZapfDingbats), creating the form if needed.</summary>
    private static (PdfDictionary AcroForm, PdfDictionary Fonts) FormResources(PdfDoc doc)
    {
        var catalog = doc.Internals.Catalog;
        var acro = catalog.Elements.GetDictionary("/AcroForm");
        if (acro == null)
        {
            acro = new PdfDictionary(doc);
            doc.Internals.AddObject(acro);
            catalog.Elements["/AcroForm"] = acro.Reference;
        }
        if (acro.Elements.GetArray("/Fields") == null) acro.Elements["/Fields"] = new PdfArray(doc);
        if (!acro.Elements.ContainsKey("/DA")) acro.Elements.SetString("/DA", "/Helv 0 Tf 0 g");
        var dr = acro.Elements.GetDictionary("/DR");
        if (dr == null) { dr = new PdfDictionary(doc); acro.Elements["/DR"] = dr; }
        var fonts = dr.Elements.GetDictionary("/Font");
        if (fonts == null) { fonts = new PdfDictionary(doc); dr.Elements["/Font"] = fonts; }
        if (!fonts.Elements.ContainsKey("/Helv")) fonts.Elements["/Helv"] = StandardFontDict(doc, "Helvetica", winAnsi: true).Reference;
        if (!fonts.Elements.ContainsKey("/ZaDb")) fonts.Elements["/ZaDb"] = StandardFontDict(doc, "ZapfDingbats", winAnsi: false).Reference;
        return (acro, fonts);
    }

    private static PdfDictionary StandardFontDict(PdfDoc doc, string baseFont, bool winAnsi)
    {
        var f = new PdfDictionary(doc);
        f.Elements.SetName("/Type", "/Font");
        f.Elements.SetName("/Subtype", "/Type1");
        f.Elements.SetName("/BaseFont", "/" + baseFont);
        if (winAnsi) f.Elements.SetName("/Encoding", "/WinAnsiEncoding");
        doc.Internals.AddObject(f);
        return f;
    }

    /// <summary>A form XObject (appearance stream) of size <paramref name="w"/> × <paramref name="h"/> points, drawn
    /// upright on a page rotated by <paramref name="rotate"/>°.</summary>
    internal static PdfDictionary AppearanceStream(PdfDoc doc, double w, double h, string content, PdfDictionary? fonts, int rotate)
    {
        var x = new PdfDictionary(doc);
        x.Elements.SetName("/Type", "/XObject");
        x.Elements.SetName("/Subtype", "/Form");
        x.Elements["/BBox"] = Floats(doc, [0, 0, w, h]);
        double[] m = (rotate % 360) switch { 90 => [0, 1, -1, 0, 0, 0], 180 => [-1, 0, 0, -1, 0, 0], 270 => [0, -1, 1, 0, 0, 0], _ => [1, 0, 0, 1, 0, 0] };
        x.Elements["/Matrix"] = Floats(doc, m);
        var res = new PdfDictionary(doc);
        if (fonts != null)
        {
            var fd = new PdfDictionary(doc);
            foreach (var key in fonts.Elements.Keys) fd.Elements[key] = fonts.Elements[key];
            res.Elements["/Font"] = fd;
        }
        x.Elements["/Resources"] = res;
        x.CreateStream(Encoding.Latin1.GetBytes(content));
        doc.Internals.AddObject(x);
        return x;
    }

    /// <summary>Size of a widget as shown (width, height in points) and its page rotation.</summary>
    private static (double W, double H, int Rotate) WidgetSize(PdfDictionary widget, int rotate)
    {
        var r = widget.Elements.GetArray("/Rect");
        double w = 0, h = 0;
        if (r != null && r.Elements.Count >= 4)
        {
            w = Math.Abs(r.Elements.GetReal(2) - r.Elements.GetReal(0));
            h = Math.Abs(r.Elements.GetReal(3) - r.Elements.GetReal(1));
        }
        return rotate % 180 == 0 ? (w, h, rotate) : (h, w, rotate);
    }

    private static string TextAppearance(string value, double w, double h, double fontSize, bool multiline, int align, bool border)
    {
        var sb = new StringBuilder();
        sb.Append("/Tx BMC\nq\n");
        if (border) sb.Append($"0.55 0.6 0.7 RG 0.75 w 0.375 0.375 {N(w - 0.75)} {N(h - 0.75)} re S\n");
        sb.Append($"1 1 {N(Math.Max(0, w - 2))} {N(Math.Max(0, h - 2))} re W n\n");
        if (value.Length > 0)
        {
            double fs = fontSize > 0 ? fontSize : multiline ? Math.Min(11, Math.Max(6, h * 0.35)) : Math.Clamp((h - 3) * 0.72, 4, 13);
            sb.Append("BT\n0 g\n");
            sb.Append($"/Helv {N(fs)} Tf\n");
            var lines = new List<string>();
            if (multiline)
            {
                foreach (var raw in value.Replace("\r\n", "\n").Split('\n'))
                {
                    string line = "";
                    foreach (var word in raw.Split(' '))
                    {
                        var cand = line.Length == 0 ? word : line + " " + word;
                        if (line.Length > 0 && PdfFile.Measure(cand, "Arial", fs, false, false) > w - 4) { lines.Add(line); line = word; }
                        else line = cand;
                    }
                    lines.Add(line);
                }
            }
            else
            {
                lines.Add(value.Replace("\r", " ").Replace("\n", " "));
                // Shrink single lines that don't fit (auto-size fields).
                if (fontSize <= 0)
                    while (fs > 4 && PdfFile.Measure(lines[0], "Arial", fs, false, false) > w - 4) { fs -= 0.5; sb.Append($"/Helv {N(fs)} Tf\n"); }
            }
            double y = multiline ? h - 2 - fs * 0.95 : (h - fs * 0.72) / 2;
            double lead = fs * 1.16;
            double lastX = 0, lastY = 0;
            bool first = true;
            foreach (var line in lines)
            {
                double lw = PdfFile.Measure(line, "Arial", fs, false, false);
                double x = align switch { 1 => (w - lw) / 2, 2 => w - 2 - lw, _ => 2 };
                if (first) sb.Append($"{N(x)} {N(y)} Td\n");
                else sb.Append($"{N(x - lastX)} {N(y - lastY)} Td\n");
                sb.Append(PdfLiteral(line)).Append(" Tj\n");
                lastX = x; lastY = y; first = false;
                y -= lead;
                if (y < -fs) break;
            }
            sb.Append("ET\n");
        }
        sb.Append("Q\nEMC\n");
        return sb.ToString();
    }

    private static string CheckAppearance(double w, double h, bool on, bool radio, bool border)
    {
        var sb = new StringBuilder("q\n");
        if (border) sb.Append($"0.55 0.6 0.7 RG 0.75 w 0.375 0.375 {N(w - 0.75)} {N(h - 0.75)} re S\n");
        if (on)
        {
            // Drawn with lines rather than a symbol font, so every PDF app shows the same mark.
            double m = Math.Min(w, h);
            if (radio)
            {
                double r = m * 0.28, cx = w / 2, cy = h / 2, k = r * 0.5523;
                sb.Append($"0 g {N(cx + r)} {N(cy)} m {N(cx + r)} {N(cy + k)} {N(cx + k)} {N(cy + r)} {N(cx)} {N(cy + r)} c {N(cx - k)} {N(cy + r)} {N(cx - r)} {N(cy + k)} {N(cx - r)} {N(cy)} c {N(cx - r)} {N(cy - k)} {N(cx - k)} {N(cy - r)} {N(cx)} {N(cy - r)} c {N(cx + k)} {N(cy - r)} {N(cx + r)} {N(cy - k)} {N(cx + r)} {N(cy)} c f\n");
            }
            else
            {
                double x0 = (w - m) / 2, y0 = (h - m) / 2;
                sb.Append($"0 G {N(Math.Max(1, m * 0.12))} w 1 J 1 j {N(x0 + m * 0.2)} {N(y0 + m * 0.52)} m {N(x0 + m * 0.42)} {N(y0 + m * 0.28)} l {N(x0 + m * 0.8)} {N(y0 + m * 0.74)} l S\n");
            }
        }
        sb.Append("Q\n");
        return sb.ToString();
    }

    private static string SignHereAppearance(double w, double h, string signer)
    {
        var sb = new StringBuilder("q\n");
        sb.Append($"0.93 0.95 1 rg 0 0 {N(w)} {N(h)} re f\n");
        sb.Append($"0.36 0.5 0.85 RG 0.8 w [3 2] 0 d 0.4 0.4 {N(w - 0.8)} {N(h - 0.8)} re S\n");
        double fs = Math.Clamp(h * 0.28, 6, 12);
        string label = signer.Length > 0 ? $"Sign here: {signer}" : "Sign here";
        while (fs > 5 && PdfFile.Measure(label, "Arial", fs, false, false) > w - 8) fs -= 0.5;
        sb.Append($"BT 0.25 0.38 0.72 rg /Helv {N(fs)} Tf 4 {N((h - fs * 0.72) / 2)} Td {PdfLiteral(label)} Tj ET\n");
        sb.Append("Q\n");
        return sb.ToString();
    }

    private static int RotateOf(PdfDoc doc, Dictionary<PdfDictionary, (int Page, int Index)> pages, PdfDictionary widget)
        => pages.TryGetValue(widget, out var where) ? GeomOf(doc.Pages[where.Page]).Rotate : 0;

    private static int Align(PdfDictionary field, PdfDictionary widget)
        => widget.Elements.ContainsKey("/Q") ? widget.Elements.GetInteger("/Q") : field.Elements.GetInteger("/Q");

    // ===== Filling in =====

    /// <summary>Fills in fields by full name. Check boxes take their "on" value (or Yes/true) to check and anything else
    /// to clear; radio groups take the value of the button to select.</summary>
    public static byte[] SetFieldValues(byte[] bytes, IReadOnlyDictionary<string, string> values)
    {
        var doc = Open(bytes);
        var pages = WidgetPages(doc);
        var (acro, fonts) = FormResources(doc);
        bool needAppearances = false;
        WalkFields(doc, (name, field, widgets, inh) =>
        {
            if (!values.TryGetValue(name, out var value)) return;
            var kind = KindOf(inh.FT, inh.Ff);
            switch (kind)
            {
                case FieldKind.Text:
                case FieldKind.ComboBox:
                case FieldKind.ListBox:
                {
                    field.Elements["/V"] = Str(value);
                    if (!IsWinAnsi(value)) needAppearances = true;
                    foreach (var w in widgets)
                    {
                        var (ww, hh, rot) = WidgetSize(w, RotateOf(doc, pages, w));
                        string da = w.Elements.ContainsKey("/DA") ? GS(w, "/DA") : inh.DA;
                        bool border = GS(w, "/PH_Made") == "1" || GS(field, "/PH_Made") == "1";
                        var ap = AppearanceStream(doc, ww, hh, TextAppearance(value, ww, hh, FontSizeOf(da), (inh.Ff & FfMultiline) != 0, Align(field, w), border), fonts, rot);
                        SetNormalAppearance(doc, w, ap);
                    }
                    break;
                }
                case FieldKind.CheckBox:
                {
                    foreach (var w in widgets)
                    {
                        string on = OnValueOf(w);
                        bool check = value == on || value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("On", StringComparison.OrdinalIgnoreCase);
                        EnsureCheckAppearances(doc, w, on, radio: false, pages, fonts);
                        w.Elements.SetName("/AS", check ? "/" + on : "/Off");
                        field.Elements.SetName("/V", check ? "/" + on : "/Off");
                    }
                    break;
                }
                case FieldKind.Radio:
                {
                    bool any = false;
                    foreach (var w in widgets)
                    {
                        string on = OnValueOf(w);
                        EnsureCheckAppearances(doc, w, on, radio: true, pages, fonts);
                        bool sel = on == value;
                        any |= sel;
                        w.Elements.SetName("/AS", sel ? "/" + on : "/Off");
                    }
                    field.Elements.SetName("/V", any ? "/" + value : "/Off");
                    break;
                }
            }
        });
        if (needAppearances) acro.Elements.SetBoolean("/NeedAppearances", true);
        return Save(doc);
    }

    private static void SetNormalAppearance(PdfDoc doc, PdfDictionary widget, PdfDictionary stream)
    {
        var ap = new PdfDictionary(doc);
        ap.Elements["/N"] = stream.Reference;
        widget.Elements["/AP"] = ap;
    }

    private static void EnsureCheckAppearances(PdfDoc doc, PdfDictionary w, string on, bool radio, Dictionary<PdfDictionary, (int Page, int Index)> pages, PdfDictionary fonts)
    {
        var n = w.Elements.GetDictionary("/AP")?.Elements.GetDictionary("/N");
        if (n != null && n.Elements.ContainsKey("/" + on)) return;
        var (ww, hh, rot) = WidgetSize(w, RotateOf(doc, pages, w));
        bool border = GS(w, "/PH_Made") == "1";
        var onStream = AppearanceStream(doc, ww, hh, CheckAppearance(ww, hh, true, radio, border), fonts, rot);
        var offStream = AppearanceStream(doc, ww, hh, CheckAppearance(ww, hh, false, radio, border), fonts, rot);
        var nd = new PdfDictionary(doc);
        nd.Elements["/" + on] = onStream.Reference;
        nd.Elements["/Off"] = offStream.Reference;
        var ap = new PdfDictionary(doc);
        ap.Elements["/N"] = nd;
        w.Elements["/AP"] = ap;
    }

    // ===== Adding and removing fields =====

    private static HashSet<string> FieldNames(PdfDoc doc)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        WalkFields(doc, (name, _, _, _) => names.Add(name));
        return names;
    }

    /// <summary>A field name not used yet ("Name", "Name 2", "Name 3"…).</summary>
    public static string UniqueName(IEnumerable<string> existing, string wanted)
    {
        var set = new HashSet<string>(existing, StringComparer.Ordinal);
        wanted = wanted.Replace('.', ' ').Trim();
        if (wanted.Length == 0) wanted = "Field";
        if (!set.Contains(wanted)) return wanted;
        for (int i = 2; ; i++) if (!set.Contains($"{wanted} {i}")) return $"{wanted} {i}";
    }

    public static byte[] AddFields(byte[] bytes, IEnumerable<NewField> fields)
    {
        var doc = Open(bytes);
        var (acro, fonts) = FormResources(doc);
        var list = acro.Elements.GetArray("/Fields")!;
        var names = FieldNames(doc);
        var radioGroups = new Dictionary<string, PdfDictionary>(StringComparer.Ordinal);
        // Radio groups that exist already.
        foreach (var item in list.Elements)
            if (Resolve(item) is { } d && GS(d, "/FT") == "/Btn" && (d.Elements.GetInteger("/Ff") & FfRadio) != 0)
                radioGroups[GS(d, "/T")] = d;

        foreach (var f in fields)
        {
            var page = doc.Pages[f.Page];
            var g = GeomOf(page);
            var r = Pt(f.Area);
            var c1 = ToPdf(g, r.Left, r.Top);
            var c2 = ToPdf(g, r.Right, r.Bottom);
            var rect = Floats(doc, [Math.Min(c1.X, c2.X), Math.Min(c1.Y, c2.Y), Math.Max(c1.X, c2.X), Math.Max(c1.Y, c2.Y)]);
            double w = r.Width, h = r.Height;

            var widget = new PdfDictionary(doc);
            widget.Elements.SetName("/Type", "/Annot");
            widget.Elements.SetName("/Subtype", "/Widget");
            widget.Elements["/Rect"] = rect;
            widget.Elements.SetInteger("/F", 4);
            widget.Elements["/P"] = page.Reference;
            widget.Elements.SetString("/PH_Made", "1");
            var mk = new PdfDictionary(doc);
            mk.Elements["/BC"] = Floats(doc, [0.55, 0.6, 0.7]);
            if (g.Rotate != 0) mk.Elements.SetInteger("/R", g.Rotate);
            widget.Elements["/MK"] = mk;
            doc.Internals.AddObject(widget);
            AnnotsOf(doc, page).Elements.Add(widget.Reference);

            if (f.Kind == FieldKind.Radio)
            {
                if (!radioGroups.TryGetValue(f.Name, out var parent))
                {
                    parent = new PdfDictionary(doc);
                    parent.Elements.SetName("/FT", "/Btn");
                    parent.Elements.SetInteger("/Ff", FfRadio | FfNoToggleOff | (f.Required ? FfRequired : 0));
                    parent.Elements["/T"] = Str(UniqueName(names, f.Name));
                    names.Add(GS(parent, "/T"));
                    if (f.Tooltip.Length > 0) parent.Elements["/TU"] = Str(f.Tooltip);
                    parent.Elements.SetName("/V", "/Off");
                    parent.Elements["/Kids"] = new PdfArray(doc);
                    if (f.Signer.Length > 0) { parent.Elements["/PH_Signer"] = Str(f.Signer); parent.Elements["/PH_SignerEmail"] = Str(f.SignerEmail); }
                    doc.Internals.AddObject(parent);
                    list.Elements.Add(parent.Reference);
                    radioGroups[f.Name] = parent;
                }
                widget.Elements["/Parent"] = parent.Reference;
                parent.Elements.GetArray("/Kids")!.Elements.Add(widget.Reference);
                string on = SafeName(f.ExportValue);
                var nd = new PdfDictionary(doc);
                nd.Elements["/" + on] = AppearanceStream(doc, w, h, CheckAppearance(w, h, true, true, true), fonts, g.Rotate).Reference;
                nd.Elements["/Off"] = AppearanceStream(doc, w, h, CheckAppearance(w, h, false, true, true), fonts, g.Rotate).Reference;
                var ap = new PdfDictionary(doc);
                ap.Elements["/N"] = nd;
                widget.Elements["/AP"] = ap;
                bool sel = f.Value == f.ExportValue;
                widget.Elements.SetName("/AS", sel ? "/" + on : "/Off");
                if (sel) parent.Elements.SetName("/V", "/" + on);
                continue;
            }

            // Everything else: one dictionary is both the field and its widget.
            string name = UniqueName(names, f.Name);
            names.Add(name);
            widget.Elements["/T"] = Str(name);
            if (f.Tooltip.Length > 0) widget.Elements["/TU"] = Str(f.Tooltip);
            if (f.Signer.Length > 0) { widget.Elements["/PH_Signer"] = Str(f.Signer); widget.Elements["/PH_SignerEmail"] = Str(f.SignerEmail); }
            int ff = f.Required ? FfRequired : 0;
            switch (f.Kind)
            {
                case FieldKind.Text:
                    widget.Elements.SetName("/FT", "/Tx");
                    if (f.Multiline) ff |= FfMultiline;
                    widget.Elements.SetString("/DA", $"/Helv {N(f.FontSize)} Tf 0 g");
                    if (f.Value.Length > 0) widget.Elements["/V"] = Str(f.Value);
                    SetNormalAppearance(doc, widget, AppearanceStream(doc, w, h, TextAppearance(f.Value, w, h, f.FontSize, f.Multiline, 0, true), fonts, g.Rotate));
                    break;
                case FieldKind.ComboBox:
                case FieldKind.ListBox:
                {
                    widget.Elements.SetName("/FT", "/Ch");
                    if (f.Kind == FieldKind.ComboBox) ff |= FfCombo;
                    var opt = new PdfArray(doc);
                    foreach (var o in f.Options) opt.Elements.Add(Str(o));
                    widget.Elements["/Opt"] = opt;
                    widget.Elements.SetString("/DA", $"/Helv {N(f.FontSize)} Tf 0 g");
                    if (f.Value.Length > 0) widget.Elements["/V"] = Str(f.Value);
                    SetNormalAppearance(doc, widget, AppearanceStream(doc, w, h, TextAppearance(f.Value, w, h, f.FontSize, false, 0, true), fonts, g.Rotate));
                    break;
                }
                case FieldKind.CheckBox:
                {
                    widget.Elements.SetName("/FT", "/Btn");
                    string on = SafeName(f.ExportValue);
                    var nd = new PdfDictionary(doc);
                    nd.Elements["/" + on] = AppearanceStream(doc, w, h, CheckAppearance(w, h, true, false, true), fonts, g.Rotate).Reference;
                    nd.Elements["/Off"] = AppearanceStream(doc, w, h, CheckAppearance(w, h, false, false, true), fonts, g.Rotate).Reference;
                    var ap = new PdfDictionary(doc);
                    ap.Elements["/N"] = nd;
                    widget.Elements["/AP"] = ap;
                    bool check = f.Value == f.ExportValue || f.Value.Equals("Yes", StringComparison.OrdinalIgnoreCase);
                    widget.Elements.SetName("/AS", check ? "/" + on : "/Off");
                    widget.Elements.SetName("/V", check ? "/" + on : "/Off");
                    break;
                }
                case FieldKind.Signature:
                    widget.Elements.SetName("/FT", "/Sig");
                    SetNormalAppearance(doc, widget, AppearanceStream(doc, w, h, SignHereAppearance(w, h, f.Signer), fonts, g.Rotate));
                    acro.Elements.SetInteger("/SigFlags", Math.Max(1, acro.Elements.GetInteger("/SigFlags")));
                    break;
                default:
                    widget.Elements.SetName("/FT", "/Tx");
                    break;
            }
            if (ff != 0) widget.Elements.SetInteger("/Ff", ff);
            list.Elements.Add(widget.Reference);
        }
        return Save(doc);
    }

    private static string SafeName(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s.Trim()) sb.Append(c > 32 && c < 127 && "()<>[]{}/%#".IndexOf(c) < 0 ? c : '_');
        return sb.Length == 0 ? "Yes" : sb.ToString();
    }

    /// <summary>Removes a field (every widget of it) by full name.</summary>
    public static byte[] RemoveField(byte[] bytes, string fullName)
    {
        var doc = Open(bytes);
        var pages = WidgetPages(doc);
        var remove = new List<(PdfDictionary Field, List<PdfDictionary> Widgets)>();
        WalkFields(doc, (name, field, widgets, _) => { if (name == fullName) remove.Add((field, widgets)); });
        if (remove.Count == 0) throw new InvalidOperationException($"There's no field called “{fullName}”.");
        foreach (var (field, widgets) in remove)
        {
            foreach (var w in widgets)
                if (pages.TryGetValue(w, out var where))
                {
                    var annots = doc.Pages[where.Page].Elements.GetArray("/Annots");
                    if (annots == null) continue;
                    for (int i = annots.Elements.Count - 1; i >= 0; i--) if (ReferenceEquals(Resolve(annots.Elements[i]), w)) annots.Elements.RemoveAt(i);
                }
            RemoveFromParent(doc, field);
        }
        return Save(doc);
    }

    private static void RemoveFromParent(PdfDoc doc, PdfDictionary field)
    {
        var container = field.Elements.GetDictionary("/Parent")?.Elements.GetArray("/Kids")
            ?? doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetArray("/Fields");
        if (container == null) return;
        for (int i = container.Elements.Count - 1; i >= 0; i--) if (ReferenceEquals(Resolve(container.Elements[i]), field)) container.Elements.RemoveAt(i);
    }

    /// <summary>Changes a field's tooltip (what screen readers say) and whether it's required.</summary>
    public static byte[] SetFieldDetails(byte[] bytes, IReadOnlyDictionary<string, string> tooltips, IReadOnlyDictionary<string, bool>? required = null)
    {
        var doc = Open(bytes);
        WalkFields(doc, (name, field, _, inh) =>
        {
            if (tooltips.TryGetValue(name, out var tip)) field.Elements["/TU"] = Str(tip);
            if (required != null && required.TryGetValue(name, out var req))
            {
                int ff = inh.Ff;
                field.Elements.SetInteger("/Ff", req ? ff | FfRequired : ff & ~FfRequired);
            }
        });
        return Save(doc);
    }

    /// <summary>Marks a signature field as signed with an electronic (typed or drawn) signature that's already stamped on
    /// the page: records who signed and when, locks the field and clears its "Sign here" look.</summary>
    public static byte[] MarkESigned(byte[] bytes, string fieldName, string signedBy)
    {
        var doc = Open(bytes);
        var pages = WidgetPages(doc);
        var (_, fonts) = FormResources(doc);
        bool found = false;
        WalkFields(doc, (name, field, widgets, inh) =>
        {
            if (name != fieldName) return;
            found = true;
            field.Elements["/PH_SignedBy"] = Str(signedBy);
            field.Elements.SetString("/PH_SignedAt", PdfDate(DateTime.Now));
            field.Elements.SetInteger("/Ff", inh.Ff | FfReadOnly);
            foreach (var w in widgets)
            {
                var (ww, hh, rot) = WidgetSize(w, RotateOf(doc, pages, w));
                SetNormalAppearance(doc, w, AppearanceStream(doc, ww, hh, "", fonts, rot));
            }
        });
        if (!found) throw new InvalidOperationException($"There's no signature field called “{fieldName}”.");
        return Save(doc);
    }

    /// <summary>Copies of the PDF's custom information entries (PaperHawk keeps signature requests there).</summary>
    public static string ReadCustomInfo(byte[] bytes, string key)
    {
        try { return Open(bytes, PdfDocumentOpenMode.Import).Info.Elements.GetString("/" + key); }
        catch { return ""; }
    }

    public static byte[] SetCustomInfo(byte[] bytes, IReadOnlyDictionary<string, string> values)
    {
        var doc = Open(bytes);
        foreach (var (k, v) in values)
        {
            if (v.Length == 0) doc.Info.Elements.Remove("/" + k);
            else doc.Info.Elements["/" + k] = Str(v);
        }
        return Save(doc);
    }
}
