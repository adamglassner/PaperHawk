using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PaperHawk.Models;
using PaperHawk.Views;

namespace PaperHawk.Services;

/// <summary>
/// <c>PaperHawk.exe --self-test &lt;file&gt;</c>: opens every page in light and dark mode with and without a PDF open, then
/// makes real PDFs and runs every PDF operation, viewer tool and tool page on them. Writes PASS/FAIL/SKIP lines to the
/// file and exits with the number of failures. Used by CI.
/// </summary>
public static partial class SelfTest
{
    public static string? OutputFile { get; set; }
    public static bool IsRunning => OutputFile != null;

    private static readonly List<string> Lines = [];
    private static int _failures;
    private static string _temp = "";

    public static void RecordUnhandled(Exception ex) => Fail("unhandled", ex);

    private static void Pass(string what) => Write($"PASS  {what}");
    private static void Skip(string what, string why) => Write($"SKIP  {what}: {why}");

    private static void Fail(string what, Exception ex)
    {
        _failures++;
        string where = ex is InvalidOperationException ? "" : " @ " + string.Join(" < ", (ex.StackTrace ?? "").Split('\n').Take(9).Select(l => l.Trim().Replace("at PaperHawk.", "")));
        Write($"FAIL  {what}: {ex.GetType().Name}: {ex.Message.Replace("\r", "").Replace("\n", " ⏎ ")}{where}");
    }

    /// <summary>Adds a line and rewrites the output file, so a hang still shows how far the test got.</summary>
    private static void Write(string line)
    {
        Lines.Add(line);
        try { File.WriteAllLines(OutputFile!, Lines); } catch { /* try again with the next line */ }
    }


    private static async Task Check(string what, Func<Task> action)
    {
        Write($"....  {what}");
        try { await action(); Lines.RemoveAt(Lines.Count - 1); Pass(what); }
        catch (SkipException s) { Lines.RemoveAt(Lines.Count - 1); Skip(what, s.Message); }
        catch (Exception ex) { Lines.RemoveAt(Lines.Count - 1); Fail(what, ex); }
    }

    private static Task Check(string what, Action action) => Check(what, () => { action(); return Task.CompletedTask; });

    private sealed class SkipException(string why) : Exception(why);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static Task Idle() => Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    private static async Task<ViewerView> Viewer(MainWindow window, PdfDocument doc, int? page = null, RightPanel? panel = null)
    {
        window.OpenDocument(doc, page, panel);
        await Idle();
        var view = window.CurrentPage as ViewerView ?? throw new InvalidOperationException("viewer not shown");
        Expect(view.Document.Title == doc.Title, "wrong document");
        return view;
    }

    public static async Task<int> RunAsync(MainWindow window)
    {
        // Dialogs answer themselves: the default button, except "Don't save" when closing (no file pickers in a test).
        HawkDialog.AutoAnswer = title => title.StartsWith("Save changes", StringComparison.Ordinal) ? 1 : null;
        _temp = Path.Combine(Path.GetTempPath(), "PaperHawkSelfTest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_temp);
        Write($"PaperHawk {App.VersionText} self-test, {DateTime.Now:yyyy-MM-dd h:mm tt}");
        try
        {
            await PageTests(window);
            App.ApplyTheme(AppTheme.Light);
            await PdfEngineTests();
            await NewFeatureEngineTests();
            await RealDocumentTests(window);
            await NewFeatureViewerTests(window);
        }
        catch (Exception ex) { Fail("self-test crashed", ex); }
        Write(_failures == 0 ? "ALL PASSED" : $"{_failures} FAILED");
        try { Directory.Delete(_temp, true); } catch { /* leftovers in %TEMP% are fine */ }
        return _failures;
    }

    // ===== Pages and the demo PDF (both themes) =====

    private static async Task PageTests(MainWindow window)
    {
        foreach (var mode in new[] { AppTheme.Light, AppTheme.Dark })
        {
            App.ApplyTheme(mode);
            // Every page with no PDF open, then with the demo PDF open.
            foreach (var module in ModuleCatalog.All)
                await Check($"{mode}: {module.Title} (no PDF open)", async () =>
                {
                    window.GoTo(module.Key, force: true);
                    await Idle();
                    Expect(window.CurrentPage != null, "no page shown");
                });

            PdfSession? demo = null;
            await Check($"{mode}: open the demo PDF", async () =>
            {
                demo = PdfSession.FromBytes(DemoPdf.Make(), "Demo");
                window.AddSession(demo, show: true);
                await Idle();
                var view = window.CurrentPage as ViewerView ?? throw new InvalidOperationException("viewer not shown");
                Expect(view.PageCount == 3 && view.ThumbnailCount == 3, $"{view.PageCount} pages, {view.ThumbnailCount} thumbnails");
                await view.WaitForPagesAsync();
                for (int p = 1; p <= 3; p++) { view.GoToPage(p); await Idle(); Expect(view.CurrentPage == p, $"went to page {p} but the viewer says {view.CurrentPage}"); }
                view.GoToPage(99);
                Expect(view.CurrentPage == 3, "page 99 wasn't clamped");
                foreach (var z in ViewerView.ZoomSteps) { view.SetZoom(z); Expect(Math.Abs(view.Zoom - z) < 0.001, $"zoom {z}"); }
                view.SetZoomMode(ZoomMode.FitWidth);
                view.SetLayout(PageLayout.TwoPage);
                view.GoToPage(1); view.NextPage();
                Expect(view.CurrentPage == 3, $"two-page Next went to {view.CurrentPage}");
                view.SetLayout(PageLayout.Single);
                for (int i = 0; i < 4; i++) { view.Rotate(90); await Idle(); }
                Expect(view.Rotation == 0, "four quarter turns");
                foreach (var left in Enum.GetValues<LeftPanel>()) { view.ShowLeftPanel(left); await Idle(); Expect(view.LeftPanel == left, $"left panel {left}"); }
                foreach (var right in Enum.GetValues<RightPanel>()) { view.ShowRightPanel(right); await Idle(); Expect(view.RightPanel == right, $"right panel {right}"); }
                await view.FindAsync("garden");
                Expect(view.SearchHits.Count > 2, $"Find \"garden\" found {view.SearchHits.Count}");
                foreach (var tool in Enum.GetValues<ViewerTool>()) { view.SetTool(tool); await Idle(); }
                view.SetTool(ViewerTool.Select);
            });
            if (demo != null)
            {
                foreach (var module in ModuleCatalog.All)
                    await Check($"{mode}: {module.Title} (demo PDF open)", async () =>
                    {
                        window.SetCurrentDocument(demo.ToDocument());
                        window.GoTo(module.Key, force: true);
                        await Idle();
                        Expect(window.CurrentPage != null, "no page shown");
                    });
                await Check($"{mode}: Files filters", async () =>
                {
                    window.GoTo("files", force: true);
                    await Idle();
                    var view = window.CurrentPage as FilesView ?? throw new InvalidOperationException("Files page not shown");
                    foreach (var f in Enum.GetValues<FileFilter>())
                    {
                        view.SetFilter(f);
                        int expected = FilesView.Entries().Count(e => FilesView.Matches(e, f));
                        Expect(view.RowCount == expected, $"filter {FilesView.Label(f)}: {view.RowCount} rows, expected {expected}");
                    }
                });
                window.CloseDocument(demo.ToDocument());
                await Idle();
            }
            await Check($"{mode}: toast", async () => { Toaster.Show("Self-test"); await Idle(); });
        }
    }

    // ===== The PDF engine on a generated PDF =====

    private static byte[] _pdf = [];
    private const string Phrase = "quick brown hawk";

    /// <summary>A 3-page Letter PDF with known text, drawn with PaperHawk's own Stamp.</summary>
    private static byte[] MakeTestPdf()
    {
        var blank = PdfOps.Blank(3);
        var overlays = Enumerable.Range(0, 3).Select(i => new Overlay
        {
            Page = i, Kind = OverlayKind.Text, Area = new Rect(96, 96, 600, 30), FontSize = 14,
            Text = $"Self-test page {i + 1}: the {Phrase} reads PDFs.",
        }).ToList();
        overlays.Add(new Overlay { Page = 1, Kind = OverlayKind.Text, Area = new Rect(96, 300, 600, 30), FontSize = 12, Text = "Second line on page two." });
        return PdfOps.Stamp(blank, overlays);
    }

    private static Rect FindText(PdfFile file, int page, string text)
    {
        var chars = file.Characters(page);
        var s = new string(chars.Select(c => c.C is '\r' or '\n' ? ' ' : c.C).ToArray());
        int at = s.IndexOf(text, StringComparison.OrdinalIgnoreCase);
        if (at < 0) throw new InvalidOperationException($"\"{text}\" not found on page {page + 1}; the page says: \"{Shorten(PdfFile.CharsToText(chars))}\"");
        var box = chars[at].Box;
        for (int i = at; i < at + text.Length; i++) if (!chars[i].Box.IsEmpty && chars[i].Box.Width > 0) box.Union(chars[i].Box);
        return box;
    }

    private static string Shorten(string s) => s.Length > 120 ? s[..120] + "…" : s.Replace('\n', ' ');

    private static async Task PdfEngineTests()
    {
        await Check("PDF: make a PDF and read its text back", () =>
        {
            _pdf = MakeTestPdf();
            using var file = PdfFile.Load(_pdf);
            Expect(file.PageCount == 3, $"{file.PageCount} pages, expected 3");
            Expect(Math.Abs(file.PageSizes[0].Width - 816) < 2 && Math.Abs(file.PageSizes[0].Height - 1056) < 2, $"page size {file.PageSizes[0]}, expected 816 × 1056");
            var box = FindText(file, 0, Phrase);
            Expect(box.X > 96 && box.X < 500 && box.Y > 80 && box.Y < 150, $"text drawn at {box}, expected near (96..500, 96)");
            Expect(file.Text(1).Contains("Second line", StringComparison.Ordinal), "page 2 text missing");
            var bmp = file.Render(0, 1.0, onWhite: true);
            Expect(bmp.PixelWidth == 612 && bmp.PixelHeight == 792, $"rendered {bmp.PixelWidth} × {bmp.PixelHeight}, expected 612 × 792");
        });

        await Check("PDF: rotate a page, then draw on it in the right spot", () =>
        {
            var rotated = PdfOps.Rotate(_pdf, [0], 90);
            using (var f = PdfFile.Load(rotated))
                Expect(f.PageSizes[0].Width > f.PageSizes[0].Height, $"rotated page is {f.PageSizes[0]}, expected landscape");
            var stamped = PdfOps.Stamp(rotated, [new Overlay { Page = 0, Kind = OverlayKind.Text, Area = new Rect(150, 120, 400, 30), FontSize = 14, Text = "ROTATEDMARK" }]);
            using var file = PdfFile.Load(stamped);
            var box = FindText(file, 0, "ROTATEDMARK");
            Expect(Math.Abs(box.X - 150) < 40 && Math.Abs(box.Y - 125) < 40 && box.Width > box.Height, $"text on the rotated page landed at {box}, expected about (150, 120), reading left to right");
            foreach (int r in new[] { 180, 270 })
            {
                var again = PdfOps.Stamp(PdfOps.Rotate(_pdf, [2], r), [new Overlay { Page = 2, Kind = OverlayKind.Text, Area = new Rect(150, 120, 400, 30), FontSize = 14, Text = "TURNEDMARK" }]);
                using var g = PdfFile.Load(again);
                var b = FindText(g, 2, "TURNEDMARK");
                Expect(Math.Abs(b.X - 150) < 40 && Math.Abs(b.Y - 125) < 40 && b.Width > b.Height, $"text on a page rotated {r}° landed at {b}, expected about (150, 120)");
            }
        });

        await Check("PDF: comments (highlight, note, drawing, box), edit and delete", () =>
        {
            using var file = PdfFile.Load(_pdf);
            var line = FindText(file, 0, Phrase);
            var withAnnots = PdfOps.AddAnnotations(_pdf,
            [
                new NewAnnotation { Page = 0, Kind = MarkupKind.Highlight, Rects = [line], Author = "Tester", Text = "Nice" },
                new NewAnnotation { Page = 0, Kind = MarkupKind.Note, Rects = [new Rect(300, 400, 26, 26)], Author = "Tester", Text = "A note" },
                new NewAnnotation { Page = 1, Kind = MarkupKind.Ink, Rects = [], Strokes = [[new Point(100, 500), new Point(200, 520), new Point(300, 500)]], Author = "Tester" },
                new NewAnnotation { Page = 2, Kind = MarkupKind.Square, Rects = [new Rect(100, 600, 200, 100)], Author = "Tester" },
            ]);
            var read = PdfOps.ReadAnnotations(withAnnots);
            Expect(read.Count == 4, $"{read.Count} comments read back, expected 4");
            Expect(read.Select(r => r.Subtype).OrderBy(x => x).SequenceEqual(new[] { "Highlight", "Ink", "Square", "Text" }), "wrong comment types: " + string.Join(", ", read.Select(r => r.Subtype)));
            var hl = read.First(r => r.Subtype == "Highlight");
            Expect(hl.Author == "Tester" && hl.Contents == "Nice" && hl.Date != null, "highlight details lost");
            Expect(Math.Abs(hl.Area.X - line.X) < 3 && Math.Abs(hl.Area.Y - line.Y) < 3, $"highlight read back at {hl.Area}, drawn at {line}");
            var edited = PdfOps.SetAnnotationText(withAnnots, 0, hl.Index, "Edited");
            Expect(PdfOps.ReadAnnotations(edited).First(r => r.Subtype == "Highlight").Contents == "Edited", "editing the comment didn't stick");
            var removed = PdfOps.RemoveAnnotation(edited, 0, hl.Index);
            Expect(PdfOps.ReadAnnotations(removed).Count == 3, "deleting a comment didn't remove it");
            using var drawn = PdfFile.Load(withAnnots);
            Expect(drawn.Render(0, 0.5).PixelWidth > 0, "page with comments didn't draw");
        });

        await Check("PDF: document properties", () =>
        {
            var changed = PdfOps.SetInfo(_pdf, "Hawk Test", "Self Test", "Testing", "a, b");
            var info = PdfOps.ReadInfo(changed);
            Expect(info.Title == "Hawk Test" && info.Author == "Self Test" && info.Subject == "Testing" && info.Keywords == "a, b", $"properties read back as {info}");
            var cleaned = PdfOps.RemoveHiddenInfo(changed, true, true);
            Expect(PdfOps.ReadInfo(cleaned).Title.Length == 0, "Remove hidden information left the title");
            Expect(PdfOps.ReadOutline(_pdf).Count == 0, "a PDF without bookmarks has bookmarks");
        });

        await Check("PDF: pages (delete, insert, reorder, extract, split, combine)", () =>
        {
            Expect(PdfOps.PageCount(PdfOps.Delete(_pdf, [1])) == 2, "delete");
            Expect(PdfOps.PageCount(PdfOps.InsertBlank(_pdf, 1, 2)) == 5, "insert blank");
            var reordered = PdfOps.Reorder(_pdf, [2, 0, 1]);
            using (var f = PdfFile.Load(reordered)) FindText(f, 0, "page 3:");
            var moved = PdfOps.Reorder(_pdf, ViewerView.MoveOrder(3, 0, 2));
            using (var f = PdfFile.Load(moved)) FindText(f, 2, "page 1:");
            var one = PdfOps.Extract(_pdf, [1]);
            Expect(PdfOps.PageCount(one) == 1, "extract");
            using (var f = PdfFile.Load(one)) FindText(f, 0, "page 2:");
            Expect(PdfOps.Split(_pdf, 1).Count == 3 && PdfOps.Split(_pdf, 2).Count == 2, "split");
            Expect(PdfOps.PageCount(PdfOps.Insert(_pdf, 1, one)) == 4, "insert from another PDF");
            var combined = PdfOps.Combine([("a.pdf", _pdf), ("b.png", ViewerView.SelfTestPicture()), ("c.pdf", one)]);
            Expect(PdfOps.PageCount(combined) == 5, $"combine gave {PdfOps.PageCount(combined)} pages, expected 5");
            Expect(ToolKit.ParseRange("1-2, 3", 3)!.SequenceEqual(new[] { 0, 1, 2 }) && ToolKit.ParseRange("9", 3) == null && ToolKit.ParseRange("2-", 3)!.Count == 2, "page ranges");
        });

        await Check("PDF: password protection", () =>
        {
            var locked = PdfOps.Protect(_pdf, "hawk-pass", null, new PdfPermissions(Print: false));
            Expect(PdfFile.NeedsPassword(locked), "protected PDF opens without a password");
            bool refused = false;
            try { PdfFile.Unlock(locked, "wrong"); } catch (PdfPasswordException) { refused = true; }
            Expect(refused, "a wrong password was accepted");
            var unlocked = PdfFile.Unlock(locked, "hawk-pass");
            Expect(!PdfFile.NeedsPassword(unlocked), "unlocked PDF still needs a password");
            using var f = PdfFile.Load(unlocked);
            Expect(f.PageCount == 3, "unlocked PDF lost pages");
            FindText(f, 0, Phrase);
        });

        await Check("PDF: compress, pictures, redaction", () =>
        {
            Write("  ..  compress");
            var compressed = PdfOps.Compress(_pdf);
            Write("  ..  load compressed");
            using (var c = PdfFile.Load(compressed)) Expect(c.PageCount == 3, "compressed PDF broken");
            Write("  ..  rasterize");
            var pictures = PdfOps.Rasterize(_pdf, null, 100, 70);
            Write("  ..  load pictures");
            using (var f = PdfFile.Load(pictures))
            {
                Expect(f.PageCount == 3, "pictures PDF lost pages");
                Expect(!f.HasText(0), "page turned into a picture still has text");
            }
            using var file = PdfFile.Load(_pdf);
            var line = FindText(file, 0, Phrase);
            Write("  ..  redact");
            var redacted = PdfOps.Rasterize(_pdf, new HashSet<int>(), 150, 100, new Dictionary<int, List<Rect>> { [0] = [line] });
            using var r = PdfFile.Load(redacted);
            Expect(!r.HasText(0), "redacted page still has text");
            Expect(r.HasText(1), "a page without redactions lost its text");
            var (px, w, h) = r.RenderPixels(0, 1);
            int cx = (int)((line.X + line.Width / 2) / PdfFile.UnitsPerPoint), cy = (int)((line.Y + line.Height / 2) / PdfFile.UnitsPerPoint);
            int o = (cy * w + cx) * 4;
            Expect(px[o] < 40 && px[o + 1] < 40 && px[o + 2] < 40, "the redaction box isn't black");
        });

        await Check("PDF: create from pictures, text and blank pages", () =>
        {
            Expect(PdfOps.PageCount(PdfOps.FromImages([ViewerView.SelfTestPicture(), ViewerView.SelfTestPicture()])) == 2, "from pictures");
            var text = PdfOps.FromText(string.Join("\n", Enumerable.Range(1, 120).Select(i => $"Line {i} of the self-test text file.")), "Text");
            Expect(PdfOps.PageCount(text) >= 2, "long text didn't flow onto a second page");
            using (var f = PdfFile.Load(text)) FindText(f, 0, "Line 1 of");
            Expect(PdfOps.PageCount(PdfOps.Blank(4, 595, 842)) == 4, "blank");
            Expect(PdfOps.PageCount(PdfOps.FromPictures([(ViewerView.SelfTestPicture(), 300.0, 200.0)])) == 1, "from pictures with sizes");
            using var demo = PdfFile.Load(DemoPdf.Make());
            Expect(demo.PageCount == 3 && Math.Abs(demo.PageSizes[0].Width - 816) < 2, "demo PDF has the wrong size");
        });

        await Check("PDF: watermark, page numbers, header and footer", () =>
        {
            using var file = PdfFile.Load(_pdf);
            var overlays = EditView.Watermark(file, "DRAFT", 60, true, 0.2, Colors.Gray)
                .Concat(EditView.PageNumbers(file, 0, 2, 1, false))
                .Concat(EditView.HeaderFooter(file, "Header text", "Footer text", TextAlignment.Center));
            var stamped = PdfOps.Stamp(_pdf, overlays);
            using var f = PdfFile.Load(stamped);
            FindText(f, 1, "Page 2 of 3");
            FindText(f, 2, "Footer text");
            FindText(f, 0, "DRAFT");
            var numbers = EditView.PageNumbers(file, 1, 0, 5, true);
            Expect(numbers.Count == 2 && numbers[0].Text == "5", "page numbers skipping the cover start wrong");
        });

        await Check("PDF: sessions (undo, redo, save with password, reopen)", () =>
        {
            using var session = PdfSession.FromBytes(_pdf, "Self test");
            Expect(session.IsDirty && session.FilePath == null && session.FileName == "Self test.pdf", "new session state");
            session.Apply(b => PdfOps.Rotate(b, [0], 90), "Rotate page 1");
            Expect(session.CanUndo && session.File.PageSizes[0].Width > session.File.PageSizes[0].Height, "rotate didn't apply");
            session.Undo();
            Expect(session.File.PageSizes[0].Width < session.File.PageSizes[0].Height && session.CanRedo, "undo didn't restore");
            session.Redo();
            Expect(session.File.PageSizes[0].Width > session.File.PageSizes[0].Height, "redo didn't reapply");
            var doc = session.ToDocument();
            Expect(doc.Pages.Length == 3 && doc.Pages[0].Width > doc.Pages[0].Height, "document built from the session is wrong");
            ProtectView.SetPassword(session, "s3cret!", new PdfPermissions());
            var path = Path.Combine(_temp, "saved.pdf");
            session.Save(path);
            Expect(!session.IsDirty && File.Exists(path), "save");
            Expect(PdfFile.NeedsPassword(File.ReadAllBytes(path)), "saved file isn't password protected");
            int asked = 0;
            using var reopened = PdfSession.Open(path, err => { asked++; return asked == 1 ? "nope" : "s3cret!"; }) ?? throw new InvalidOperationException("reopen cancelled");
            Expect(asked == 2 && reopened.File.PageCount == 3 && reopened.Password == "s3cret!", "reopening with a password");
            Expect(CompressDialog.Compress(reopened, 0) > 0, "compress");
        });

        await Check("PDF: Windows text recognition (OCR)", async () =>
        {
            if (!Ocr.IsAvailable) throw new SkipException("no OCR languages installed on this machine");
            using var file = PdfFile.Load(PdfOps.Rasterize(_pdf, null, 150, 90));
            var words = await Ocr.RecognizePageAsync(file, 0);
            var text = string.Join(" ", words.Select(w => w.Text));
            Expect(text.Contains("hawk", StringComparison.OrdinalIgnoreCase), $"OCR read \"{Shorten(text)}\"");
            var hawk = words.First(w => w.Text.Contains("hawk", StringComparison.OrdinalIgnoreCase));
            Expect(hawk.Box.Y > 60 && hawk.Box.Y < 160, $"OCR put \"hawk\" at {hawk.Box}");
            file.OcrText[0] = Ocr.ToChars(words);
            Expect(file.Text(0).Contains("hawk", StringComparison.OrdinalIgnoreCase), "OCR text isn't used for the page text");
            var searchable = PdfOps.Stamp(PdfOps.Rasterize(_pdf, null, 150, 90), Ocr.ToOverlays(0, words));
            using var s = PdfFile.Load(searchable);
            Expect(s.HasText(0) && s.Text(0).Contains("hawk", StringComparison.OrdinalIgnoreCase), "Make searchable didn't add the text");
        });
    }

    // ===== A real PDF in the viewer and the tool pages =====

    private static async Task RealDocumentTests(MainWindow window)
    {
        PdfSession? session = null;
        ViewerView? view = null;
        await Check("Viewer: open a real PDF", async () =>
        {
            var path = Path.Combine(_temp, "Self test.pdf");
            File.WriteAllBytes(path, _pdf);
            session = PdfSession.Open(path, null) ?? throw new InvalidOperationException("open returned nothing");
            window.AddSession(session, show: true);
            await Idle();
            view = window.CurrentPage as ViewerView ?? throw new InvalidOperationException("viewer not shown");
            Expect(view.PageCount == 3 && view.ThumbnailCount == 3, "real document not shown with 3 pages");
            await view.WaitForPagesAsync();
            for (int p = 1; p <= 3; p++) { view.GoToPage(p); await Idle(); Expect(view.CurrentPage == p, $"page {p}"); }
            view.SetZoom(2);
            await view.WaitForPagesAsync();
            view.SetZoomMode(ZoomMode.FitWidth);
            view.SetLayout(PageLayout.TwoPage);
            view.SetLayout(PageLayout.Single);
            foreach (var left in Enum.GetValues<LeftPanel>()) view.ShowLeftPanel(left);
            foreach (var right in Enum.GetValues<RightPanel>()) view.ShowRightPanel(right);
            Expect(Printing.PagePicture(view.Document, 0, 1).PixelWidth == 612, "real page picture");
        });
        if (session == null || view == null) return;
        var s = session;

        ViewerView V() => window.CurrentPage as ViewerView ?? throw new InvalidOperationException("viewer not shown");

        await Check("Viewer: find, select and copy text", async () =>
        {
            var v = V();
            v.GoToPage(1);
            await v.FindAsync(Phrase);
            await Idle();
            Expect(v.SearchHits.Count == 3, $"Find \"{Phrase}\" found {v.SearchHits.Count}, expected 3 (one per page)");
            Expect(v.SearchHits.All(h => h.Rects.Length > 0), "matches have no position");
            v.FindNext();
            Expect(v.SearchIndex == 1 && v.CurrentPage == 2, $"next match went to page {v.CurrentPage}");
            await v.FindAsync("no such words here");
            Expect(v.SearchHits.Count == 0, "found words that aren't there");
            await v.FindAsync("");
            v.SelectAllOnPage(0);
            Expect(v.SelectedText.Contains(Phrase, StringComparison.Ordinal), $"selected text is \"{v.SelectedText}\"");
            v.SelectText(0, 0, 3);
            Expect(v.SelectedText.Length >= 3, "partial selection");
        });

        await Check("Viewer: highlight, comment, delete comment", async () =>
        {
            var v = V();
            v.SelectAllOnPage(0);
            v.Markup(MarkupKind.Highlight, "Self-test highlight");
            await Idle();
            v = V();
            Expect(v.Document.CommentCount == 1, $"{v.Document.CommentCount} comments after highlighting");
            v.Place(1, new Point(400, 500), ViewerTool.Note);
            await Idle();
            v = V();
            Expect(v.Document.CommentCount == 2, $"{v.Document.CommentCount} comments after adding a note");
            var note = v.Document.Annotations.First(a => a.Kind == AnnotationKind.Note);
            Expect(note.Text == "Self-test comment" && note.Author == App.Settings.AuthorName, "note details");
            v.ShowRightPanel(RightPanel.Comments);
            Expect(v.CommentCardCount == 2, "comment cards");
            v.SelectAnnotation(note);
            await Idle();
            Expect(V().CurrentPage == 2, "selecting the note didn't go to page 2");
            V().DeleteComment(note);
            await Idle();
            Expect(V().Document.CommentCount == 1, "deleting the note");
            s.Undo();
            await Idle();
            Expect(V().Document.CommentCount == 2, "undo didn't bring the note back");
        });

        await Check("Viewer: Fill & Sign and edit tools", async () =>
        {
            foreach (var tool in new[] { ViewerTool.Text, ViewerTool.Date, ViewerTool.Check, ViewerTool.Cross, ViewerTool.Signature, ViewerTool.Initials, ViewerTool.TextBox, ViewerTool.Image })
            {
                var v = V();
                v.SetTool(tool);
                int undoBefore = s.CanUndo ? 1 : 0;
                var bytesBefore = s.Bytes;
                v.Place(2, new Point(300, 400 + (int)tool * 10));
                await Idle();
                Expect(s.Bytes != bytesBefore, $"{tool} didn't change the PDF");
            }
            V().SetTool(ViewerTool.Select);
            Expect(s.File.Text(2).Contains("Self-test text", StringComparison.Ordinal), "Fill & Sign text isn't on the page");
            Expect(s.File.Text(2).Contains("Self Test", StringComparison.Ordinal), "the typed signature isn't on the page");
        });

        await Check("Viewer: redact", async () =>
        {
            var v = V();
            var line = FindText(s.File, 0, Phrase);
            v.SetTool(ViewerTool.Redact);
            v.MarkRedaction(0, line);
            Expect(v.PendingRedactions.Count == 1, "redaction not marked");
            Expect(v.ApplyRedactions(ask: false), "applying redactions failed");
            await Idle();
            Expect(!s.File.HasText(0), "redacted page still has text");
            s.Undo();
            await Idle();
            Expect(s.File.HasText(0), "undo didn't bring the page back");
        });

        await Check("Organize pages", async () =>
        {
            window.SetCurrentDocument(s.ToDocument());
            window.GoTo("organize", force: true);
            await Idle();
            var o = window.CurrentPage as OrganizeView ?? throw new InvalidOperationException("Organize page not shown");
            Expect(o.ThumbCount == s.File.PageCount, "thumbnails");
            o.SelectPages([0]);
            o.RotateSelected(90);
            Expect(s.File.PageSizes[0].Width > s.File.PageSizes[0].Height, "rotate selected");
            o.SelectPages([0]);
            o.MoveSelected(1);
            FindText(s.File, 1, "page 1:");
            o.InsertBlank();
            Expect(s.File.PageCount == 4, "insert blank");
            o.SelectPages([o.Selected.Max()]);
            Expect(o.DeleteSelected(ask: false) && s.File.PageCount == 3, "delete selected");
            var parts = o.SplitTo(_temp, 1);
            Expect(parts.Count == 3 && parts.All(File.Exists), "split to files");
            o.SelectAll();
            Expect(!o.DeleteSelected(ask: false) && s.File.PageCount == 3, "deleting every page should be refused");
        });

        await Check("Combine files", async () =>
        {
            window.GoTo("combine", force: true);
            await Idle();
            var c = window.CurrentPage as CombineView ?? throw new InvalidOperationException("Combine page not shown");
            c.Items.Clear();
            c.AddBytes("one.pdf", _pdf);
            c.AddBytes("two.png", ViewerView.SelfTestPicture());
            c.AddFiles([Path.Combine(_temp, "Self test.pdf")]);
            Expect(c.Items.Count == 3, "items");
            var combined = c.Combine(show: false) ?? throw new InvalidOperationException("combine failed");
            Expect(combined.File.PageCount == 7, $"combined PDF has {combined.File.PageCount} pages, expected 7");
            window.CloseDocument(combined.ToDocument());
        });

        await Check("Export pictures and text", async () =>
        {
            window.GoTo("export", force: true);
            await Idle();
            var doc = s.ToDocument();
            var pics = await ExportView.Export(doc, ExportView.Format.Png, 72, [0, 1], _temp);
            Expect(pics.Count == 2 && pics.All(File.Exists) && new FileInfo(pics[0]).Length > 1000, "PNG export");
            var jpgs = await ExportView.Export(doc, ExportView.Format.Jpeg, 72, [0], _temp);
            Expect(jpgs.Count == 1 && File.Exists(jpgs[0]), "JPEG export");
            var txt = Path.Combine(_temp, "export.txt");
            await ExportView.Export(doc, ExportView.Format.Text, 72, [0, 1, 2], txt);
            Expect(File.ReadAllText(txt).Contains("Second line", StringComparison.Ordinal), "text export");
        });

        await Check("Every tool on All tools", async () =>
        {
            foreach (var tool in ToolsView.Groups.SelectMany(g => g.Tools))
            {
                window.SetCurrentDocument(s.ToDocument());
                window.GoTo("tools", force: true);
                await Idle();
                ToolsView.Open(tool);
                await Idle();
                if (tool.Module == "comments") Expect(window.CurrentPage is ViewerView { RightPanel: RightPanel.Comments }, "Comment didn't open the comments panel");
                if (tool.Module == "redact") Expect(window.CurrentPage is ViewerView { Tool: ViewerTool.Redact }, "Redact didn't start the redact tool");
            }
        });

        await Check("Tool pages with a real PDF", async () =>
        {
            foreach (var key in new[] { "edit", "fillsign", "organize", "export", "protect", "scan", "create", "combine", "files", "home", "settings" })
            {
                window.SetCurrentDocument(s.ToDocument());
                window.GoTo(key, force: true);
                await Idle();
                Expect(window.CurrentPage != null, $"{key} not shown");
            }
        });

        await Check("Close a document with unsaved changes", async () =>
        {
            Expect(window.Sessions.Contains(s), "session not listed");
            window.CloseDocument(s.ToDocument());
            await Idle();
            Expect(!window.Sessions.Contains(s), "session not closed");
        });
    }
}
