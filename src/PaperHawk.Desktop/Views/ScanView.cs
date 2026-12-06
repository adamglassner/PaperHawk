using System.IO;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Scan &amp; OCR: recognize the text in scanned pages with Windows' built-in OCR, copy it, save it as text,
/// or make the PDF searchable by adding the text to the pages invisibly.</summary>
public sealed class ScanView : UserControl
{
    private readonly TextBox _result = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 220, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Segoe UI") };
    private readonly TextBlock _status = Ui.Text("", muted: true, size: 12.5);

    public ScanView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Scan, "Scan & OCR", "Recognize the text in scanned pages so you can search, copy and read it aloud."));
        root.Children.Add(ToolKit.TargetBar("scan", "Scan & OCR"));
        var languages = Ocr.Languages();

        var body = new StackPanel();
        if (languages.Count == 0)
        {
            body.Children.Add(Ui.Wrap("Windows has no text recognition languages installed. Add one in Windows Settings > Time & language > Language & region (the language's options include \"Optical character recognition\").", size: 13.5, lineHeight: 20));
            root.Children.Add(ToolKit.Card("Recognize text", Ic.Scan, null, body));
            Content = root;
            return;
        }
        var lang = HawkDialog.Choices(languages.Select(l => l.Name), 0);
        body.Children.Add(HawkDialog.Field("Language", lang));
        var pages = HawkDialog.Choices(["Pages without text", "Every page"], 0);
        body.Children.Add(HawkDialog.Field("Pages", pages, "Pages that already have text (not scans) are usually best left alone."));
        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 10) };
        Button? recognize = null, searchable = null;
        recognize = Ui.LabeledButton("Recognize text", Ic.Scan, () => _ = ToolKit.Busy(recognize!, "Recognizing…", async () =>
        {
            var s = ToolKit.RequireSession("scan", "Scan & OCR");
            if (s == null) return;
            var text = await Recognize(s, languages[lang.SelectedIndex].Tag, pages.SelectedIndex == 1, p => _status.Text = p);
            _result.Text = text;
            _status.Text = text.Trim().Length == 0 ? "No text found." : $"Done. {text.Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length} words. Find, copy and read aloud work on this PDF now.";
        }, "Couldn't recognize the text"), "PrimaryButton");
        searchable = Ui.LabeledButton("Make the PDF searchable", Ic.DocSearch, () => _ = ToolKit.Busy(searchable!, "Working…", async () =>
        {
            var s = ToolKit.RequireSession("scan", "Scan & OCR");
            if (s == null) return;
            int n = await MakeSearchable(s, languages[lang.SelectedIndex].Tag, pages.SelectedIndex == 1, p => _status.Text = p);
            _status.Text = n == 0 ? "Every page already has text." : $"Added the text to {n} page{(n == 1 ? "" : "s")}. Save to keep it; it's then searchable in every PDF app.";
        }, "Couldn't make the PDF searchable"));
        buttons.Children.Add(recognize.Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        buttons.Children.Add(searchable.Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        body.Children.Add(buttons);
        body.Children.Add(_status.Also(s => s.Margin = new Thickness(0, 0, 0, 8)));
        body.Children.Add(_result);
        var after = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        after.Children.Add(Ui.LabeledButton("Copy", Ic.Copy, () => { if (_result.Text.Length > 0) { Clipboard.SetText(_result.Text); Toaster.Show("Copied."); } }).Also(b => b.Margin = new Thickness(0, 0, 8, 0)));
        after.Children.Add(Ui.LabeledButton("Save as text…", Ic.Save, () =>
        {
            if (_result.Text.Length == 0) return;
            var path = FileActions.PickSavePath(Path.GetFileNameWithoutExtension(ToolKit.Target.FileName) + ".txt", "Text files (*.txt)|*.txt");
            if (path != null) { File.WriteAllText(path, _result.Text); Toaster.Show($"Saved {Path.GetFileName(path)}."); }
        }));
        body.Children.Add(after);
        root.Children.Add(ToolKit.Card("Recognize text", Ic.Scan, "Uses the text recognition built into Windows, on this computer. Nothing is uploaded.", body));
        root.Children.Add(ToolKit.Card("Scanning", Ic.Image, "Turn photos of paper into a PDF with Create PDF > From pictures, then recognize the text here.",
            ToolKit.Soon("Scan from a scanner", "Straighten pages", "Clean up the background", "Recognize a whole folder")));
        Content = root;
    }

    /// <summary>Recognizes text and keeps it with the open PDF (for Find, copy, read aloud). Returns all the text.</summary>
    public static async Task<string> Recognize(PdfSession session, string? language, bool everyPage, Action<string>? progress = null)
    {
        var file = session.File;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < file.PageCount; i++)
        {
            if (!everyPage && file.HasText(i)) { sb.AppendLine(file.Text(i)); continue; }
            progress?.Invoke($"Recognizing page {i + 1} of {file.PageCount}…");
            var words = await Ocr.RecognizePageAsync(file, i, language);
            file.OcrText[i] = Ocr.ToChars(words);
            if (file.PageCount > 1) sb.AppendLine($"--- Page {i + 1} ---");
            sb.AppendLine(PdfFile.CharsToText(file.OcrText[i]));
        }
        return sb.ToString();
    }

    /// <summary>Adds recognized text to the pages invisibly. Returns how many pages got text.</summary>
    public static async Task<int> MakeSearchable(PdfSession session, string? language, bool everyPage, Action<string>? progress = null)
    {
        var file = session.File;
        var overlays = new List<Overlay>();
        int pages = 0;
        for (int i = 0; i < file.PageCount; i++)
        {
            if (!everyPage && file.HasText(i)) continue;
            progress?.Invoke($"Recognizing page {i + 1} of {file.PageCount}…");
            var words = await Ocr.RecognizePageAsync(file, i, language);
            if (words.Count == 0) continue;
            overlays.AddRange(Ocr.ToOverlays(i, words));
            pages++;
        }
        if (overlays.Count == 0) return 0;
        progress?.Invoke("Adding the text to the PDF…");
        session.Apply(b => PdfOps.Stamp(b, overlays), "Make searchable");
        return pages;
    }
}
