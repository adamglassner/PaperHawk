using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Accessibility check: runs the checks on the open PDF and fixes what fails, one at a time or all at once.</summary>
public sealed class AccessibilityView : UserControl
{
    public List<AccessCheck> Checks { get; } = [];

    public AccessibilityView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Accessibility, "Accessibility check", "Make sure people who use screen readers and keyboards can read and use this PDF."));
        root.Children.Add(ToolKit.TargetBar("accessibility", "Accessibility check"));
        var doc = ToolKit.Target;
        if (doc == null) { Content = root; return; }
        try { Checks = AccessChecker.Run(doc.Session.Bytes, doc.Session.File); }
        catch (Exception ex) { root.Children.Add(Ui.Text("Couldn't check this PDF: " + ex.Message, size: 13, brushKey: "Brush.Danger")); Content = root; return; }

        int failed = Checks.Count(c => c.State == CheckState.Failed), passed = Checks.Count(c => c.State == CheckState.Passed), manual = Checks.Count(c => c.State == CheckState.Manual);
        var summary = new DockPanel();
        if (failed > 0)
        {
            Button? fixAll = null;
            fixAll = Ui.LabeledButton("Fix everything I can", Ic.Sparkle, () => _ = ToolKit.Busy(fixAll!, "Fixing…", async () =>
            {
                await FixAllAsync(doc.Session, doc.Title);
                MainWindow.Instance?.GoTo("accessibility", force: true);
            }, "Couldn't fix it"), "PrimaryButton");
            DockPanel.SetDock(fixAll, Dock.Right);
            summary.Children.Add(fixAll);
        }
        var st = new StackPanel();
        st.Children.Add(Ui.Text(failed == 0 ? "No problems found" : $"{failed} problem{(failed == 1 ? "" : "s")} to fix", size: 17, weight: FontWeights.SemiBold));
        st.Children.Add(Ui.Text($"{passed} passed · {failed} failed · {manual} to check yourself", muted: true, size: 12.5));
        summary.Children.Add(st);
        root.Children.Add(Ui.Card(summary).Also(c => c.Margin = new Thickness(0, 0, 0, 16)));

        var list = new StackPanel();
        foreach (var c in Checks.OrderBy(c => c.State switch { CheckState.Failed => 0, CheckState.Manual => 2, _ => 1 }))
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
            var (glyph, brush) = c.State switch { CheckState.Passed => (Ic.CheckCircle, "Brush.Accent"), CheckState.Failed => (Ic.Warning, "Brush.Danger"), _ => (Ic.Eye, "Brush.TextMuted") };
            if (c.Fix != null && c.State == CheckState.Failed)
            {
                var check = c;
                Button? fix = null;
                fix = Ui.LabeledButton(c.Fix, null, () => _ = ToolKit.Busy(fix!, "Fixing…", async () =>
                {
                    if (await FixAsync(check.Id, doc.Session, doc.Title)) MainWindow.Instance?.GoTo("accessibility", force: true);
                }, "Couldn't fix it")).Also(b => { b.Padding = new Thickness(12, 4, 12, 4); b.MinHeight = 30; b.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(b, Dock.Right); });
                row.Children.Add(fix);
            }
            row.Children.Add(Ui.Icon(glyph, 18, brush, c.State != CheckState.Manual).Also(i => { i.Margin = new Thickness(0, 1, 12, 0); i.VerticalAlignment = VerticalAlignment.Top; DockPanel.SetDock(i, Dock.Left); }));
            var texts = new StackPanel();
            texts.Children.Add(Ui.Text(c.Title, size: 13.5, weight: FontWeights.SemiBold));
            texts.Children.Add(Ui.Wrap(c.Detail, muted: true, size: 12.5, lineHeight: 18));
            row.Children.Add(texts);
            list.Children.Add(row);
        }
        root.Children.Add(ToolKit.Card("Checks", Ic.Accessibility, null, list));
        var more = new WrapPanel();
        more.Children.Add(Ui.LabeledButton("See the tags (reading order)", Ic.Rows, () => { MainWindow.Instance?.OpenDocument(doc.Session.ToDocument()); if (MainWindow.Instance?.CurrentPage is ViewerView v) v.ShowLeftPanel(LeftPanel.Tags); }).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        more.Children.Add(Ui.LabeledButton("Read the page aloud", Ic.ReadAloud, () => MainWindow.Instance?.OpenDocument(doc.Session.ToDocument())).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        root.Children.Add(ToolKit.Card("Check it yourself", Ic.Eye, "Automatic checks can't judge everything. Look at the reading order and listen to the page the way a screen reader user would.", more));
        Content = root;
    }

    /// <summary>Fixes one problem. Returns true when it changed the PDF.</summary>
    public static async Task<bool> FixAsync(string id, PdfSession s, string title)
    {
        string lang = LanguageGuess();
        switch (id)
        {
            case "title":
            {
                var t = HawkDialog.Input("Document title", "What screen readers announce and PDF apps show as the window title.", title, "Save", glyph: Ic.Accessibility);
                if (string.IsNullOrWhiteSpace(t)) return false;
                var info = PdfOps.ReadInfo(s.Bytes);
                return FileActions.Apply(s, b => PdfOps.SetDisplayTitle(PdfOps.SetInfo(b, t.Trim(), info.Author, info.Subject, info.Keywords)), "Add a title");
            }
            case "showtitle": return FileActions.Apply(s, b => PdfOps.SetDisplayTitle(b), "Show the title");
            case "language":
            {
                var choices = HawkDialog.Choices(AccessChecker.Languages.Select(l => l.Name), Math.Max(0, Array.FindIndex(AccessChecker.Languages, l => l.Tag == lang)));
                if (!HawkDialog.Form("Document language", "The language most of the text is in.", choices, "Save", Ic.Translate)) return false;
                var tag = AccessChecker.Languages[choices.SelectedIndex].Tag;
                return FileActions.Apply(s, b => PdfOps.SetLanguage(b, tag), "Set the language");
            }
            case "tags":
            {
                var bytes = s.Bytes;
                var tagged = await Task.Run(() => AccessChecker.AutoTag(bytes, lang));
                return FileActions.Apply(s, _ => tagged, "Add tags");
            }
            case "text":
            {
                if (!Ocr.IsAvailable) { HawkDialog.Error("No text recognition", "Windows has no text recognition languages installed. Add one in Settings > Time & language > Language & region."); return false; }
                return await ScanView.MakeSearchable(s, null, everyPage: false) > 0;
            }
            case "alt": return DescribePictures(s);
            case "fields":
            {
                var tips = PdfOps.ReadFields(s.Bytes).Where(f => f.Tooltip.Trim().Length == 0).Select(f => f.Name).Distinct().ToDictionary(n => n, PdfOps.Humanize);
                return tips.Count > 0 && FileActions.Apply(s, b => PdfOps.SetFieldDetails(b, tips), "Add field descriptions");
            }
            case "taborder": return FileActions.Apply(s, b => PdfOps.SetTabOrder(b), "Fix the tab order");
            case "bookmarks":
            {
                var bytes = s.Bytes;
                int pages = s.File.PageCount;
                var heads = await Task.Run(() => AccessChecker.HeadingsFor(bytes, pages));
                if (heads.Count == 0) { HawkDialog.Info("No headings found", "PaperHawk makes bookmarks from headings (bigger text). This PDF doesn't seem to have any.", Ic.Bookmark); return false; }
                return FileActions.Apply(s, b => PdfOps.SetBookmarks(b, heads), "Add bookmarks");
            }
        }
        return false;
    }

    private static string LanguageGuess()
    {
        var culture = System.Globalization.CultureInfo.CurrentUICulture.Name;
        return AccessChecker.Languages.Any(l => l.Tag == culture) ? culture : "en-US";
    }

    /// <summary>Every automatic fix that needs no questions, in one go (title asked only if missing).</summary>
    public static async Task FixAllAsync(PdfSession s, string title)
    {
        var checks = AccessChecker.Run(s.Bytes, s.File).Where(c => c.State == CheckState.Failed).Select(c => c.Id).ToList();
        string lang = LanguageGuess();
        var bytes = s.Bytes;
        int pages = s.File.PageCount;
        bool needTitle = checks.Contains("title");
        string newTitle = title;
        if (needTitle && !SelfTest.IsRunning)
        {
            var t = HawkDialog.Input("Document title", "What screen readers announce. Every other fix is automatic.", title, "Fix everything", glyph: Ic.Accessibility);
            if (t == null) return;
            newTitle = t.Trim();
        }
        var result = await Task.Run(() =>
        {
            var b = bytes;
            if (checks.Contains("tags")) b = AccessChecker.AutoTag(b, lang);
            if (checks.Contains("language")) b = PdfOps.SetLanguage(b, lang);
            if (needTitle && newTitle.Length > 0) { var info = PdfOps.ReadInfo(b); b = PdfOps.SetInfo(b, newTitle, info.Author, info.Subject, info.Keywords); }
            if (checks.Contains("showtitle") || needTitle) b = PdfOps.SetDisplayTitle(b);
            if (checks.Contains("taborder")) b = PdfOps.SetTabOrder(b);
            if (checks.Contains("fields"))
            {
                var tips = PdfOps.ReadFields(b).Where(f => f.Tooltip.Trim().Length == 0).Select(f => f.Name).Distinct().ToDictionary(n => n, PdfOps.Humanize);
                if (tips.Count > 0) b = PdfOps.SetFieldDetails(b, tips);
            }
            if (checks.Contains("bookmarks"))
            {
                var heads = AccessChecker.HeadingsFor(b, pages);
                if (heads.Count > 0) b = PdfOps.SetBookmarks(b, heads);
            }
            return b;
        });
        FileActions.Apply(s, _ => result, "Fix accessibility");
        if (checks.Contains("text") && Ocr.IsAvailable) await ScanView.MakeSearchable(s, null, everyPage: false);
        int left = AccessChecker.Run(s.Bytes, s.File).Count(c => c.State == CheckState.Failed);
        Toaster.Show(left == 0 ? "Fixed. Save to keep it." : $"Fixed what could be fixed automatically. {left} still need{(left == 1 ? "s" : "")} you.");
    }

    private static bool DescribePictures(PdfSession s)
    {
        var figures = PdfOps.ReadFigures(s.Bytes);
        if (figures.Count == 0) return false;
        var body = new StackPanel { Width = 440 };
        var boxes = new List<TextBox>();
        foreach (var (index, page, alt) in figures.Take(30))
        {
            var tb = new TextBox { Text = alt, AcceptsReturn = false };
            boxes.Add(tb);
            body.Children.Add(HawkDialog.Field($"Picture {index + 1}" + (page >= 0 ? $" (page {page + 1})" : ""), tb));
        }
        var scroll = new ScrollViewer { Content = body, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (!HawkDialog.Form("Describe the pictures", "A short description of each picture for people who can't see it. Leave decorative pictures empty.", scroll, "Save", Ic.Image)) return false;
        var alts = new Dictionary<int, string>();
        for (int i = 0; i < boxes.Count; i++) alts[figures[i].Index] = boxes[i].Text;
        return FileActions.Apply(s, b => PdfOps.SetFigureAlt(b, alts), "Describe pictures");
    }
}
