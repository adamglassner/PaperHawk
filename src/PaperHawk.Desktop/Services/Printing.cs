using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PaperHawk.Models;
using PaperHawk.Views;
using PdfDocument = PaperHawk.Models.PdfDocument;

namespace PaperHawk.Services;

/// <summary>Printing, and drawing pages as pictures (for printing, exports and the PDF copies of sample documents).</summary>
public static class Printing
{
    /// <summary>Shows the Windows print dialog and prints the chosen pages, each scaled to fit the paper.</summary>
    public static bool Print(PdfDocument doc, int currentPage)
    {
        var dialog = new PrintDialog
        {
            UserPageRangeEnabled = true,
            CurrentPageEnabled = true,
            MinPage = 1,
            MaxPage = (uint)doc.Pages.Length,
            PageRange = new PageRange(1, doc.Pages.Length),
        };
        if (dialog.ShowDialog() != true) return false;
        int from = 1, to = doc.Pages.Length;
        if (dialog.PageRangeSelection == PageRangeSelection.UserPages) { from = Math.Max(1, dialog.PageRange.PageFrom); to = Math.Min(doc.Pages.Length, dialog.PageRange.PageTo); }
        else if (dialog.PageRangeSelection == PageRangeSelection.CurrentPage) from = to = currentPage;
        var size = new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight);
        dialog.PrintDocument(new Paginator(doc, from - 1, to - from + 1, size), doc.Title);
        return true;
    }

    /// <summary>A page as a picture on white at <paramref name="pixelsPerPoint"/> (2 ≈ 144 DPI). Works for samples and real PDFs.</summary>
    public static BitmapSource PagePicture(PdfDocument doc, int index, double pixelsPerPoint)
    {
        if (doc.Session is { } session) return session.File.Render(index, pixelsPerPoint, onWhite: true);
        var page = doc.Pages[index];
        var paper = PageRenderer.Render(page, interactive: false).Paper;
        paper.Measure(new Size(page.Width, page.Height));
        paper.Arrange(new Rect(0, 0, page.Width, page.Height));
        paper.UpdateLayout();
        double dpi = 96 * pixelsPerPoint / PdfFile.UnitsPerPoint;
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(page.Width * dpi / 96), (int)Math.Ceiling(page.Height * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(paper);
        rtb.Freeze();
        return rtb;
    }

    public static byte[] Encode(BitmapSource bmp, bool jpeg, int quality = 90)
    {
        BitmapEncoder enc = jpeg ? new JpegBitmapEncoder { QualityLevel = quality } : new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>A sample document as a real (picture-only) PDF so every tool can be tried on it.</summary>
    public static byte[] SampleToPdf(PdfDocument doc)
    {
        var pictures = new List<(byte[], double, double)>();
        for (int i = 0; i < doc.Pages.Length; i++)
            pictures.Add((Encode(PagePicture(doc, i, 2.5), jpeg: true, 92), doc.Pages[i].Width / PdfFile.UnitsPerPoint, doc.Pages[i].Height / PdfFile.UnitsPerPoint));
        return PdfOps.FromPictures(pictures, doc.Title);
    }

    private sealed class Paginator(PdfDocument doc, int first, int count, Size paper) : DocumentPaginator
    {
        public override bool IsPageCountValid => true;
        public override int PageCount => count;
        public override Size PageSize { get => paper; set => paper = value; }
        public override IDocumentPaginatorSource? Source => null;

        public override DocumentPage GetPage(int pageNumber)
        {
            int index = first + pageNumber;
            var picture = PagePicture(doc, index, 2.5);
            var p = doc.Pages[index];
            double s = Math.Min(paper.Width / p.Width, paper.Height / p.Height);
            double w = p.Width * s, h = p.Height * s;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawImage(picture, new Rect((paper.Width - w) / 2, (paper.Height - h) / 2, w, h));
            return new DocumentPage(visual, paper, new Rect(paper), new Rect(paper));
        }
    }
}
