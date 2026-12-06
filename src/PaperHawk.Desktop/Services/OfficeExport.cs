using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace PaperHawk.Services;

/// <summary>
/// Turns PDFs into Word, Excel and PowerPoint files (Office Open XML, written directly). Word gets the text as
/// paragraphs with headings, bold and sizes kept, and the pictures; Excel gets each page's lines split into columns;
/// PowerPoint gets one slide per page with the page's graphics as the background and its text as editable text boxes.
/// </summary>
public static class OfficeExport
{
    private const double EmuPerPoint = 12700;

    // ===== Shared =====

    private static string X(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (c == 0x9 || c == 0xA || c == 0xD || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD) || char.IsSurrogate(c)) sb.Append(c);
        return SecurityElement.Escape(sb.ToString()) ?? "";
    }

    private static string Hex(Color c) => $"{c.R:X2}{c.G:X2}{c.B:X2}";

    private static void Add(ZipArchive zip, string path, string text)
    {
        var e = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var s = new StreamWriter(e.Open(), new UTF8Encoding(false));
        s.Write(text);
    }

    private static void Add(ZipArchive zip, string path, byte[] data)
    {
        var e = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var s = e.Open();
        s.Write(data);
    }

    private const string Xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";

    private static string CoreProps(string title) => Xml +
        "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:dcterms=\"http://purl.org/dc/terms/\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
        $"<dc:title>{X(title)}</dc:title><dc:creator>PaperHawk</dc:creator>" +
        $"<dcterms:created xsi:type=\"dcterms:W3CDTF\">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:created></cp:coreProperties>";

    private static double Median(IEnumerable<double> values)
    {
        var list = values.OrderBy(v => v).ToList();
        return list.Count == 0 ? 11 : list[list.Count / 2];
    }

    /// <summary>The paragraphs of a page; pages without text of their own use OCR text when there is some.</summary>
    private static List<PdfParagraph> ParagraphsOf(byte[] bytes, PdfFile file, int page)
    {
        var paras = PdfFile.Paragraphs(bytes, page);
        if (paras.Count > 0 || !file.OcrText.TryGetValue(page, out var ocr) || ocr.Length == 0) return paras;
        // OCR text: one paragraph per line, sized from the line height.
        var result = new List<PdfParagraph>();
        var text = PdfFile.CharsToText(ocr);
        int ci = 0;
        foreach (var line in text.Split('\n'))
        {
            var chars = ocr.Skip(ci).Take(line.Length).Where(c => c.Box.Width > 0).ToList();
            ci += line.Length + 1;
            if (line.Trim().Length == 0 || chars.Count == 0) continue;
            var box = chars[0].Box;
            foreach (var c in chars) box.Union(c.Box);
            double size = Math.Max(6, box.Height / PdfFile.UnitsPerPoint * 0.8);
            var piece = new PdfTextPiece(-1, line, box, size, "Arial", false, false, Colors.Black, 0, 0, 1, 0, 0, 1, Rect.Empty);
            result.Add(new PdfParagraph { Page = page, Pieces = [piece], Lines = [line], Box = box, EditText = line.Trim(), OriginX = 0, OriginY = 0, Width = box.Width, LineGap = size * 1.2 });
        }
        return result;
    }

    // ===== Word =====

    public static byte[] ToWord(byte[] bytes, PdfFile file, string title, IProgress<string>? progress = null)
    {
        var pages = new List<(List<PdfParagraph> Paras, List<PdfPicture> Pictures)>();
        for (int p = 0; p < file.PageCount; p++)
        {
            progress?.Report($"Reading page {p + 1} of {file.PageCount}…");
            var paras = ParagraphsOf(bytes, file, p);
            List<PdfPicture> pics;
            try { pics = PdfFile.Pictures(bytes, p); } catch { pics = []; }
            if (paras.Count == 0 && pics.Count == 0)
            {
                // A page with nothing we can read: put the whole page in as a picture.
                var bmp = file.Render(p, 2.0);
                pics = [new PdfPicture(p, new Rect(0, 0, file.PageSizes[p].Width, file.PageSizes[p].Height), Printing.Encode(bmp, jpeg: false), bmp.PixelWidth, bmp.PixelHeight)];
            }
            pages.Add((paras, pics));
        }
        double body = Median(pages.SelectMany(x => x.Paras).SelectMany(pa => Enumerable.Repeat(pa.Size, Math.Max(1, pa.Text.Length / 40))));
        var size = file.PageSizes.Length > 0 ? file.PageSizes[0] : new Size(816, 1056);
        double pageW = size.Width / PdfFile.UnitsPerPoint, pageH = size.Height / PdfFile.UnitsPerPoint;
        double maxPicW = (pageW - 108) * EmuPerPoint;

        var doc = new StringBuilder();
        doc.Append(Xml).Append("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><w:body>");
        var images = new List<byte[]>();
        for (int p = 0; p < pages.Count; p++)
        {
            var (paras, pics) = pages[p];
            var items = paras.Select(x => (Top: x.Box.Top, Left: x.Box.Left, Para: (PdfParagraph?)x, Pic: (PdfPicture?)null))
                .Concat(pics.Select(x => (Top: x.Box.Top, Left: x.Box.Left, Para: (PdfParagraph?)null, Pic: (PdfPicture?)x)))
                .OrderBy(x => Math.Round(x.Top / 4)).ThenBy(x => x.Left).ToList();
            // Rows: one-line paragraphs side by side (table cells). Runs of two or more rows become a Word table.
            var blocks = new List<object>();
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Para is { Lines.Count: 1 } first)
                {
                    var row = new List<PdfParagraph> { first };
                    while (i + 1 < items.Count && items[i + 1].Para is { Lines.Count: 1 } next && Math.Abs(next.Box.Top - first.Box.Top) < Math.Max(4, first.Box.Height * 0.4)) { row.Add(next); i++; }
                    if (row.Count > 1)
                    {
                        if (blocks.Count > 0 && blocks[^1] is List<List<PdfParagraph>> table) table.Add(row);
                        else blocks.Add(new List<List<PdfParagraph>> { row });
                        continue;
                    }
                }
                blocks.Add(items[i].Para is { } para ? para : items[i].Pic!);
            }
            for (int i = 0; i < blocks.Count; i++)
            {
                bool lastOnPage = i == blocks.Count - 1 && p < pages.Count - 1;
                switch (blocks[i])
                {
                    case PdfParagraph para:
                        doc.Append(WordParagraph(para, body, lastOnPage));
                        break;
                    case List<List<PdfParagraph>> rows when rows.Count == 1:
                        doc.Append("<w:p>").Append(string.Join("<w:r><w:tab/></w:r>", rows[0].Select(c => WordRuns(c, body)))).Append(lastOnPage ? "<w:r><w:br w:type=\"page\"/></w:r>" : "").Append("</w:p>");
                        break;
                    case List<List<PdfParagraph>> rows:
                        doc.Append(WordTable(rows, body));
                        if (lastOnPage) doc.Append("<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>");
                        break;
                    case PdfPicture pic:
                    {
                        images.Add(pic.Png);
                        int n = images.Count;
                        double cx = pic.Box.Width / PdfFile.UnitsPerPoint * EmuPerPoint, cy = pic.Box.Height / PdfFile.UnitsPerPoint * EmuPerPoint;
                        if (cx > maxPicW) { cy *= maxPicW / cx; cx = maxPicW; }
                        doc.Append("<w:p>");
                        doc.Append($"<w:r><w:drawing><wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\"><wp:extent cx=\"{(long)cx}\" cy=\"{(long)cy}\"/><wp:docPr id=\"{n}\" name=\"Picture {n}\"/>");
                        doc.Append($"<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><pic:pic><pic:nvPicPr><pic:cNvPr id=\"{n}\" name=\"image{n}.png\"/><pic:cNvPicPr/></pic:nvPicPr>");
                        doc.Append($"<pic:blipFill><a:blip r:embed=\"rIdImg{n}\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill><pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{(long)cx}\" cy=\"{(long)cy}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r>");
                        if (lastOnPage) doc.Append("<w:r><w:br w:type=\"page\"/></w:r>");
                        doc.Append("</w:p>");
                        break;
                    }
                }
            }
            if (items.Count == 0 && p < pages.Count - 1) doc.Append("<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>");
        }
        int tw = (int)Math.Round(pageW * 20), th = (int)Math.Round(pageH * 20);
        doc.Append($"<w:sectPr><w:pgSz w:w=\"{tw}\" w:h=\"{th}\"{(pageW > pageH ? " w:orient=\"landscape\"" : "")}/><w:pgMar w:top=\"1080\" w:right=\"1080\" w:bottom=\"1080\" w:left=\"1080\" w:header=\"720\" w:footer=\"720\" w:gutter=\"0\"/></w:sectPr>");
        doc.Append("</w:body></w:document>");

        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml", Xml +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Default Extension=\"png\" ContentType=\"image/png\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                "<Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/>" +
                "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>" +
                "</Types>");
            Add(zip, "_rels/.rels", Xml +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/>" +
                "</Relationships>");
            var rels = new StringBuilder(Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            rels.Append("<Relationship Id=\"rIdStyles\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
            for (int i = 0; i < images.Count; i++)
            {
                rels.Append($"<Relationship Id=\"rIdImg{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/image{i + 1}.png\"/>");
                Add(zip, $"word/media/image{i + 1}.png", images[i]);
            }
            rels.Append("</Relationships>");
            Add(zip, "word/_rels/document.xml.rels", rels.ToString());
            Add(zip, "word/document.xml", doc.ToString());
            Add(zip, "word/styles.xml", WordStyles(body));
            Add(zip, "docProps/core.xml", CoreProps(title));
        }
        return ms.ToArray();
    }

    private static string WordParagraph(PdfParagraph p, double body, bool pageBreakAfter)
    {
        string style = p.Size >= body * 1.55 ? "Heading1" : p.Size >= body * 1.25 ? "Heading2" : p.Size >= body * 1.1 && p.Bold ? "Heading3" : "";
        var sb = new StringBuilder("<w:p>");
        if (style.Length > 0) sb.Append($"<w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr>");
        sb.Append(WordRuns(p, body));
        if (pageBreakAfter) sb.Append("<w:r><w:br w:type=\"page\"/></w:r>");
        sb.Append("</w:p>");
        return sb.ToString();
    }

    /// <summary>A table from rows of cells, with the cells lined up into columns by where they start.</summary>
    private static string WordTable(List<List<PdfParagraph>> rows, double body)
    {
        var lefts = rows.SelectMany(r => r.Select(c => c.Box.Left)).OrderBy(x => x).ToList();
        var columns = new List<double>();
        foreach (var l in lefts) if (columns.Count == 0 || l - columns[^1] > 14) columns.Add(l);
        double right = rows.SelectMany(r => r).Max(c => c.Box.Right);
        var widths = columns.Select((c, i) => (int)Math.Max(600, ((i + 1 < columns.Count ? columns[i + 1] : right + 20) - c) * 15)).ToList();
        var sb = new StringBuilder("<w:tbl><w:tblPr><w:tblW w:w=\"0\" w:type=\"auto\"/><w:tblBorders>");
        foreach (var side in new[] { "top", "bottom", "insideH" }) sb.Append($"<w:{side} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"D9D4D6\"/>");
        sb.Append("</w:tblBorders><w:tblCellMar><w:left w:w=\"80\" w:type=\"dxa\"/><w:right w:w=\"80\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr><w:tblGrid>");
        foreach (var w in widths) sb.Append($"<w:gridCol w:w=\"{w}\"/>");
        sb.Append("</w:tblGrid>");
        foreach (var row in rows)
        {
            var cells = new string[columns.Count];
            foreach (var c in row)
            {
                int col = 0;
                for (int k = 0; k < columns.Count; k++) if (c.Box.Left >= columns[k] - 7) col = k;
                cells[col] = (cells[col] ?? "") + WordRuns(c, body);
            }
            sb.Append("<w:tr>");
            for (int k = 0; k < columns.Count; k++)
                sb.Append($"<w:tc><w:tcPr><w:tcW w:w=\"{widths[k]}\" w:type=\"dxa\"/></w:tcPr><w:p><w:pPr><w:spacing w:after=\"0\"/></w:pPr>{cells[k] ?? ""}</w:p></w:tc>");
            sb.Append("</w:tr>");
        }
        sb.Append("</w:tbl><w:p/>");
        return sb.ToString();
    }

    private static string WordRuns(PdfParagraph p, double body)
    {
        string family = PdfFile.MatchFamily(p.Font);
        var sb = new StringBuilder();
        var rpr = new StringBuilder("<w:rPr>");
        rpr.Append($"<w:rFonts w:ascii=\"{X(family)}\" w:hAnsi=\"{X(family)}\" w:cs=\"{X(family)}\"/>");
        if (p.Bold) rpr.Append("<w:b/>");
        if (p.Italic) rpr.Append("<w:i/>");
        if (p.Color != Colors.Black) rpr.Append($"<w:color w:val=\"{Hex(p.Color)}\"/>");
        int halfPoints = (int)Math.Round(Math.Clamp(p.Size, 4, 96) * 2);
        rpr.Append($"<w:sz w:val=\"{halfPoints}\"/><w:szCs w:val=\"{halfPoints}\"/></w:rPr>");
        var lines = p.EditText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            sb.Append("<w:r>").Append(rpr);
            if (i > 0) sb.Append("<w:br/>");
            sb.Append($"<w:t xml:space=\"preserve\">{X(lines[i])}</w:t></w:r>");
        }
        return sb.ToString();
    }

    private static string WordStyles(double body)
    {
        int bodyHalf = (int)Math.Round(Math.Clamp(body, 6, 20) * 2);
        string Heading(string id, string name, int level, int size) =>
            $"<w:style w:type=\"paragraph\" w:styleId=\"{id}\"><w:name w:val=\"{name}\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:uiPriority w:val=\"9\"/><w:qFormat/>" +
            $"<w:pPr><w:keepNext/><w:spacing w:before=\"240\" w:after=\"80\"/><w:outlineLvl w:val=\"{level}\"/></w:pPr><w:rPr><w:b/><w:sz w:val=\"{size}\"/><w:szCs w:val=\"{size}\"/></w:rPr></w:style>";
        return Xml + "<w:styles xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
            $"<w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"Calibri\" w:cs=\"Calibri\" w:eastAsia=\"Calibri\"/><w:sz w:val=\"{bodyHalf}\"/><w:szCs w:val=\"{bodyHalf}\"/><w:lang w:val=\"en-US\"/></w:rPr></w:rPrDefault>" +
            "<w:pPrDefault><w:pPr><w:spacing w:after=\"120\" w:line=\"264\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults>" +
            "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/><w:qFormat/></w:style>" +
            Heading("Heading1", "heading 1", 0, 32) + Heading("Heading2", "heading 2", 1, 26) + Heading("Heading3", "heading 3", 2, 23) +
            "</w:styles>";
    }

    // ===== Excel =====

    /// <summary>Rows and cells found on a page: lines become rows, and text separated by wide gaps becomes cells, lined
    /// up into columns across the page.</summary>
    public static List<List<(string Text, bool Bold)>> TableOf(byte[] bytes, PdfFile file, int page)
    {
        var paras = ParagraphsOf(bytes, file, page);
        // Work line by line using the pieces of every paragraph.
        var pieces = paras.SelectMany(p => p.Pieces).ToList();
        var lines = new List<List<PdfTextPiece>>();
        foreach (var piece in pieces.OrderBy(x => x.Box.Top))
        {
            double mid = piece.Box.Top + piece.Box.Height / 2;
            var line = lines.FirstOrDefault(l => { var b = l[0].Box; return mid > b.Top - 1 && mid < b.Bottom + 1; });
            if (line == null) lines.Add([piece]); else line.Add(piece);
        }
        // Cells: pieces on a line, split where the gap is wider than about two spaces.
        var rows = new List<List<(double Left, string Text, bool Bold)>>();
        foreach (var line in lines.OrderBy(l => l.Min(x => x.Box.Top)))
        {
            line.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));
            var cells = new List<(double Left, string Text, bool Bold)>();
            double left = line[0].Box.Left, right = line[0].Box.Right;
            var text = new StringBuilder(line[0].Text.Trim());
            bool bold = line[0].Bold;
            for (int i = 1; i < line.Count; i++)
            {
                double gap = line[i].Box.Left - right;
                if (gap > line[i].Size * PdfFile.UnitsPerPoint * 1.2)
                {
                    cells.Add((left, text.ToString().Trim(), bold));
                    left = line[i].Box.Left;
                    text.Clear();
                    bold = line[i].Bold;
                }
                else if (gap > line[i].Size * PdfFile.UnitsPerPoint * 0.18) text.Append(' ');
                text.Append(line[i].Text.Trim());
                right = Math.Max(right, line[i].Box.Right);
            }
            cells.Add((left, text.ToString().Trim(), bold));
            rows.Add(cells);
        }
        // Columns: cluster the cells' left edges.
        var lefts = rows.SelectMany(r => r.Select(c => c.Left)).OrderBy(x => x).ToList();
        var columns = new List<double>();
        foreach (var l in lefts) if (columns.Count == 0 || l - columns[^1] > 14) columns.Add(l);
        var table = new List<List<(string, bool)>>();
        foreach (var r in rows)
        {
            var row = new List<(string, bool)>();
            foreach (var c in r)
            {
                int col = 0;
                for (int k = 0; k < columns.Count; k++) if (c.Left >= columns[k] - 7) col = k;
                while (row.Count < col) row.Add(("", false));
                if (row.Count > col) row[col] = ((row[col].Item1 + " " + c.Text).Trim(), row[col].Item2 || c.Bold);
                else row.Add((c.Text, c.Bold));
            }
            table.Add(row);
        }
        return table;
    }

    public static byte[] ToExcel(byte[] bytes, PdfFile file, string title, bool oneSheet, IProgress<string>? progress = null)
    {
        var sheets = new List<(string Name, List<List<(string Text, bool Bold)>> Rows)>();
        var all = new List<List<(string, bool)>>();
        for (int p = 0; p < file.PageCount; p++)
        {
            progress?.Report($"Reading page {p + 1} of {file.PageCount}…");
            var rows = TableOf(bytes, file, p);
            if (oneSheet)
            {
                if (all.Count > 0 && rows.Count > 0) all.Add([]);
                all.AddRange(rows);
            }
            else sheets.Add(($"Page {p + 1}", rows));
        }
        if (oneSheet) sheets.Add(("Sheet1", all));

        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var types = new StringBuilder(Xml + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>");
            for (int i = 0; i < sheets.Count; i++) types.Append($"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            types.Append("</Types>");
            Add(zip, "[Content_Types].xml", types.ToString());
            Add(zip, "_rels/.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/></Relationships>");
            var wb = new StringBuilder(Xml + "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
            var wbRels = new StringBuilder(Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            for (int i = 0; i < sheets.Count; i++)
            {
                wb.Append($"<sheet name=\"{X(sheets[i].Name)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
                wbRels.Append($"<Relationship Id=\"rId{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>");
                Add(zip, $"xl/worksheets/sheet{i + 1}.xml", Sheet(sheets[i].Rows));
            }
            wb.Append("</sheets></workbook>");
            wbRels.Append($"<Relationship Id=\"rIdStyles\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
            Add(zip, "xl/workbook.xml", wb.ToString());
            Add(zip, "xl/_rels/workbook.xml.rels", wbRels.ToString());
            Add(zip, "xl/styles.xml", Xml + "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
                "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
                "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
                "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                "<cellXfs count=\"2\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/></cellXfs>" +
                "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>");
            Add(zip, "docProps/core.xml", CoreProps(title));
        }
        return ms.ToArray();
    }

    private static string Column(int index)
    {
        string s = "";
        index++;
        while (index > 0) { int m = (index - 1) % 26; s = (char)('A' + m) + s; index = (index - 1) / 26; }
        return s;
    }

    /// <summary>A number in a cell ("$1,234.50", "12%", "(40)"), or null when it's text.</summary>
    public static double? ParseNumber(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t.Length > 24) return null;
        bool negative = t.StartsWith('(') && t.EndsWith(')');
        t = t.Trim('(', ')').Replace("$", "").Replace("€", "").Replace("£", "").Replace(",", "").Trim();
        bool percent = t.EndsWith('%');
        t = t.TrimEnd('%');
        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return null;
        if (percent) v /= 100;
        return negative ? -v : v;
    }

    private static string Sheet(List<List<(string Text, bool Bold)>> rows)
    {
        int cols = rows.Count == 0 ? 1 : Math.Max(1, rows.Max(r => r.Count));
        var widths = Enumerable.Range(0, cols).Select(c => Math.Clamp(rows.Where(r => r.Count > c).Select(r => r[c].Text.Length).DefaultIfEmpty(8).Max() + 2, 8, 60)).ToList();
        var sb = new StringBuilder(Xml + "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><cols>");
        for (int c = 0; c < cols; c++) sb.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{widths[c]}\" customWidth=\"1\"/>");
        sb.Append("</cols><sheetData>");
        for (int r = 0; r < rows.Count; r++)
        {
            sb.Append($"<row r=\"{r + 1}\">");
            for (int c = 0; c < rows[r].Count; c++)
            {
                var (text, bold) = rows[r][c];
                if (text.Length == 0) continue;
                string reference = Column(c) + (r + 1);
                string style = bold ? " s=\"1\"" : "";
                if (ParseNumber(text) is double v) sb.Append($"<c r=\"{reference}\"{style}><v>{v.ToString("R", CultureInfo.InvariantCulture)}</v></c>");
                else sb.Append($"<c r=\"{reference}\"{style} t=\"inlineStr\"><is><t xml:space=\"preserve\">{X(text)}</t></is></c>");
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }

    // ===== PowerPoint =====

    public static byte[] ToPowerPoint(byte[] bytes, PdfFile file, string title, IProgress<string>? progress = null)
    {
        var size = file.PageSizes.Length > 0 ? file.PageSizes[0] : new Size(1056, 816);
        long cx = Math.Clamp((long)(size.Width / PdfFile.UnitsPerPoint * EmuPerPoint), 914400, 51206400);
        long cy = Math.Clamp((long)(size.Height / PdfFile.UnitsPerPoint * EmuPerPoint), 914400, 51206400);
        double emuPerUnitX = cx / size.Width, emuPerUnitY = cy / size.Height;

        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            int n = file.PageCount;
            var types = new StringBuilder(Xml + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Default Extension=\"png\" ContentType=\"image/png\"/>" +
                "<Default Extension=\"jpeg\" ContentType=\"image/jpeg\"/>" +
                "<Override PartName=\"/ppt/presentation.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml\"/>" +
                "<Override PartName=\"/ppt/slideMasters/slideMaster1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml\"/>" +
                "<Override PartName=\"/ppt/slideLayouts/slideLayout1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml\"/>" +
                "<Override PartName=\"/ppt/theme/theme1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.theme+xml\"/>" +
                "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>");
            for (int i = 0; i < n; i++) types.Append($"<Override PartName=\"/ppt/slides/slide{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>");
            types.Append("</Types>");
            Add(zip, "[Content_Types].xml", types.ToString());
            Add(zip, "_rels/.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/></Relationships>");

            var pres = new StringBuilder(Xml + "<p:presentation xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\">");
            pres.Append("<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rIdMaster\"/></p:sldMasterIdLst><p:sldIdLst>");
            var presRels = new StringBuilder(Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            presRels.Append("<Relationship Id=\"rIdMaster\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster\" Target=\"slideMasters/slideMaster1.xml\"/>");
            presRels.Append("<Relationship Id=\"rIdTheme\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme\" Target=\"theme/theme1.xml\"/>");
            for (int i = 0; i < n; i++)
            {
                pres.Append($"<p:sldId id=\"{256 + i}\" r:id=\"rIdSlide{i + 1}\"/>");
                presRels.Append($"<Relationship Id=\"rIdSlide{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide{i + 1}.xml\"/>");
            }
            pres.Append($"</p:sldIdLst><p:sldSz cx=\"{cx}\" cy=\"{cy}\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/></p:presentation>");
            presRels.Append("</Relationships>");
            Add(zip, "ppt/presentation.xml", pres.ToString());
            Add(zip, "ppt/_rels/presentation.xml.rels", presRels.ToString());
            Add(zip, "ppt/slideMasters/slideMaster1.xml", SlideMaster);
            Add(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme\" Target=\"../theme/theme1.xml\"/></Relationships>");
            Add(zip, "ppt/slideLayouts/slideLayout1.xml", SlideLayout);
            Add(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster\" Target=\"../slideMasters/slideMaster1.xml\"/></Relationships>");
            Add(zip, "ppt/theme/theme1.xml", Theme);
            Add(zip, "docProps/core.xml", CoreProps(title));

            for (int i = 0; i < n; i++)
            {
                progress?.Report($"Making slide {i + 1} of {n}…");
                var paras = ParagraphsOf(bytes, file, i);
                bool hasText = file.HasText(i);
                var background = hasText ? PdfFile.RenderWithoutText(bytes, i, 2.0) : file.Render(i, 2.0);
                Add(zip, $"ppt/media/background{i + 1}.jpeg", Printing.Encode(background, jpeg: true, 88));
                var slide = new StringBuilder(Xml + "<p:sld xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\">");
                slide.Append("<p:cSld><p:bg><p:bgPr><a:blipFill dpi=\"0\" rotWithShape=\"1\"><a:blip r:embed=\"rIdBg\"/><a:srcRect/><a:stretch><a:fillRect/></a:stretch></a:blipFill><a:effectLst/></p:bgPr></p:bg>");
                slide.Append("<p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>");
                int id = 2;
                if (hasText)
                    foreach (var p in paras)
                    {
                        long x = (long)(p.Box.X * emuPerUnitX), y = (long)(p.Box.Y * emuPerUnitY);
                        long w = (long)(p.Box.Width * emuPerUnitX * 1.06 + 12700), h = (long)(p.Box.Height * emuPerUnitY + 6350);
                        string family = PdfFile.MatchFamily(p.Font);
                        int sz = (int)Math.Round(Math.Clamp(p.Size, 1, 400) * 100);
                        slide.Append($"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"Text {id}\"/><p:cNvSpPr txBox=\"1\"/><p:nvPr/></p:nvSpPr>");
                        slide.Append($"<p:spPr><a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{Math.Max(12700, w)}\" cy=\"{Math.Max(12700, h)}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:noFill/></p:spPr>");
                        slide.Append("<p:txBody><a:bodyPr wrap=\"none\" lIns=\"0\" tIns=\"0\" rIns=\"0\" bIns=\"0\" rtlCol=\"0\"><a:noAutofit/></a:bodyPr><a:lstStyle/>");
                        foreach (var line in p.Lines)
                        {
                            slide.Append($"<a:p><a:pPr><a:lnSpc><a:spcPts val=\"{(int)Math.Round(p.LineGap * 100)}\"/></a:lnSpc></a:pPr><a:r><a:rPr lang=\"en-US\" sz=\"{sz}\"{(p.Bold ? " b=\"1\"" : "")}{(p.Italic ? " i=\"1\"" : "")} dirty=\"0\">");
                            slide.Append($"<a:solidFill><a:srgbClr val=\"{Hex(p.Color)}\"/></a:solidFill><a:latin typeface=\"{X(family)}\"/><a:cs typeface=\"{X(family)}\"/></a:rPr><a:t>{X(line.Trim())}</a:t></a:r></a:p>");
                        }
                        slide.Append("</p:txBody></p:sp>");
                        id++;
                    }
                slide.Append("</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>");
                Add(zip, $"ppt/slides/slide{i + 1}.xml", slide.ToString());
                Add(zip, $"ppt/slides/_rels/slide{i + 1}.xml.rels", Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/>" +
                    $"<Relationship Id=\"rIdBg\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"../media/background{i + 1}.jpeg\"/></Relationships>");
            }
        }
        return ms.ToArray();
    }

    private const string SpTree = "<p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr></p:spTree>";

    private const string SlideMaster = Xml + "<p:sldMaster xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\">" +
        "<p:cSld><p:bg><p:bgRef idx=\"1001\"><a:schemeClr val=\"bg1\"/></p:bgRef></p:bg>" + SpTree + "</p:cSld>" +
        "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
        "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst>" +
        "<p:txStyles><p:titleStyle><a:lvl1pPr><a:defRPr sz=\"4400\"/></a:lvl1pPr></p:titleStyle><p:bodyStyle><a:lvl1pPr><a:defRPr sz=\"1800\"/></a:lvl1pPr></p:bodyStyle><p:otherStyle><a:lvl1pPr><a:defRPr sz=\"1800\"/></a:lvl1pPr></p:otherStyle></p:txStyles>" +
        "</p:sldMaster>";

    private const string SlideLayout = Xml + "<p:sldLayout xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" type=\"blank\" preserve=\"1\">" +
        "<p:cSld name=\"Blank\">" + SpTree + "</p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>";

    private const string Theme = Xml + "<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"PaperHawk\"><a:themeElements>" +
        "<a:clrScheme name=\"PaperHawk\"><a:dk1><a:sysClr val=\"windowText\" lastClr=\"000000\"/></a:dk1><a:lt1><a:sysClr val=\"window\" lastClr=\"FFFFFF\"/></a:lt1>" +
        "<a:dk2><a:srgbClr val=\"1F2937\"/></a:dk2><a:lt2><a:srgbClr val=\"F3F4F6\"/></a:lt2><a:accent1><a:srgbClr val=\"C42F3D\"/></a:accent1><a:accent2><a:srgbClr val=\"2563EB\"/></a:accent2>" +
        "<a:accent3><a:srgbClr val=\"2F7D4A\"/></a:accent3><a:accent4><a:srgbClr val=\"D97706\"/></a:accent4><a:accent5><a:srgbClr val=\"7C3AED\"/></a:accent5><a:accent6><a:srgbClr val=\"0F766E\"/></a:accent6>" +
        "<a:hlink><a:srgbClr val=\"2563EB\"/></a:hlink><a:folHlink><a:srgbClr val=\"7C3AED\"/></a:folHlink></a:clrScheme>" +
        "<a:fontScheme name=\"PaperHawk\"><a:majorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:majorFont><a:minorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:minorFont></a:fontScheme>" +
        "<a:fmtScheme name=\"PaperHawk\"><a:fillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:fillStyleLst>" +
        "<a:lnStyleLst><a:ln w=\"6350\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"12700\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"19050\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln></a:lnStyleLst>" +
        "<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>" +
        "<a:bgFillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:bgFillStyleLst></a:fmtScheme>" +
        "</a:themeElements><a:objectDefaults/><a:extraClrSchemeLst/></a:theme>";
}
