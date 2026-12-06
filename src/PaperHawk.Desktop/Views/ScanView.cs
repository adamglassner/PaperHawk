using System.IO;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Scan &amp; OCR: scan paper from a scanner into a PDF, recognize the text in scanned pages with Windows'
/// built-in OCR, copy it, save it as text, or make the PDF searchable by adding the text to the pages invisibly.</summary>
public sealed class ScanView : UserControl
{
    private readonly TextBox _result = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 220, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Segoe UI") };
    private readonly TextBlock _status = Ui.Text("", muted: true, size: 12.5);

    public ScanView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Scan, "Scan & OCR", "Scan paper into a PDF, and recognize the text in scans so you can search, copy and read it aloud."));
        var languages = Ocr.Languages();
        root.Children.Add(ScannerCard(languages.Count > 0));
        root.Children.Add(ToolKit.TargetBar("scan", "Scan & OCR"));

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
            var path = FileActions.PickSavePath(Path.GetFileNameWithoutExtension(ToolKit.Target?.FileName ?? "Recognized text") + ".txt", "Text files (*.txt)|*.txt");
            if (path != null) { File.WriteAllText(path, _result.Text); Toaster.Show($"Saved {Path.GetFileName(path)}."); }
        }));
        body.Children.Add(after);
        root.Children.Add(ToolKit.Card("Recognize text", Ic.Scan, "Uses the text recognition built into Windows, on this computer. Nothing is uploaded.", body));
        Content = root;
    }

    private static FrameworkElement ScannerCard(bool canRecognize)
    {
        var s = App.Settings;
        var body = new StackPanel { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left };
        var list = new StackPanel();
        var status = Ui.Text("Looking for scanners…", muted: true, size: 12.5);
        list.Children.Add(status);
        body.Children.Add(HawkDialog.Field("Scanner", list));
        var source = HawkDialog.Choices(["Automatic", "Flatbed (glass)", "Feeder"], s.ScanSource switch { "Flatbed" => 1, "Feeder" => 2, _ => 0 });
        body.Children.Add(HawkDialog.Field("Paper", source));
        var color = HawkDialog.Choices(["Color", "Gray", "Black and white"], s.ScanColor switch { "Gray" => 1, "BlackWhite" => 2, _ => 0 });
        body.Children.Add(HawkDialog.Field("Color", color));
        int[] dpis = [150, 200, 300];
        var dpi = HawkDialog.Choices(["150 DPI", "200 DPI (recommended)", "300 DPI"], Math.Max(0, Array.IndexOf(dpis, s.ScanDpi)));
        body.Children.Add(HawkDialog.Field("Resolution", dpi));
        var recognize = HawkDialog.Check("Recognize the text so the PDF is searchable", canRecognize);
        recognize.IsEnabled = canRecognize;
        body.Children.Add(recognize);
        var append = HawkDialog.Check("Add the pages to the end of the open PDF");
        append.IsEnabled = ToolKit.Target != null;
        body.Children.Add(append);
        var progress = Ui.Text("", muted: true, size: 12.5);
        var scanners = new List<ScannerInfo>();
        Segmented? picker = null;
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        Button? scan = null;
        scan = Ui.LabeledButton("Scan", Ic.Scan, () =>
        {
            if (picker == null || scanners.Count == 0) return;
            var chosen = scanners[picker.SelectedIndex];
            s.ScannerId = chosen.Id;
            s.ScanSource = source.SelectedIndex switch { 1 => "Flatbed", 2 => "Feeder", _ => "Auto" };
            s.ScanColor = color.SelectedIndex switch { 1 => "Gray", 2 => "BlackWhite", _ => "Color" };
            s.ScanDpi = dpis[dpi.SelectedIndex];
            s.Save();
            _ = ToolKit.Busy(scan!, "Scanning…", async () =>
            {
                var pages = await Scanner.ScanAsync(chosen.Id, s.ScanSource, s.ScanColor, s.ScanDpi, new Progress<string>(p => progress.Text = p));
                await Finish(pages, recognize.IsChecked == true, append.IsChecked == true, p => progress.Text = p);
                progress.Text = "";
            }, "Couldn't scan");
        }, "PrimaryButton");
        scan.IsEnabled = false;
        buttons.Children.Add(scan.Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        buttons.Children.Add(Ui.LabeledButton("Windows scan dialog…", Ic.Image, () =>
        {
            try
            {
                var page = Scanner.ScanWithDialog(dpis[dpi.SelectedIndex]);
                if (page != null) _ = Finish([page.Value], recognize.IsChecked == true, append.IsChecked == true, p => progress.Text = p);
            }
            catch (Exception ex) { HawkDialog.Error("Couldn't scan", ex.Message); }
        }).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        Button? again = null;
        async Task Look()
        {
            status.Text = "Looking for scanners…";
            list.Children.Clear();
            list.Children.Add(status);
            scanners = await Scanner.FindAsync();
            list.Children.Clear();
            if (scanners.Count == 0)
            {
                list.Children.Add(Ui.Wrap("No scanners found. Check that yours is on and connected (or on the same network), then look again. Scanners that only have older drivers work with the Windows scan dialog.", muted: true, size: 12.5));
                scan.IsEnabled = false;
                return;
            }
            int sel = Math.Max(0, scanners.FindIndex(x => x.Id == s.ScannerId));
            picker = HawkDialog.Choices(scanners.Select(x => x.Name), sel);
            list.Children.Add(picker);
            scan.IsEnabled = true;
        }
        again = Ui.LabeledButton("Look again", Ic.Sync, () => _ = Look());
        buttons.Children.Add(again.Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        body.Children.Add(buttons);
        body.Children.Add(progress);
        var card = ToolKit.Card("Scan from a scanner", Ic.Scan, "Scans go straight into a new PDF (or the end of the open one), ready to save.", body);
        card.Loaded += (_, _) => { if (!SelfTest.IsRunning && !Screenshots.IsRunning) _ = Look(); else { status.Text = "No scanners found."; } };
        return card;
    }

    /// <summary>Turns scanned pictures into a PDF (or adds them to the open one), recognizes their text and shows it.</summary>
    public static async Task Finish(List<(byte[] Image, double Width, double Height)> pages, bool recognize, bool append, Action<string>? progress)
    {
        var w = MainWindow.Instance;
        progress?.Invoke("Making the PDF…");
        var pdf = await Task.Run(() => PdfOps.FromPictures(pages, "Scan"));
        PdfSession session;
        if (append && ToolKit.Target is { } doc)
        {
            session = doc.Session;
            int at = session.File.PageCount;
            if (!FileActions.Apply(session, b => PdfOps.Insert(b, at, pdf), pages.Count == 1 ? "Add a scanned page" : "Add scanned pages")) return;
        }
        else
        {
            session = PdfSession.FromBytes(pdf, $"Scan {DateTime.Now:yyyy-MM-dd h.mm tt}");
            w?.AddSession(session, show: false);
        }
        if (recognize && Ocr.IsAvailable) await MakeSearchable(session, null, everyPage: false, progress);
        w?.OpenDocument(session.ToDocument(), append ? session.File.PageCount - pages.Count + 1 : 1);
        Toaster.Show(pages.Count == 1 ? "Scanned 1 page." : $"Scanned {pages.Count} pages.");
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
