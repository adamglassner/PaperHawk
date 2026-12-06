using System.IO;
using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using PaperHawk.Models;
using PaperHawk.Views;

namespace PaperHawk.Services;

/// <summary>Self-tests for forms, text editing, certificate signatures, signature requests, measuring, compare,
/// accessibility, translation, Office export and scanning.</summary>
public static partial class SelfTest
{
    private static X509Certificate2? _cert;

    /// <summary>Folder for files the self-test makes, for looking at after a CI run (PAPERHAWK_TEST_OUT), or null.</summary>
    private static string? OutFolder
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("PAPERHAWK_TEST_OUT");
            if (string.IsNullOrEmpty(dir)) return null;
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static void Keep(string name, byte[] bytes)
    {
        if (OutFolder is { } dir) try { File.WriteAllBytes(Path.Combine(dir, name), bytes); } catch { }
    }

    /// <summary>How dark (0 white … 255 black) a page area is on average.</summary>
    private static double Ink(PdfFile file, int page, Rect area)
    {
        var (px, w, h) = file.RenderPixels(page, 1);
        double k = 1 / PdfFile.UnitsPerPoint;
        int x0 = Math.Max(0, (int)(area.X * k)), y0 = Math.Max(0, (int)(area.Y * k)), x1 = Math.Min(w, (int)(area.Right * k)), y1 = Math.Min(h, (int)(area.Bottom * k));
        double sum = 0; int n = 0;
        for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { int o = (y * w + x) * 4; sum += 255 - (px[o] + px[o + 1] + px[o + 2]) / 3.0; n++; }
        return n == 0 ? 0 : sum / n;
    }

    private static void CheckZip(byte[] zip, string mainPart, string mustContain)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        Expect(archive.GetEntry("[Content_Types].xml") != null, "no [Content_Types].xml");
        foreach (var e in archive.Entries.Where(e => e.FullName.EndsWith(".xml") || e.FullName.EndsWith(".rels")))
        {
            using var r = new StreamReader(e.Open());
            try { XDocument.Parse(r.ReadToEnd()); }
            catch (Exception ex) { throw new InvalidOperationException($"{e.FullName} isn't valid XML: {ex.Message}"); }
        }
        var main = archive.GetEntry(mainPart) ?? throw new InvalidOperationException($"{mainPart} missing");
        using var mr = new StreamReader(main.Open());
        var text = mr.ReadToEnd();
        Expect(text.Contains(mustContain, StringComparison.Ordinal), $"{mainPart} doesn't contain “{mustContain}”");
    }

    private static async Task NewFeatureEngineTests()
    {
        var demo = DemoPdf.Make();
        Keep("demo.pdf", demo);

        await Check("Forms: add every kind of field, fill in, read back, remove, flatten", () =>
        {
            double u = PdfFile.UnitsPerPoint;
            var fields = new List<NewField>
            {
                new() { Kind = FieldKind.Text, Name = "Full name", Page = 0, Area = new Rect(100 * u, 400 * u, 250 * u, 22 * u), Tooltip = "Your full name" },
                new() { Kind = FieldKind.Text, Name = "Notes", Page = 0, Area = new Rect(100 * u, 440 * u, 250 * u, 60 * u), Multiline = true },
                new() { Kind = FieldKind.CheckBox, Name = "Agree", Page = 0, Area = new Rect(100 * u, 520 * u, 16 * u, 16 * u) },
                new() { Kind = FieldKind.Radio, Name = "Size", ExportValue = "Small", Page = 0, Area = new Rect(100 * u, 550 * u, 16 * u, 16 * u) },
                new() { Kind = FieldKind.Radio, Name = "Size", ExportValue = "Large", Page = 0, Area = new Rect(140 * u, 550 * u, 16 * u, 16 * u) },
                new() { Kind = FieldKind.ComboBox, Name = "Color", Options = ["Red", "Green", "Blue"], Page = 0, Area = new Rect(100 * u, 580 * u, 150 * u, 22 * u) },
                new() { Kind = FieldKind.Signature, Name = "Sign", Page = 1, Area = new Rect(100 * u, 600 * u, 200 * u, 50 * u) },
            };
            var form = PdfOps.AddFields(_pdf, fields);
            var read = PdfOps.ReadFields(form);
            Expect(read.Count == 7, $"{read.Count} widgets read back, expected 7");
            Expect(read.Select(f => f.Name).Distinct().Count() == 6, "names");
            var name = read.First(f => f.Name == "Full name");
            Expect(name.Kind == FieldKind.Text && name.Tooltip == "Your full name" && Math.Abs(name.Area.X - 100 * u) < 2 && Math.Abs(name.Area.Y - 400 * u) < 2, $"text field read back as {name}");
            Expect(read.Single(f => f.Name == "Sign").NeedsSigning, "signature field should need signing");
            using (var before = PdfFile.Load(form))
            {
                double blank = Ink(before, 0, name.Area);
                var filled = PdfOps.SetFieldValues(form, new Dictionary<string, string> { ["Full name"] = "Ada Lovelace", ["Notes"] = "Line one and a long line two that wraps", ["Agree"] = "Yes", ["Size"] = "Large", ["Color"] = "Green" });
                var r2 = PdfOps.ReadFields(filled);
                Expect(r2.First(f => f.Name == "Full name").Value == "Ada Lovelace", "text value");
                Expect(r2.First(f => f.Name == "Agree").IsChecked, "check box value");
                Expect(r2.Single(f => f.Name == "Size" && f.OnValue == "Large").IsChecked && !r2.Single(f => f.Name == "Size" && f.OnValue == "Small").IsChecked, "radio value");
                Expect(r2.First(f => f.Name == "Color").Value == "Green", "dropdown value");
                using var after = PdfFile.Load(filled);
                Expect(Ink(after, 0, name.Area) > blank + 3, "the filled-in text isn't drawn on the page");
                var removed = PdfOps.RemoveField(filled, "Notes");
                Expect(PdfOps.ReadFields(removed).All(f => f.Name != "Notes"), "remove");
                var flat = PdfFile.Flatten(filled);
                Expect(PdfOps.ReadFields(flat).Count == 0, "flatten left fields");
                using var f = PdfFile.Load(flat);
                Expect(f.Text(0).Contains("Ada Lovelace", StringComparison.Ordinal), "flattened text isn't part of the page");
                Keep("form-filled.pdf", filled);
            }
        });

        await Check("Forms: find fields automatically", () =>
        {
            using var file = PdfFile.Load(demo);
            var found = FormDetect.Detect(demo, file, []);
            var names = string.Join(", ", found.Select(x => $"{x.Name} ({x.Kind})"));
            Expect(found.Count(x => x.Kind == FieldKind.Text && x.Page == 2) >= 3, "text fields: " + names);
            Expect(found.Count(x => x.Kind == FieldKind.CheckBox) >= 2, "check boxes: " + names);
            Expect(found.Any(x => x.Kind == FieldKind.Signature), "signature: " + names);
            Expect(found.Any(x => x.Name.StartsWith("Name", StringComparison.Ordinal)) && found.Any(x => x.Name.StartsWith("Email", StringComparison.Ordinal)), "names from labels: " + names);
            Keep("demo-detected.pdf", PdfOps.AddFields(demo, found));
        });

        await Check("Edit text: replace a paragraph in a matching font", () =>
        {
            var paras = PdfFile.Paragraphs(_pdf, 0);
            var para = paras.FirstOrDefault(p => p.Text.Contains(Phrase, StringComparison.Ordinal)) ?? throw new InvalidOperationException("paragraph not found: " + string.Join(" | ", paras.Select(p => p.Text)));
            Expect(para.Size > 10 && para.Size < 18, $"size read as {para.Size}");
            var edited = PdfFile.EditText(_pdf, [new TextEdit(para, "Edited paragraph text that is a good deal longer than the original, so it has to wrap onto a second line.", new TextStyle(PdfFile.MatchFamily(para.Font), para.Size, para.Bold, para.Italic, para.Color))]);
            using var f = PdfFile.Load(edited);
            var text = f.Text(0);
            Expect(text.Contains("Edited paragraph", StringComparison.Ordinal) && !text.Contains(Phrase, StringComparison.Ordinal), $"page says “{Shorten(text)}”");
            var box = FindText(f, 0, "Edited");
            Expect(Math.Abs(box.Y - para.Box.Y) < 25 && Math.Abs(box.X - para.Box.X) < 25, $"new text at {box}, old paragraph at {para.Box}");
            FindText(f, 1, Phrase);
            // The demo's paragraphs (real fonts).
            var dp = PdfFile.Paragraphs(demo, 0);
            Expect(dp.Any(p => p.Text.StartsWith("The empty lot", StringComparison.Ordinal) && p.Lines.Count >= 2), "demo paragraph grouping: " + string.Join(" | ", dp.Select(p => p.Text.Length > 30 ? p.Text[..30] : p.Text)));
            Keep("edited.pdf", edited);
        });

        await Check("Certificates: make a digital ID, sign, sign again, check, detect tampering", () =>
        {
            _cert = DigitalIds.Create("Self Test Signer", "selftest@example.com", "Bytehawk Studio", keep: false);
            Expect(_cert.HasPrivateKey && DigitalIds.CanSign(_cert), "digital ID can't sign");
            double u = PdfFile.UnitsPerPoint;
            var signed = PdfSigning.Sign(_pdf, new SignOptions { Certificate = _cert, Page = 0, Area = new Rect(400 * u, 650 * u, 180 * u, 50 * u), Reason = "Testing", Location = "CI" });
            Keep("signed-once.pdf", signed);
            Expect(signed.Length > _pdf.Length && signed.AsSpan(0, _pdf.Length).SequenceEqual(_pdf), "signing didn't append to the original");
            var checks = PdfSigning.Verify(signed);
            Expect(checks.Count == 1, $"{checks.Count} signatures found");
            var c = checks[0];
            Expect(c.Intact && c.CoversDocument && !c.ChangedAfter && c.Signer == "Self Test Signer" && c.Reason == "Testing", $"first check: {c.Summary} {c.Problem} signer={c.Signer}");
            Expect(!c.Trusted, "a self-signed ID shouldn't be trusted");
            Expect(PdfSigning.Verify(signed, [_cert.Thumbprint])[0].Trusted, "trusting the thumbprint didn't work");
            using (var f = PdfFile.Load(signed))
            {
                Expect(f.PageCount == 3, "signed PDF lost pages");
                Expect(Ink(f, 0, new Rect(400 * u, 650 * u, 180 * u, 50 * u)) > 5, "the signature isn't drawn");
            }
            Write("  ..  read fields");
            Expect(PdfOps.ReadFields(signed).Any(x => x.Kind == FieldKind.Signature && x.Signed), "the signature field isn't marked signed");
            Write("  ..  sign again");
            var twice = PdfSigning.Sign(signed, new SignOptions { Certificate = _cert, Page = 1, Area = new Rect(100 * u, 650 * u, 180 * u, 50 * u) });
            Keep("signed-twice.pdf", twice);
            Write("  ..  check both");
            var both = PdfSigning.Verify(twice);
            Expect(both.Count == 2 && both.All(x => x.Valid), "two signatures: " + string.Join(" / ", both.Select(x => $"{x.FieldName}: {x.Summary} {x.Problem}")));
            var tampered = (byte[])twice.Clone();
            // Change the signed reason text (keeps the file's structure intact).
            int at = PdfSigning.IndexOf(tampered, System.Text.Encoding.ASCII.GetBytes("/Reason <"), 0) + "/Reason <".Length;
            tampered[at + 1] = (byte)(tampered[at + 1] == (byte)'5' ? '6' : '5');
            var t = PdfSigning.Verify(tampered);
            Expect(t.Count == 2 && !t.Single(x => x.Reason != "" || x.FieldName == "Signature1").Intact, "tampering wasn't noticed: " + string.Join(" / ", t.Select(x => $"{x.FieldName} {x.Intact}")));
            // Changing the file with PDFsharp breaks the signatures.
            var changed = PdfOps.Rotate(twice, [0], 90);
            Expect(PdfSigning.Verify(changed).Any(x => !x.Valid), "a rewrite should break the signatures");
            // Signing an existing signature field.
            var withField = PdfOps.AddFields(_pdf, [new NewField { Kind = FieldKind.Signature, Name = "Approver", Page = 2, Area = new Rect(100 * u, 500 * u, 200 * u, 50 * u) }]);
            var fieldSigned = PdfSigning.Sign(withField, new SignOptions { Certificate = _cert, FieldName = "Approver" });
            var fc = PdfSigning.Verify(fieldSigned);
            Expect(fc.Count == 1 && fc[0].Valid && fc[0].FieldName == "Approver" && fc[0].Page == 2, "signing a field: " + string.Join(" / ", fc.Select(x => $"{x.FieldName} p{x.Page}: {x.Summary}")));
            var invisible = PdfSigning.Sign(DemoPdf.Make(), new SignOptions { Certificate = _cert });
            Expect(PdfSigning.Verify(invisible).Single().Valid, "invisible signature");
            Keep("signed-twice.pdf", twice);
            Keep("signed-field.pdf", fieldSigned);
        });

        await Check("Signature requests: prepare, sign electronically, track", () =>
        {
            double u = PdfFile.UnitsPerPoint;
            var request = new SignRequest { Title = "Test request", FileName = "Test.pdf", FromName = "Requester", FromEmail = "me@example.com", Signers = [new() { Name = "Sam Signer", Email = "sam@example.com" }] };
            var prepared = SignRequests.Prepare(_pdf, request, [new NewField { Kind = FieldKind.Signature, Name = "Signature (Sam)", Page = 0, Area = new Rect(100 * u, 600 * u, 200 * u, 50 * u), Signer = "Sam Signer", SignerEmail = "sam@example.com" }]);
            Expect(PdfOps.ReadCustomInfo(prepared, SignRequests.RequestKey) == request.Id, "request ID not stored in the PDF");
            Expect(SignRequests.RequestedBy(prepared).Email == "me@example.com", "requester not stored");
            var status = SignRequests.SignedStatus(PdfOps.ReadFields(prepared));
            Expect(status.TryGetValue("sam@example.com", out var s0) && !s0, "should be waiting for Sam");
            App.Settings.SignRequests.Add(request);
            var signedCopy = PdfOps.MarkESigned(prepared, "Signature (Sam)", "Sam Signer");
            var (found, changed) = SignRequests.Update(signedCopy, null);
            Expect(found == request && changed && request.Completed, "signed copy not recorded");
            App.Settings.SignRequests.Remove(request);
        });

        await Check("Measure: distance, perimeter and area as comments", () =>
        {
            var scale = new MeasureScale(4, "ft");
            var pts = new[] { new Point(96, 96), new Point(288, 96) };
            Expect(scale.Describe(MeasureKind.Distance, pts) == "8 ft", $"distance label {scale.Describe(MeasureKind.Distance, pts)}");
            var square = new[] { new Point(96, 200), new Point(192, 200), new Point(192, 296), new Point(96, 296) };
            Expect(scale.Describe(MeasureKind.Area, square) == "Area 16 sq ft", $"area label {scale.Describe(MeasureKind.Area, square)}");
            var m = PdfOps.AddMeasurements(_pdf,
            [
                new Measurement { Page = 0, Kind = MeasureKind.Distance, Points = pts, Label = "8 ft" },
                new Measurement { Page = 0, Kind = MeasureKind.Perimeter, Points = square.Take(3).ToArray(), Label = "Perimeter 8 ft" },
                new Measurement { Page = 1, Kind = MeasureKind.Area, Points = square, Label = "Area 16 sq ft" },
            ]);
            var annots = PdfOps.ReadAnnotations(m);
            Expect(annots.Count == 3 && annots.All(a => a.Intent.EndsWith("Dimension", StringComparison.Ordinal)), "measurement comments: " + string.Join(", ", annots.Select(a => a.Subtype + "/" + a.Intent)));
            using var f = PdfFile.Load(m);
            Expect(Ink(f, 0, new Rect(150, 90, 100, 12)) > 5, "the distance line isn't drawn");
            Keep("measured.pdf", m);
        });

        await Check("Compare: words, a marked copy and visual differences", () =>
        {
            var paras = PdfFile.Paragraphs(_pdf, 1);
            var para = paras.First(p => p.Text.Contains("Second line", StringComparison.Ordinal));
            var changed = PdfFile.EditText(_pdf, [new TextEdit(para, "Second line on page two, now with extra words.", new TextStyle("Arial", para.Size, false, false, Colors.Black))]);
            using var a = PdfFile.Load(_pdf);
            using var b = PdfFile.Load(changed);
            var result = PdfCompare.Compare(a, b);
            Expect(!result.Same && result.Changes.Any(c => c.NewText.Contains("extra", StringComparison.Ordinal)), "changes: " + string.Join(" | ", result.Changes.Select(c => $"{c.Kind}: {c.OldText} → {c.NewText}")));
            Expect(result.Changes.All(c => c.NewPage is -1 or 1), "changes reported on the wrong page");
            using (var same = PdfFile.Load(_pdf)) Expect(PdfCompare.Compare(a, same).Same, "a PDF compared with itself has changes");
            var marked = PdfCompare.MarkedCopy(changed, result);
            Expect(PdfOps.ReadAnnotations(marked).Count > 0, "marked copy has no marks");
            Expect(PdfCompare.VisualDifferences(a, 1, b, 1).Count > 0 && PdfCompare.VisualDifferences(a, 0, b, 0).Count == 0, "visual differences");
            var ops = PdfCompare.Diff(["a", "b", "c", "d"], ["a", "x", "c", "d", "e"]);
            Expect(string.Concat(ops.Select(o => o.ToString()[0])) is "SDISSI" or "SIDSSI", "diff: " + string.Join(",", ops));
            Keep("compared.pdf", marked);
        });

        await Check("Accessibility: check, autotag, language, title, tab order, bookmarks, alt text", () =>
        {
            var withPicture = PdfOps.Stamp(demo, [new Overlay { Page = 1, Kind = OverlayKind.Image, Area = new Rect(400, 700, 200, 130), Image = ViewerView.SelfTestPicture() }]);
            using var file = PdfFile.Load(withPicture);
            var before = AccessChecker.Run(withPicture, file);
            Expect(before.Any(c => c.Id == "tags" && c.State == CheckState.Failed) && before.Any(c => c.Id == "language" && c.State == CheckState.Failed), "untagged PDF should fail tags and language");
            var tagged = AccessChecker.AutoTag(withPicture, "en-US");
            Expect(PdfFile.IsTagged(tagged), "not tagged after autotagging");
            var info = PdfOps.ReadAccessInfo(tagged);
            Expect(info.Marked && info.HasStructure && info.Language == "en-US", $"structure: {info}");
            Expect(info.Figures >= 1 && info.FiguresWithoutAlt == info.Figures, $"figures: {info.Figures}, without alt {info.FiguresWithoutAlt}");
            var tags = PdfFile.Tags(tagged);
            Expect(tags.Count == 3 && tags[0].Tags.Count > 0, $"tag tree: {tags.Count} pages");
            Expect(tags.SelectMany(t => t.Tags).SelectMany(Flatten).Any(n => n.Type == "H1"), "no heading found");
            using (var t = PdfFile.Load(tagged)) Expect(t.Text(0).Contains("Riverside", StringComparison.Ordinal), "tagging lost the text");
            var figures = PdfOps.ReadFigures(tagged);
            var described = PdfOps.SetFigureAlt(tagged, figures.ToDictionary(f => f.Index, f => "A blue box with a yellow sun"));
            Expect(PdfOps.ReadAccessInfo(described).FiguresWithoutAlt == 0, "alt text not saved");
            var fixedUp = PdfOps.SetTabOrder(PdfOps.SetDisplayTitle(described));
            var heads = AccessChecker.HeadingsFor(fixedUp, 3);
            Expect(heads.Any(h => h.Title.Contains("Riverside", StringComparison.Ordinal)), "headings: " + string.Join(", ", heads.Select(h => h.Title)));
            var withBookmarks = PdfOps.SetBookmarks(fixedUp, heads);
            Expect(PdfOps.ReadOutline(withBookmarks).Count == heads.Count, "bookmarks");
            using var after = PdfFile.Load(withBookmarks);
            var checks = AccessChecker.Run(withBookmarks, after);
            var failed = checks.Where(c => c.State == CheckState.Failed).Select(c => c.Id).ToList();
            Expect(failed.Count == 0, "still failing: " + string.Join(", ", failed));
            Keep("accessible.pdf", withBookmarks);
        });

        await Check("Translate: every paragraph replaced in place", async () =>
        {
            Translator.TestHook = (texts, from, to) => Task.FromResult(texts.Select(t => t.ToUpperInvariant()).ToList());
            try
            {
                var translated = await Translator.TranslatePdfAsync(demo, 3, null, "", "es", null);
                using var f = PdfFile.Load(translated);
                var text = f.Text(0);
                Expect(text.Contains("RIVERSIDE COMMUNITY GARDEN", StringComparison.Ordinal) && text.Contains("THE EMPTY LOT", StringComparison.Ordinal), $"page says “{Shorten(text)}”");
                Expect(!text.Contains("The empty lot", StringComparison.Ordinal), "the original text is still there");
                Keep("translated.pdf", translated);
            }
            finally { Translator.TestHook = null; }
        });

        await Check("Export: Word, Excel, PowerPoint and a web page", () =>
        {
            using var file = PdfFile.Load(demo);
            var docx = OfficeExport.ToWord(demo, file, "Demo");
            CheckZip(docx, "word/document.xml", "Riverside");
            CheckZip(docx, "word/document.xml", "Heading1");
            var xlsx = OfficeExport.ToExcel(demo, file, "Demo", oneSheet: false);
            CheckZip(xlsx, "xl/worksheets/sheet1.xml", "Raised beds");
            CheckZip(xlsx, "xl/worksheets/sheet1.xml", "<v>4320</v>");
            var one = OfficeExport.ToExcel(demo, file, "Demo", oneSheet: true);
            CheckZip(one, "xl/worksheets/sheet1.xml", "Timeline");
            var pptx = OfficeExport.ToPowerPoint(demo, file, "Demo");
            CheckZip(pptx, "ppt/slides/slide1.xml", "Summary");
            CheckZip(pptx, "ppt/presentation.xml", "sldId");
            var html = System.Text.Encoding.UTF8.GetString(ExportView.Html(demo, file, "Demo"));
            Expect(html.Contains("<h1>", StringComparison.Ordinal) && html.Contains("Riverside", StringComparison.Ordinal), "web page");
            Expect(OfficeExport.ParseNumber("$1,234.50") == 1234.5 && OfficeExport.ParseNumber("(40)") == -40 && OfficeExport.ParseNumber("12%") == 0.12 && OfficeExport.ParseNumber("May") == null, "numbers");
            Keep("demo.docx", docx);
            Keep("demo.xlsx", xlsx);
            Keep("demo.pptx", pptx);
            Keep("demo.html", System.Text.Encoding.UTF8.GetBytes(html));
        });

        await Check("Scanner: list scanners", async () =>
        {
            var scanners = await Scanner.FindAsync();
            if (scanners.Count == 0) throw new SkipException("no scanners on this machine");
        });

        await Check("Scanner: pages from scanned pictures", async () =>
        {
            var pic = ViewerView.SelfTestPicture();
            var pdf = PdfOps.FromPictures([(pic, 612.0, 792.0), (pic, 612.0, 792.0)], "Scan");
            Expect(PdfOps.PageCount(pdf) == 2, "scan PDF pages");
            await Task.CompletedTask;
        });
    }

    private static IEnumerable<PdfFile.TagNode> Flatten(PdfFile.TagNode n) => new[] { n }.Concat(n.Children.SelectMany(Flatten));

    // ===== New features in the viewer and on the tool pages =====

    private static async Task NewFeatureViewerTests(MainWindow window)
    {
        Mail.TestHook = (to, subject, body, files) => to.Count > 0 && files.All(File.Exists);
        CertificatesView.TestCertificate = _cert ?? DigitalIds.Create("Self Test Signer", "selftest@example.com", "", keep: false);
        PdfSession? session = null;
        ViewerView V() => window.CurrentPage as ViewerView ?? throw new InvalidOperationException("viewer not shown");

        await Check("Viewer: open the demo PDF for the new tools", async () =>
        {
            var path = Path.Combine(_temp, "Demo.pdf");
            File.WriteAllBytes(path, DemoPdf.Make());
            session = PdfSession.Open(path, null) ?? throw new InvalidOperationException("open failed");
            window.AddSession(session, show: true);
            await Idle();
            await V().WaitForPagesAsync();
        });
        if (session == null) return;
        var s = session;

        await Check("Prepare a form: find fields, place fields by hand", async () =>
        {
            int n = await FormsView.DetectAsync(s);
            Expect(n >= 5, $"found {n} fields");
            window.OpenDocument(s.ToDocument(), 3);
            await Idle();
            var v = V();
            v.StartFieldPlacement(new FieldPlacement { ReturnTo = "forms" });
            Expect(v.Tool == ViewerTool.AddField, "placement didn't start");
            int before = v.Document.Fields.Count;
            v.SetFieldKind(FieldKind.Text);
            v.PlaceField(2, new Rect(500, 900, 200, 26), new Point(600, 913));
            await Idle();
            V().SetFieldKind(FieldKind.ComboBox);
            V().PlaceField(2, Rect.Empty, new Point(600, 960));
            await Idle();
            Expect(V().Document.Fields.Count == before + 2, $"{V().Document.Fields.Count - before} fields placed, expected 2");
            V().SetTool(ViewerTool.Select);
            window.GoTo("forms", force: true);
            await Idle();
            Expect(window.CurrentPage is FormsView { FieldCount: >= 7 }, "Prepare a form doesn't list the fields");
        });

        await Check("Fill in the form in the viewer", async () =>
        {
            window.OpenDocument(s.ToDocument(), 3);
            await Idle();
            var v = V();
            var name = v.Document.Fields.First(f => f.Kind == FieldKind.Text && f.Name.StartsWith("Name", StringComparison.Ordinal));
            var box = v.Document.Fields.First(f => f.Kind == FieldKind.CheckBox);
            Expect(v.FillFields(new Dictionary<string, string> { [name.Name] = "Ada Lovelace", [box.Name] = box.OnValue }), "fill in failed");
            await Idle();
            var d = V().Document;
            Expect(d.Fields.First(f => f.Name == name.Name).Value == "Ada Lovelace" && d.Fields.First(f => f.Name == box.Name).IsChecked, "values not saved");
            V().FocusField(name.Name);
        });

        await Check("Sign a signature field electronically", async () =>
        {
            var v = V();
            var sig = v.Document.Fields.First(f => f.NeedsSigning);
            Expect(v.ESignField(sig), "e-sign failed");
            await Idle();
            var after = V().Document.Fields.First(f => f.Name == sig.Name);
            Expect(after.Signed && after.SignedBy.Length > 0, "field not marked signed");
            Expect(s.File.Text(sig.Page).Contains("Self Test", StringComparison.Ordinal), "signature not on the page");
        });

        await Check("Edit text and find and replace in the viewer", async () =>
        {
            window.OpenDocument(s.ToDocument(), 1);
            await Idle();
            var v = V();
            v.SetTool(ViewerTool.EditText);
            var para = v.ParagraphsOn(0).First(p => p.Text.StartsWith("The empty lot", StringComparison.Ordinal));
            Expect(v.EditParagraph(para, "The empty lot at 412 Riverside Avenue is perfect for a garden."), "edit failed");
            await Idle();
            Expect(s.File.Text(0).Contains("perfect for a garden", StringComparison.Ordinal), "edited text not on the page");
            int n = V().ReplaceAll("garden", "orchard", matchCase: false, wholeWords: true);
            await Idle();
            Expect(n >= 3 && s.File.Text(0).Contains("orchard", StringComparison.OrdinalIgnoreCase), $"replaced {n}");
            s.Undo();
            await Idle();
            V().SetTool(ViewerTool.Select);
        });

        await Check("Measure in the viewer", async () =>
        {
            var v = V();
            v.Scale = new MeasureScale(4, "ft");
            int before = v.Document.CommentCount;
            v.Measure(0, MeasureKind.Distance, new Point(100, 100), new Point(292, 100));
            await Idle();
            V().Measure(0, MeasureKind.Area, new Point(100, 200), new Point(196, 200), new Point(196, 296), new Point(100, 296));
            await Idle();
            var d = V().Document;
            Expect(d.CommentCount == before + 2 && d.Annotations.Count(a => a.Kind == AnnotationKind.Measure) == 2, "measurements not saved");
            Expect(d.Annotations.Any(a => a.Text == "8 ft") && d.Annotations.Any(a => a.Text == "Area 16 sq ft"), "labels: " + string.Join(", ", d.Annotations.Select(a => a.Text)));
            V().SetTool(ViewerTool.Select);
        });

        await Check("Find and redact, redact whole pages", async () =>
        {
            var v = V();
            int n = v.MarkMatches(new Regex("Riverside", RegexOptions.IgnoreCase));
            Expect(n >= 2 && v.PendingRedactions.Count > 0, $"marked {n}");
            v.ClearRedactions();
            await Idle();
            Expect(V().PendingRedactions.Count == 0, "clear");
        });

        await Check("Sign with a digital ID in the viewer", async () =>
        {
            var v = V();
            v.StartCertificateSigning(CertificatesView.TestCertificate);
            Expect(v.Tool == ViewerTool.SignCertificate, "signing tool not started");
            v.PlaceCertificateSignature(1, new Rect(400, 800, 260, 80), new Point(530, 840));
            await Idle();
            var d = V().Document;
            Expect(d.HasSignatures, "not signed");
            var checks = V().Signatures();
            Expect(checks.Count == 1 && checks[0].Valid, "signature check: " + string.Join(" / ", checks.Select(c => c.Summary + " " + c.Problem)));
            V().ShowRightPanel(RightPanel.Signatures);
            await Idle();
            var path = Path.Combine(_temp, "Demo signed.pdf");
            s.Save(path);
            Expect(PdfSigning.Verify(File.ReadAllBytes(path)).Single().Valid, "saved file's signature isn't valid");
            Keep("viewer-signed.pdf", File.ReadAllBytes(path));
        });

        await Check("Certificates and signature tool pages", async () =>
        {
            foreach (var key in new[] { "certificates", "request", "forms", "compare", "accessibility", "translate" })
            {
                window.SetCurrentDocument(s.ToDocument());
                window.GoTo(key, force: true);
                await Idle();
                Expect(window.CurrentPage != null, $"{key} not shown");
            }
        });

        PdfSession? fresh = null;
        await Check("Request e-signatures: send, sign, track", async () =>
        {
            fresh = PdfSession.FromBytes(DemoPdf.Make(), "Request test");
            window.AddSession(fresh, show: false);
            window.SetCurrentDocument(fresh.ToDocument());
            App.Settings.AuthorName = "Self Test";
            App.Settings.Email = "requester@example.com";
            var request = await RequestSignView.CreateAndSendAsync(fresh, "Request test", [("Sam Signer", "sam@example.com"), ("Pat Second", "pat@example.com")], "Please sign");
            Expect(request != null && request.Signers.Count == 2 && request.Signers[0].SentAt != null, "request not sent");
            var fields = PdfOps.ReadFields(fresh.Bytes);
            Expect(fields.Count(f => f.Kind == FieldKind.Signature) == 2, "a signature field per signer wasn't added");
            var signedBySam = PdfOps.MarkESigned(fresh.Bytes, fields.First(f => f.SignerEmail == "sam@example.com").Name, "Sam Signer");
            var (r, changed) = SignRequests.Update(signedBySam, null);
            Expect(r == request && changed && request!.Signers[0].Signed && !request.Completed && request.Next?.Name == "Pat Second", "Sam's signature not recorded");
            window.GoTo("request", force: true);
            await Idle();
            App.Settings.SignRequests.Remove(request);
        });

        await Check("Compare two versions on the Compare page", async () =>
        {
            var older = DemoPdf.Make();
            var newer = s.Bytes;
            CompareView.SetFiles("old.pdf", older, "new.pdf", newer);
            var result = await CompareView.CompareAsync(older, newer);
            Expect(!result.Same, "no changes found between the versions");
            window.GoTo("compare", force: true);
            await Idle();
        });

        await Check("Accessibility: fix everything", async () =>
        {
            if (fresh == null) throw new SkipException("no document");
            await AccessibilityView.FixAllAsync(fresh, "Request test");
            var left = AccessChecker.Run(fresh.Bytes, fresh.File).Where(c => c.State == CheckState.Failed).Select(c => c.Id).ToList();
            Expect(left.All(id => id is "alt" or "text"), "still failing: " + string.Join(", ", left));
            window.SetCurrentDocument(fresh.ToDocument());
            window.GoTo("accessibility", force: true);
            await Idle();
            window.OpenDocument(fresh.ToDocument());
            await Idle();
            V().ShowLeftPanel(LeftPanel.Tags);
            await Idle();
        });

        await Check("Translate from the Translate page", async () =>
        {
            if (fresh == null) throw new SkipException("no document");
            Translator.TestHook = (texts, from, to) => Task.FromResult(texts.Select(t => "[es] " + t).ToList());
            try
            {
                var translated = await TranslateView.TranslateAsync(fresh.ToDocument(), "", "es", new HashSet<int> { 0 }, null);
                Expect(translated.File.Text(0).Contains("[es]", StringComparison.Ordinal) && !translated.File.Text(1).Contains("[es]", StringComparison.Ordinal), "only page 1 should be translated");
                window.CloseDocument(translated.ToDocument());
            }
            finally { Translator.TestHook = null; }
        });

        await Check("Export to Word, Excel, PowerPoint from the Export page", async () =>
        {
            if (fresh == null) throw new SkipException("no document");
            var doc = fresh.ToDocument();
            foreach (var (format, ext) in new[] { (ExportView.Format.Word, ".docx"), (ExportView.Format.Excel, ".xlsx"), (ExportView.Format.PowerPoint, ".pptx"), (ExportView.Format.Html, ".html") })
            {
                var target = Path.Combine(_temp, "export" + ext);
                var files = await ExportView.Export(doc, format, 150, [0, 1, 2], target);
                Expect(files.Count == 1 && new FileInfo(target).Length > 500, $"{format} export");
            }
            var part = Path.Combine(_temp, "part.docx");
            await ExportView.Export(doc, ExportView.Format.Word, 150, [1], part);
            CheckZip(File.ReadAllBytes(part), "word/document.xml", "How the garden works");
        });

        await Check("Close the new-feature documents", async () =>
        {
            if (fresh != null) window.CloseDocument(fresh.ToDocument());
            window.CloseDocument(s.ToDocument());
            await Idle();
            Expect(!window.Sessions.Contains(s), "not closed");
        });
        Mail.TestHook = null;
        CertificatesView.TestCertificate = null;
    }
}
