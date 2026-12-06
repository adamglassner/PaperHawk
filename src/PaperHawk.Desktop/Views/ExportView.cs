using System.IO;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Save pages as pictures (PNG, JPEG) or the text as a .txt file. Works on samples too.</summary>
public sealed class ExportView : UserControl
{
    public static readonly string[] Formats = ["PNG pictures", "JPEG pictures", "Plain text (.txt)"];
    public static readonly int[] Resolutions = [72, 150, 300];

    public ExportView()
    {
        var doc = ToolKit.Target;
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Export, "Export PDF", "Save pages as pictures, or the text as a text file."));
        root.Children.Add(ToolKit.TargetBar("export", "Export PDF"));

        var form = new StackPanel { MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        var format = HawkDialog.Choices(Formats, 0);
        form.Children.Add(HawkDialog.Field("Export as", format));
        var dpi = HawkDialog.Choices(Resolutions.Select(r => r switch { 72 => "72 DPI (screen)", 150 => "150 DPI (good)", _ => "300 DPI (print)" }), 1);
        var dpiField = HawkDialog.Field("Picture quality", dpi);
        form.Children.Add(dpiField);
        format.Changed += () => dpiField.Visibility = format.SelectedIndex == 2 ? Visibility.Collapsed : Visibility.Visible;
        var pages = HawkDialog.Choices(["All pages", $"Current page ({ViewerPage()})", "Pages…"], 0);
        var range = new TextBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0), ToolTip = "For example 1-3, 5, 8-" };
        var pagesPanel = new StackPanel();
        pagesPanel.Children.Add(pages);
        pagesPanel.Children.Add(range);
        pages.Changed += () => range.Visibility = pages.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        form.Children.Add(HawkDialog.Field("Pages", pagesPanel, $"{doc.PageCountText}. For a range, type something like 1-3, 5, 8-."));
        var error = Ui.Text("", size: 12.5, brushKey: "Brush.Danger");
        form.Children.Add(error);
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
            string? target = format.SelectedIndex == 2
                ? FileActions.PickSavePath(Path.GetFileNameWithoutExtension(doc.FileName) + ".txt", "Text files (*.txt)|*.txt", "Save text as")
                : FileActions.PickFolder("Where should the pictures go?");
            if (target == null) return;
            _ = ToolKit.Busy(go!, "Exporting…", async () =>
            {
                var files = await Export(doc, format.SelectedIndex, Resolutions[dpi.SelectedIndex], list, target);
                Toaster.Show(files.Count == 1 ? $"Saved {Path.GetFileName(files[0])}." : $"Saved {files.Count} files.");
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{files[0]}\"") { UseShellExecute = true }); } catch { }
            }, "Couldn't export");
        }, "PrimaryButton");
        go.HorizontalAlignment = HorizontalAlignment.Left;
        go.Margin = new Thickness(0, 8, 0, 0);
        form.Children.Add(go);
        root.Children.Add(ToolKit.Card("Export", Ic.Export, null, form));
        root.Children.Add(ToolKit.Card("Office formats", Ic.Document, "Turning a PDF back into an editable document, spreadsheet or presentation that keeps its layout is on the way.",
            ToolKit.Soon("Word (.docx)", "Excel (.xlsx)", "PowerPoint (.pptx)", "WriteHawk", "GridHawk", "SlideHawk", "HTML")));
        Content = root;
    }

    private static int ViewerPage() => MainWindow.Instance?.LastViewerPage ?? 1;

    /// <summary>Writes the pages (0-based) as pictures into a folder, or as text into a file. Returns the files written.</summary>
    public static async Task<List<string>> Export(PdfDocument doc, int format, int dpi, IReadOnlyList<int> pages, string target)
    {
        var written = new List<string>();
        string name = Path.GetFileNameWithoutExtension(doc.FileName);
        if (format == 2)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in pages)
            {
                string text = doc.Session != null ? await Task.Run(() => doc.Session.File.Text(p)) : string.Join("\n\n", doc.Pages[p].Blocks.Select(b => b.PlainText).Where(t => t.Trim().Length > 0));
                if (pages.Count > 1) sb.AppendLine($"--- Page {p + 1} ---");
                sb.AppendLine(text.Trim());
                sb.AppendLine();
            }
            await File.WriteAllTextAsync(target, sb.ToString());
            written.Add(target);
            return written;
        }
        bool jpeg = format == 1;
        double scale = dpi / 72.0;
        int digits = Math.Max(2, doc.Pages.Length.ToString().Length);
        foreach (var p in pages)
        {
            var picture = Printing.PagePicture(doc, p, scale);
            var bytes = Printing.Encode(picture, jpeg, 92);
            var path = Path.Combine(target, $"{name} - page {(p + 1).ToString().PadLeft(digits, '0')}.{(jpeg ? "jpg" : "png")}");
            await File.WriteAllBytesAsync(path, bytes);
            written.Add(path);
        }
        return written;
    }
}
