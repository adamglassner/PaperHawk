using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Export: Word, Excel and PowerPoint files you can edit, pictures of the pages, plain text or a web page.</summary>
public sealed class ExportView : UserControl
{
    public enum Format { Word, Excel, PowerPoint, Png, Jpeg, Text, Html }

    public static readonly (Format Format, string Name, string Extension, string Glyph, string Note)[] Formats =
    [
        (Format.Word, "Word document", ".docx", Ic.Document, "Paragraphs, headings, bold and sizes kept, with the pictures. Opens in Microsoft Word and other word processors."),
        (Format.Excel, "Excel workbook", ".xlsx", Ic.Table, "Each page's lines become rows, split into columns where the text lines up. Numbers stay numbers."),
        (Format.PowerPoint, "PowerPoint presentation", ".pptx", Ic.Stack, "One slide per page: the page's graphics behind editable text boxes."),
        (Format.Png, "PNG pictures", ".png", Ic.Image, "One picture per page, sharp, lossless."),
        (Format.Jpeg, "JPEG pictures", ".jpg", Ic.Image, "One picture per page, smaller files."),
        (Format.Text, "Plain text", ".txt", Ic.TextTool, "Just the words."),
        (Format.Html, "Web page", ".html", Ic.Link, "A single web page with the text and pictures."),
    ];
    public static readonly int[] Resolutions = [72, 150, 300];

    public ExportView()
    {
        var doc = ToolKit.Target;
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Export, "Export PDF", "Turn a PDF into a Word, Excel or PowerPoint file you can edit, pictures, text or a web page."));
        root.Children.Add(ToolKit.TargetBar("export", "Export PDF"));
        if (doc == null) { Content = root; return; }

        var form = new StackPanel { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left };
        var format = HawkDialog.Choices(Formats.Select(f => f.Name), 0);
        var note = Ui.Wrap(Formats[0].Note, muted: true, size: 12.5).Also(t => t.Margin = new Thickness(0, 6, 0, 0));
        var formatPanel = new StackPanel();
        formatPanel.Children.Add(format);
        formatPanel.Children.Add(note);
        form.Children.Add(HawkDialog.Field("Export as", formatPanel));
        var dpi = HawkDialog.Choices(Resolutions.Select(r => r switch { 72 => "72 DPI (screen)", 150 => "150 DPI (good)", _ => "300 DPI (print)" }), 1);
        var dpiField = HawkDialog.Field("Picture quality", dpi);
        dpiField.Visibility = Visibility.Collapsed;
        form.Children.Add(dpiField);
        var oneSheet = HawkDialog.Check("Put every page on one sheet");
        oneSheet.Visibility = Visibility.Collapsed;
        form.Children.Add(oneSheet);
        format.Changed += () =>
        {
            var f = Formats[format.SelectedIndex].Format;
            note.Text = Formats[format.SelectedIndex].Note;
            dpiField.Visibility = f is Format.Png or Format.Jpeg ? Visibility.Visible : Visibility.Collapsed;
            oneSheet.Visibility = f == Format.Excel ? Visibility.Visible : Visibility.Collapsed;
        };
        var pages = HawkDialog.Choices(["All pages", $"Current page ({ViewerPage()})", "Pages…"], 0);
        var range = new TextBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0), ToolTip = "For example 1-3, 5, 8-" };
        var pagesPanel = new StackPanel();
        pagesPanel.Children.Add(pages);
        pagesPanel.Children.Add(range);
        pages.Changed += () => range.Visibility = pages.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        form.Children.Add(HawkDialog.Field("Pages", pagesPanel, $"{doc.PageCountText}. For a range, type something like 1-3, 5, 8-."));
        var error = Ui.Text("", size: 12.5, brushKey: "Brush.Danger");
        form.Children.Add(error);
        var status = Ui.Text("", muted: true, size: 12.5);
        Button? go = null;
        go = Ui.LabeledButton("Export…", Ic.Export, () =>
        {
            error.Text = "";
            List<int>? list = pages.SelectedIndex switch
            {
                0 => Enumerable.Range(0, doc.Pages.Length).ToList(),
                1 => [ViewerPage() - 1],
                _ => ToolKit.ParseRange(range.Text, doc.Pages.Length),
            };
            if (list == null) { error.Text = $"Type pages between 1 and {doc.Pages.Length}, like 1-3, 5."; return; }
            var f = Formats[format.SelectedIndex];
            string name = Path.GetFileNameWithoutExtension(doc.FileName);
            string? target = f.Format is Format.Png or Format.Jpeg
                ? FileActions.PickFolder("Where should the pictures go?")
                : FileActions.PickSavePath(name + f.Extension, $"{f.Name} (*{f.Extension})|*{f.Extension}", "Export as");
            if (target == null) return;
            _ = ToolKit.Busy(go!, "Exporting…", async () =>
            {
                var progress = new Progress<string>(p => status.Text = p);
                var files = await Export(doc, f.Format, Resolutions[dpi.SelectedIndex], list, target, oneSheet.IsChecked == true, progress);
                status.Text = "";
                Toaster.Show(files.Count == 1 ? $"Saved {Path.GetFileName(files[0])}." : $"Saved {files.Count} files.");
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{files[0]}\"") { UseShellExecute = true }); } catch { }
            }, "Couldn't export");
        }, "PrimaryButton");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(go);
        row.Children.Add(status.Also(s => { s.Margin = new Thickness(12, 0, 0, 0); s.VerticalAlignment = VerticalAlignment.Center; }));
        form.Children.Add(row);
        root.Children.Add(ToolKit.Card("Export", Ic.Export, null, form));
        root.Children.Add(ToolKit.Card("Good to know", Ic.Info, null,
            Ui.Wrap("Word and PowerPoint use the PDF's own text, so scanned pages need their text recognized first (Scan & OCR); otherwise they come across as pictures. Fonts are matched to the ones installed on this PC.", muted: true, size: 13, lineHeight: 19)));
        Content = root;
    }

    private static int ViewerPage() => MainWindow.Instance?.LastViewerPage ?? 1;

    /// <summary>Exports the pages (0-based). Pictures go into the folder <paramref name="target"/>; everything else
    /// into the file <paramref name="target"/>. Returns the files written.</summary>
    public static async Task<List<string>> Export(PdfDocument doc, Format format, int dpi, IReadOnlyList<int> pages, string target, bool oneSheet = false, IProgress<string>? progress = null)
    {
        var written = new List<string>();
        var session = doc.Session;
        string name = Path.GetFileNameWithoutExtension(doc.FileName);
        if (format is Format.Word or Format.Excel or Format.PowerPoint or Format.Html)
        {
            bool all = pages.Count == doc.Pages.Length && pages.Select((p, i) => p == i).All(x => x);
            var bytes = all ? session.Bytes : PdfOps.Extract(session.Bytes, pages);
            PdfFile? owned = all ? null : PdfFile.Load(bytes);
            var file = owned ?? session.File;
            if (!all) for (int i = 0; i < pages.Count; i++) if (session.File.OcrText.TryGetValue(pages[i], out var ocr)) file.OcrText[i] = ocr;
            try
            {
                byte[] output = await Task.Run(() => format switch
                {
                    Format.Word => OfficeExport.ToWord(bytes, file, doc.Title, progress),
                    Format.Excel => OfficeExport.ToExcel(bytes, file, doc.Title, oneSheet, progress),
                    Format.PowerPoint => OfficeExport.ToPowerPoint(bytes, file, doc.Title, progress),
                    _ => Html(bytes, file, doc.Title),
                });
                await File.WriteAllBytesAsync(target, output);
                written.Add(target);
            }
            finally { owned?.Dispose(); }
            return written;
        }
        if (format == Format.Text)
        {
            var sb = new StringBuilder();
            foreach (var p in pages)
            {
                string text = await Task.Run(() => session.File.Text(p));
                if (pages.Count > 1) sb.AppendLine($"--- Page {p + 1} ---");
                sb.AppendLine(text.Trim());
                sb.AppendLine();
            }
            await File.WriteAllTextAsync(target, sb.ToString());
            written.Add(target);
            return written;
        }
        bool jpeg = format == Format.Jpeg;
        double scale = dpi / 72.0;
        int digits = Math.Max(2, doc.Pages.Length.ToString().Length);
        foreach (var p in pages)
        {
            progress?.Report($"Page {p + 1}…");
            var picture = await Task.Run(() => Printing.PagePicture(doc, p, scale));
            var data = Printing.Encode(picture, jpeg, 92);
            var path = Path.Combine(target, $"{name} - page {(p + 1).ToString().PadLeft(digits, '0')}.{(jpeg ? "jpg" : "png")}");
            await File.WriteAllBytesAsync(path, data);
            written.Add(path);
        }
        return written;
    }

    /// <summary>A single web page: headings and paragraphs from the PDF's text, and its pictures (embedded).</summary>
    public static byte[] Html(byte[] bytes, PdfFile file, string title)
    {
        static string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        var sb = new StringBuilder();
        sb.Append($"<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>{E(title)}</title>");
        sb.Append("<style>body{font-family:'Segoe UI',system-ui,sans-serif;max-width:760px;margin:40px auto;padding:0 20px;line-height:1.55;color:#1e1a1c}img{max-width:100%;height:auto}hr{border:0;border-top:1px solid #ddd;margin:40px 0}</style></head><body>\n");
        var all = new List<double>();
        var pages = new List<(List<PdfParagraph>, List<PdfPicture>)>();
        for (int p = 0; p < file.PageCount; p++)
        {
            var paras = PdfFile.Paragraphs(bytes, p);
            List<PdfPicture> pics;
            try { pics = PdfFile.Pictures(bytes, p); } catch { pics = []; }
            all.AddRange(paras.Select(x => x.Size));
            pages.Add((paras, pics));
        }
        double body = all.Count == 0 ? 11 : all.OrderBy(x => x).ElementAt(all.Count / 2);
        for (int p = 0; p < pages.Count; p++)
        {
            if (p > 0) sb.Append("<hr>\n");
            var (paras, pics) = pages[p];
            var items = paras.Select(x => (x.Box.Top, (object)x)).Concat(pics.Select(x => (x.Box.Top, (object)x))).OrderBy(x => x.Top);
            foreach (var (_, item) in items)
            {
                if (item is PdfParagraph para)
                {
                    string tag = para.Size >= body * 1.55 ? "h1" : para.Size >= body * 1.25 ? "h2" : "p";
                    string text = E(para.EditText).Replace("\n", "<br>");
                    if (tag == "p" && para.Bold) text = "<strong>" + text + "</strong>";
                    sb.Append($"<{tag}>{text}</{tag}>\n");
                }
                else if (item is PdfPicture pic)
                    sb.Append($"<p><img alt=\"\" src=\"data:image/png;base64,{Convert.ToBase64String(pic.Png)}\"></p>\n");
            }
        }
        sb.Append("</body></html>\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}
