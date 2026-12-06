using System.IO;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace PaperHawk.Services;

/// <summary>A realistic three-page PDF (report, table, picture, a form page) that the self-test and the screenshots
/// open, so they exercise PaperHawk on a real file.</summary>
public static class DemoPdf
{
    public const string Title = "Riverside Community Garden Proposal";

    public static byte[] Make()
    {
        var doc = new PdfDocument();
        doc.Info.Title = Title;
        doc.Info.Author = "Bytehawk Studio";
        doc.Info.Subject = "A proposal for a shared garden on Riverside Avenue";
        var accent = XColor.FromArgb(0xC4, 0x2F, 0x3D);
        var ink = XColor.FromArgb(0x1E, 0x1A, 0x1C);
        var muted = XColor.FromArgb(0x6B, 0x64, 0x67);
        var title = new XFont("Segoe UI", 26, XFontStyleEx.Bold);
        var h1 = new XFont("Segoe UI", 16, XFontStyleEx.Bold);
        var body = new XFont("Segoe UI", 11);
        var bold = new XFont("Segoe UI", 11, XFontStyleEx.Bold);
        var small = new XFont("Segoe UI", 9);
        const double margin = 72, width = 612 - margin * 2;

        double Paragraph(XGraphics g, string text, double y, XFont font, XColor color)
        {
            var words = text.Split(' ');
            string line = "";
            double lh = font.Size * 1.45;
            foreach (var w in words)
            {
                var cand = line.Length == 0 ? w : line + " " + w;
                if (g.MeasureString(cand, font).Width > width && line.Length > 0)
                {
                    g.DrawString(line, font, new XSolidBrush(color), margin, y);
                    y += lh;
                    line = w;
                }
                else line = cand;
            }
            g.DrawString(line, font, new XSolidBrush(color), margin, y);
            return y + lh;
        }

        // Page 1: the proposal.
        var p1 = doc.AddPage();
        using (var g = XGraphics.FromPdfPage(p1))
        {
            g.DrawRectangle(new XSolidBrush(accent), 0, 0, 612, 10);
            double y = 110;
            g.DrawString(Title, title, new XSolidBrush(ink), margin, y);
            y += 26;
            g.DrawString("Prepared for the Riverside Neighborhood Association · Spring 2027", body, new XSolidBrush(muted), margin, y);
            y += 40;
            g.DrawString("Summary", h1, new XSolidBrush(accent), margin, y);
            y += 24;
            y = Paragraph(g, "The empty lot at 412 Riverside Avenue has been unused for six years. We propose turning it into a community garden with 24 raised beds, a tool shed, a rain-water collection system and a small seating area that's open to everyone in the neighborhood.", y, body, ink);
            y += 8;
            y = Paragraph(g, "The garden would be run by volunteers, with beds rented for a small yearly fee that covers water, soil and insurance. Two beds are set aside for the Riverside Elementary School science program.", y, body, ink);
            y += 18;
            g.DrawString("Budget", h1, new XSolidBrush(accent), margin, y);
            y += 22;
            string[][] rows = [["Item", "Quantity", "Cost"], ["Raised beds", "24", "$4,320"], ["Soil and compost", "30 yd", "$1,350"], ["Tool shed", "1", "$1,800"], ["Rain barrels", "6", "$540"], ["Total", "", "$8,010"]];
            double[] cols = [margin, margin + 260, margin + 380];
            foreach (var (row, i) in rows.Select((r, i) => (r, i)))
            {
                if (i == 0 || i == rows.Length - 1) g.DrawRectangle(new XSolidBrush(XColor.FromArgb(0xF6, 0xF3, 0xF4)), margin - 6, y - 14, width + 12, 20);
                var f = i == 0 || i == rows.Length - 1 ? bold : body;
                for (int c = 0; c < 3; c++) g.DrawString(row[c], f, new XSolidBrush(ink), cols[c], y);
                y += 22;
            }
            y += 18;
            // A simple chart (a picture-like drawing).
            g.DrawString("Expected harvest by month (pounds)", bold, new XSolidBrush(ink), margin, y);
            y += 14;
            double[] values = [20, 45, 80, 120, 140, 95];
            string[] months = ["May", "Jun", "Jul", "Aug", "Sep", "Oct"];
            for (int i = 0; i < values.Length; i++)
            {
                double h = values[i] * 0.8;
                g.DrawRectangle(new XSolidBrush(accent), margin + 20 + i * 70, y + 120 - h, 40, h);
                g.DrawString(months[i], small, new XSolidBrush(muted), margin + 28 + i * 70, y + 136);
            }
            g.DrawString("Page 1 of 3", small, new XSolidBrush(muted), 612 - margin - 50, 760);
        }

        // Page 2: details.
        var p2 = doc.AddPage();
        using (var g = XGraphics.FromPdfPage(p2))
        {
            g.DrawRectangle(new XSolidBrush(accent), 0, 0, 612, 10);
            double y = 100;
            g.DrawString("How the garden works", h1, new XSolidBrush(accent), margin, y);
            y += 26;
            y = Paragraph(g, "Beds are assigned each March. Gardeners agree to keep their bed weeded and planted from May through October, to take part in two shared work days, and to share extra produce with the Riverside food pantry.", y, body, ink);
            y += 8;
            y = Paragraph(g, "Water comes from the rain barrels first and from a metered city connection when they run dry. Organic methods only: no chemical pesticides or weed killers.", y, body, ink);
            y += 18;
            g.DrawString("Timeline", h1, new XSolidBrush(accent), margin, y);
            y += 24;
            foreach (var step in new[] { "January: approval and lease signed", "February: beds built by volunteers", "March: soil delivered and beds assigned", "May: first planting day and opening party" })
            {
                g.DrawEllipse(new XSolidBrush(accent), margin + 2, y - 7, 6, 6);
                g.DrawString(step, body, new XSolidBrush(ink), margin + 16, y);
                y += 20;
            }
            g.DrawString("Page 2 of 3", small, new XSolidBrush(muted), 612 - margin - 50, 760);
        }

        // Page 3: an approval form (blank lines and boxes, for Prepare a form to find).
        var p3 = doc.AddPage();
        using (var g = XGraphics.FromPdfPage(p3))
        {
            g.DrawRectangle(new XSolidBrush(accent), 0, 0, 612, 10);
            double y = 100;
            g.DrawString("Approval", h1, new XSolidBrush(accent), margin, y);
            y += 34;
            var pen = new XPen(ink, 0.8);
            foreach (var label in new[] { "Name:", "Email:", "Phone:" })
            {
                g.DrawString(label, body, new XSolidBrush(ink), margin, y);
                g.DrawLine(pen, margin + 70, y + 3, margin + 360, y + 3);
                y += 34;
            }
            g.DrawString("Vote:", body, new XSolidBrush(ink), margin, y);
            g.DrawRectangle(pen, margin + 70, y - 10, 12, 12);
            g.DrawString("Approve", body, new XSolidBrush(ink), margin + 88, y);
            g.DrawRectangle(pen, margin + 170, y - 10, 12, 12);
            g.DrawString("Needs changes", body, new XSolidBrush(ink), margin + 188, y);
            y += 60;
            g.DrawLine(pen, margin, y, margin + 220, y);
            g.DrawString("Signature", small, new XSolidBrush(muted), margin, y + 14);
            g.DrawLine(pen, margin + 280, y, margin + 420, y);
            g.DrawString("Date", small, new XSolidBrush(muted), margin + 280, y + 14);
            g.DrawString("Page 3 of 3", small, new XSolidBrush(muted), 612 - margin - 50, 760);
        }
        var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
    }
}
