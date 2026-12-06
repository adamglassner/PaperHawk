using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Compare files: an older and a newer version, compared word by word (and picture by picture for scans),
/// with every change listed, side-by-side pages with the changes marked, and a marked copy of the new version.</summary>
public sealed class CompareView : UserControl
{
    private static (string Name, byte[] Bytes)? _old, _new;
    private static CompareResult? _result;
    public static CompareResult? LastResult => _result;

    private readonly StackPanel _results = new();

    public CompareView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Compare, "Compare files", "See exactly what changed between two versions of a PDF."));
        // Default the new version to the open PDF.
        if (_new == null && ToolKit.Target is { } doc) _new = (doc.FileName, doc.Session.Bytes);
        var pick = new Grid();
        pick.ColumnDefinitions.Add(new ColumnDefinition());
        pick.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        pick.ColumnDefinitions.Add(new ColumnDefinition());
        pick.Children.Add(Slot("Older version", _old, v => _old = v).At(0));
        pick.Children.Add(Slot("Newer version", _new, v => _new = v).At(2));
        root.Children.Add(pick);
        var buttons = new WrapPanel { Margin = new Thickness(0, 16, 0, 16) };
        Button? go = null;
        go = Ui.LabeledButton("Compare", Ic.Compare, () => _ = ToolKit.Busy(go!, "Comparing…", async () =>
        {
            if (_old == null || _new == null) { HawkDialog.Info("Choose two PDFs", "Pick the older and the newer version first.", Ic.Compare); return; }
            _result = await CompareAsync(_old.Value.Bytes, _new.Value.Bytes);
            ShowResults();
        }, "Couldn't compare"), "PrimaryButton");
        buttons.Children.Add(go.Also(b => b.Margin = new Thickness(0, 0, 8, 0)));
        buttons.Children.Add(Ui.LabeledButton("Swap", Ic.Swap, () => { (_old, _new) = (_new, _old); _result = null; MainWindow.Instance?.GoTo("compare", force: true); }));
        root.Children.Add(buttons);
        root.Children.Add(_results);
        Content = root;
        if (_result != null) ShowResults();
    }

    public static async Task<CompareResult> CompareAsync(byte[] oldBytes, byte[] newBytes)
    {
        return await Task.Run(() =>
        {
            using var a = PdfFile.Load(oldBytes);
            using var b = PdfFile.Load(newBytes);
            return PdfCompare.Compare(a, b);
        });
    }

    /// <summary>For the self-test.</summary>
    public static void SetFiles(string oldName, byte[] oldBytes, string newName, byte[] newBytes) { _old = (oldName, oldBytes); _new = (newName, newBytes); _result = null; }

    private static FrameworkElement Slot(string label, (string Name, byte[] Bytes)? current, Action<(string, byte[])> set)
    {
        var sp = new StackPanel();
        sp.Children.Add(Ui.Text(label.ToUpperInvariant(), size: 11, weight: FontWeights.SemiBold, brushKey: "Brush.TextMuted"));
        sp.Children.Add(Ui.Text(current?.Name ?? "Not chosen", size: 15, weight: FontWeights.SemiBold).Also(t => { t.Margin = new Thickness(0, 6, 0, 2); t.TextTrimming = TextTrimming.CharacterEllipsis; }));
        sp.Children.Add(Ui.Text(current != null ? ToolKit.Size(current.Value.Bytes.Length) : "Choose a PDF file or one that's open", muted: true, size: 12));
        var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        row.Children.Add(Ui.LabeledButton("Choose file…", Ic.Files, () =>
        {
            var f = FileActions.PickFiles(FileActions.PdfFilter, false, $"Choose the {label.ToLowerInvariant()}").FirstOrDefault();
            if (f == null) return;
            try
            {
                var bytes = File.ReadAllBytes(f);
                if (PdfFile.NeedsPassword(bytes)) { HawkDialog.Error("This PDF has a password", "Open it in PaperHawk first, then choose it from the open PDFs."); return; }
                set((Path.GetFileName(f), bytes));
                _result = null;
                MainWindow.Instance?.GoTo("compare", force: true);
            }
            catch (Exception ex) { HawkDialog.Error("Couldn't read that file", ex.Message); }
        }).Also(b => b.Margin = new Thickness(0, 0, 8, 6)));
        var open = MainWindow.Instance?.Sessions ?? [];
        if (open.Count > 0)
        {
            Button? fromOpen = null;
            fromOpen = Ui.LabeledButton("Open PDFs", Ic.ChevronDown, () =>
            {
                var menu = new ContextMenu { PlacementTarget = fromOpen, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                foreach (var s in open)
                {
                    var target = s;
                    var item = new MenuItem { Header = s.FileName };
                    item.Click += (_, _) => { set((target.FileName, target.Bytes)); _result = null; MainWindow.Instance?.GoTo("compare", force: true); };
                    menu.Items.Add(item);
                }
                menu.IsOpen = true;
            });
            row.Children.Add(fromOpen.Also(b => b.Margin = new Thickness(0, 0, 8, 6)));
        }
        sp.Children.Add(row);
        return Ui.Card(sp);
    }

    private void ShowResults()
    {
        _results.Children.Clear();
        if (_result is not { } r || _old == null || _new == null) return;
        var summary = new StackPanel();
        string headline = r.Same ? "No differences in the text." : $"{r.Changes.Count} change{(r.Changes.Count == 1 ? "" : "s")}: {r.Inserted} added, {r.Deleted} deleted, {r.Replaced} replaced.";
        summary.Children.Add(Ui.Text(headline, size: 15, weight: FontWeights.SemiBold));
        string pages = r.OldPages == r.NewPages ? $"Both have {r.NewPages} page{(r.NewPages == 1 ? "" : "s")}." : $"The older version has {r.OldPages} pages, the newer one {r.NewPages}.";
        summary.Children.Add(Ui.Text($"{pages} {r.OldWords:N0} words before, {r.NewWords:N0} after.", muted: true, size: 12.5).Also(t => t.Margin = new Thickness(0, 4, 0, 10)));
        var actions = new WrapPanel();
        actions.Children.Add(Ui.LabeledButton("Open the newer version with changes marked", Ic.Highlight, () =>
        {
            try
            {
                var marked = PdfCompare.MarkedCopy(_new.Value.Bytes, r);
                var s = PdfSession.FromBytes(marked, Path.GetFileNameWithoutExtension(_new.Value.Name) + " (compared)");
                MainWindow.Instance?.AddSession(s, show: false);
                MainWindow.Instance?.OpenDocument(s.ToDocument(), null, RightPanel.Comments);
            }
            catch (Exception ex) { HawkDialog.Error("Couldn't mark the changes", ex.Message); }
        }, "PrimaryButton").Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        actions.Children.Add(Ui.LabeledButton("Show visual differences", Ic.Eye, () => ShowPages(-1, visual: true)).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        summary.Children.Add(actions);
        _results.Children.Add(Ui.Card(summary).Also(c => c.Margin = new Thickness(0, 0, 0, 16)));

        var list = new StackPanel();
        foreach (var c in r.Changes.Take(300))
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var head = new DockPanel();
            int page = c.NewPage >= 0 ? c.NewPage : c.OldPage;
            head.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Show" }.Also(b => { DockPanel.SetDock(b, Dock.Right); b.Click += (_, _) => ShowPages(page, visual: false); }));
            head.Children.Add(Ui.Text($"{(c.Kind switch { ChangeKind.Inserted => "Added", ChangeKind.Deleted => "Deleted", _ => "Changed" })} · page {page + 1}", size: 12, weight: FontWeights.SemiBold, brushKey: "Brush.TextMuted"));
            row.Children.Add(head);
            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            if (c.Old.Count > 0) tb.Inlines.Add(new System.Windows.Documents.Run(Short(c.OldText)) { TextDecorations = TextDecorations.Strikethrough, Background = new SolidColorBrush(Color.FromArgb(0x40, 0xE5, 0x48, 0x4D)) });
            if (c.Old.Count > 0 && c.New.Count > 0) tb.Inlines.Add(new System.Windows.Documents.Run("  →  "));
            if (c.New.Count > 0) tb.Inlines.Add(new System.Windows.Documents.Run(Short(c.NewText)) { Background = new SolidColorBrush(Color.FromArgb(0x50, 0x2F, 0xB3, 0x5A)) });
            row.Children.Add(tb);
            list.Children.Add(row);
        }
        if (r.Changes.Count > 300) list.Children.Add(Ui.Text($"…and {r.Changes.Count - 300} more. Open the marked copy to see them all.", muted: true, size: 12.5));
        if (!r.Same) _results.Children.Add(ToolKit.Card("Changes", Ic.Rows, null, list));
    }

    private static string Short(string s) => s.Length > 400 ? s[..397] + "…" : s;

    /// <summary>The two versions of a page side by side with the changes marked.</summary>
    private void ShowPages(int page, bool visual)
    {
        if (_result is not { } r || _old == null || _new == null) return;
        using var a = PdfFile.Load(_old.Value.Bytes);
        using var b = PdfFile.Load(_new.Value.Bytes);
        if (page < 0)
        {
            // First page that looks different.
            page = 0;
            for (int i = 0; i < Math.Min(a.PageCount, b.PageCount); i++) if (PdfCompare.VisualDifferences(a, i, b, i).Count > 0) { page = i; break; }
        }
        int pa = Math.Min(page, a.PageCount - 1), pb = Math.Min(page, b.PageCount - 1);
        var oldMarks = r.Changes.SelectMany(c => c.Old).Where(w => w.Page == pa).Select(w => w.Box).ToList();
        var newMarks = r.Changes.SelectMany(c => c.New).Where(w => w.Page == pb).Select(w => w.Box).ToList();
        if (visual) newMarks = PdfCompare.VisualDifferences(a, pa, b, pb);
        var grid = new Grid { Width = 820 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(PagePicture(a, pa, oldMarks, Color.FromArgb(0x55, 0xE5, 0x48, 0x4D), "Older").At(0));
        grid.Children.Add(PagePicture(b, pb, newMarks, Color.FromArgb(0x55, 0x2F, 0xB3, 0x5A), "Newer").At(2));
        HawkDialog.Form($"Page {page + 1}", visual ? "Areas that look different are marked on the newer page." : "Deleted text is marked red, added text green.", new Viewbox { Width = 500, Child = grid }, "Close", Ic.Compare, cancel: "Back");
    }

    private static FrameworkElement PagePicture(PdfFile file, int page, List<Rect> marks, Color color, string label)
    {
        var size = file.PageSizes[page];
        var canvas = new Grid { Width = size.Width, Height = size.Height, Background = Brushes.White };
        canvas.Children.Add(new Image { Source = file.Render(page, 1.5), Stretch = Stretch.Fill });
        var layer = new Canvas();
        var brush = new SolidColorBrush(color);
        foreach (var m in marks.Where(m => !m.IsEmpty))
        {
            var b = new Border { Width = m.Width + 2, Height = m.Height + 2, Background = brush };
            Canvas.SetLeft(b, m.X - 1);
            Canvas.SetTop(b, m.Y - 1);
            layer.Children.Add(b);
        }
        canvas.Children.Add(layer);
        var sp = new StackPanel();
        sp.Children.Add(Ui.Text(label, muted: true, size: 12).Also(t => t.Margin = new Thickness(0, 0, 0, 4)));
        sp.Children.Add(new Viewbox { Child = canvas, MaxHeight = 520 });
        return sp;
    }
}
