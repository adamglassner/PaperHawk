using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Every page as a thumbnail: select pages, then rotate, delete, move, insert, extract or split them.</summary>
public sealed class OrganizeView : UserControl
{
    private readonly WrapPanel _grid = new();
    private readonly List<Border> _cards = [];
    private readonly List<Image> _pictures = [];
    private readonly SortedSet<int> _selected = [];
    private readonly TextBlock _summary = Ui.Text("", muted: true, size: 13);
    private int _anchor = -1;
    private int _version;
    private PdfSession? _session;

    public IReadOnlyCollection<int> Selected => _selected;
    public int ThumbCount => _cards.Count;
    public PdfSession? Session => _session;

    public OrganizeView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Pages, "Organize pages", "Select pages, then rotate, move, delete, insert or save them as a new PDF."));
        root.Children.Add(ToolKit.TargetBar("organize", "Organize pages"));
        _session = ToolKit.Target.Session;
        if (_session == null)
        {
            root.Children.Add(Empty());
            Content = root;
            return;
        }
        root.Children.Add(Toolbar());
        root.Children.Add(_summary.Also(s => s.Margin = new Thickness(2, 0, 0, 12)));
        root.Children.Add(_grid);
        Content = root;
        _session.Changed += OnChanged;
        Unloaded += (_, _) => { if (_session != null) _session.Changed -= OnChanged; _version++; };
        Focusable = true;
        Build();
    }

    private static FrameworkElement Empty()
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 30, 0, 30) };
        sp.Children.Add(Ui.Icon(Ic.Pages, 32, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center));
        sp.Children.Add(Ui.Text("Open a PDF to organize its pages", size: 16, weight: FontWeights.SemiBold).Also(t => { t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 10, 0, 4); }));
        sp.Children.Add(Ui.Text("Or make a PDF copy of the sample above to try it.", muted: true).Also(t => t.HorizontalAlignment = HorizontalAlignment.Center));
        sp.Children.Add(Ui.LabeledButton("Open a PDF…", Ic.Files, FileActions.OpenWithDialog, "PrimaryButton").Also(b => { b.HorizontalAlignment = HorizontalAlignment.Center; b.Margin = new Thickness(0, 16, 0, 0); }));
        return Ui.Card(sp);
    }

    private FrameworkElement Toolbar()
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        void Add(string label, string glyph, Action click, string style = "GhostButton")
            => wrap.Children.Add(Ui.LabeledButton(label, glyph, click, style).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        Add("Select all", Ic.CheckCircle, SelectAll);
        Add("Rotate left", Ic.RotateCcw, () => RotateSelected(-90));
        Add("Rotate right", Ic.RotateCw, () => RotateSelected(90));
        Add("Move earlier", Ic.ChevronLeft, () => MoveSelected(-1));
        Add("Move later", Ic.ChevronRight, () => MoveSelected(1));
        Add("Insert blank page", Ic.Add, InsertBlank);
        Add("Insert from file…", Ic.Upload, InsertFromFile);
        Add("Save selected as PDF…", Ic.Export, ExtractSelected);
        Add("Split…", Ic.Compare, Split);
        Add("Delete", Ic.Delete, () => DeleteSelected());
        Add("Undo", Ic.Undo, () => _session?.Undo());
        Add("Save", Ic.Save, () => { if (_session != null) FileActions.Save(_session); }, "PrimaryButton");
        return wrap;
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        if (_session == null) return;
        _selected.RemoveWhere(i => i >= _session.File.PageCount);
        MainWindow.Instance?.SetCurrentDocument(_session.ToDocument());
        Build();
    }

    private void Build()
    {
        if (_session == null) return;
        _version++;
        _grid.Children.Clear();
        _cards.Clear();
        _pictures.Clear();
        var file = _session.File;
        for (int i = 0; i < file.PageCount; i++)
        {
            var size = file.PageSizes[i];
            double scale = Math.Min(150 / size.Width, 190 / size.Height);
            var picture = new Image { Width = size.Width * scale, Height = size.Height * scale, Stretch = Stretch.Fill };
            _pictures.Add(picture);
            var paper = new Border { Background = Brushes.White, Child = picture, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 8, ShadowDepth = 1, Opacity = 0.2 } };
            var holder = new Grid { Width = 160, Height = 200 };
            holder.Children.Add(paper);
            var sp = new StackPanel();
            sp.Children.Add(holder);
            sp.Children.Add(Ui.Text($"{i + 1}", size: 12.5, weight: FontWeights.SemiBold).Also(t => { t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 8, 0, 0); }));
            var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(2.5), Padding = new Thickness(10, 10, 10, 8), Margin = new Thickness(0, 0, 12, 12), Child = sp, Cursor = Cursors.Hand };
            int index = i;
            card.MouseLeftButtonUp += (_, e) => Click(index, Keyboard.Modifiers);
            card.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) MainWindow.Instance?.OpenDocument(_session.ToDocument(), index + 1); };
            card.ToolTip = $"Page {i + 1}. Click to select, Ctrl+click to add, Shift+click for a range, double-click to open.";
            System.Windows.Automation.AutomationProperties.SetName(card, $"Page {i + 1}");
            _cards.Add(card);
            _grid.Children.Add(card);
        }
        UpdateSelection();
        _ = LoadPicturesAsync(_version);
    }

    private async Task LoadPicturesAsync(int version)
    {
        if (_session == null) return;
        var file = _session.File;
        for (int i = 0; i < _pictures.Count; i++)
        {
            int index = i;
            BitmapSource? bmp = null;
            try { bmp = await Task.Run(() => file.Render(index, 0.35)); }
            catch { /* leave blank */ }
            if (version != _version) return;
            _pictures[i].Source = bmp;
        }
    }

    private void Click(int index, ModifierKeys mods)
    {
        if (mods.HasFlag(ModifierKeys.Shift) && _anchor >= 0)
        {
            _selected.Clear();
            for (int i = Math.Min(_anchor, index); i <= Math.Max(_anchor, index); i++) _selected.Add(i);
        }
        else if (mods.HasFlag(ModifierKeys.Control))
        {
            if (!_selected.Remove(index)) _selected.Add(index);
            _anchor = index;
        }
        else
        {
            _selected.Clear();
            _selected.Add(index);
            _anchor = index;
        }
        UpdateSelection();
    }

    public void SelectPages(IEnumerable<int> pages)
    {
        _selected.Clear();
        foreach (var p in pages) _selected.Add(p);
        _anchor = _selected.Count > 0 ? _selected.Min : -1;
        UpdateSelection();
    }

    public void SelectAll() => SelectPages(Enumerable.Range(0, _cards.Count));

    private void UpdateSelection()
    {
        for (int i = 0; i < _cards.Count; i++)
        {
            bool on = _selected.Contains(i);
            _cards[i].SetResourceReference(Border.BorderBrushProperty, on ? "Brush.Accent" : "Brush.Transparent");
            _cards[i].SetResourceReference(Border.BackgroundProperty, on ? "Brush.AccentSoft" : "Brush.Transparent");
        }
        int n = _cards.Count;
        _summary.Text = _selected.Count == 0
            ? $"{n} page{(n == 1 ? "" : "s")}. Click a page to select it."
            : $"{_selected.Count} of {n} page{(n == 1 ? "" : "s")} selected" + (_session?.IsDirty == true ? "  ·  unsaved changes" : "");
    }

    private bool Need()
    {
        if (_selected.Count > 0) return true;
        Toaster.Show("Select one or more pages first.");
        return false;
    }

    private string Pages() => _selected.Count == 1 ? $"page {_selected.Min + 1}" : $"{_selected.Count} pages";

    public void RotateSelected(int degrees)
    {
        if (_session == null || !Need()) return;
        var pages = _selected.ToList();
        FileActions.Apply(_session, b => PdfOps.Rotate(b, pages, degrees), $"Rotate {Pages()}");
    }

    public bool DeleteSelected(bool ask = true)
    {
        if (_session == null || !Need()) return false;
        var pages = _selected.ToList();
        if (pages.Count >= _cards.Count) { HawkDialog.Info("Can't delete every page", "A PDF needs at least one page. Keep at least one, or close the document instead."); return false; }
        if (ask && !HawkDialog.Confirm($"Delete {Pages()}?", "You can undo this until you save.", "Delete", "Cancel", Ic.Delete, danger: true)) return false;
        string what = $"Delete {Pages()}";
        _selected.Clear();
        return FileActions.Apply(_session, b => PdfOps.Delete(b, pages), what);
    }

    /// <summary>Moves the selected pages one place earlier (-1) or later (+1).</summary>
    public void MoveSelected(int delta)
    {
        if (_session == null || !Need()) return;
        int n = _cards.Count;
        var order = Enumerable.Range(0, n).ToList();
        var sel = _selected.ToList();
        if (delta < 0 && sel[0] == 0) return;
        if (delta > 0 && sel[^1] == n - 1) return;
        foreach (var p in delta < 0 ? sel : Enumerable.Reverse(sel))
        {
            int at = order.IndexOf(p);
            order.RemoveAt(at);
            order.Insert(at + delta, p);
        }
        var newSel = sel.Select(p => order.IndexOf(p)).ToList();
        string what = $"Move {Pages()}";
        if (FileActions.Apply(_session, b => PdfOps.Reorder(b, order), what)) SelectPages(newSel);
    }

    public void InsertBlank()
    {
        if (_session == null) return;
        int at = _selected.Count > 0 ? _selected.Max + 1 : _cards.Count;
        if (FileActions.Apply(_session, b => PdfOps.InsertBlank(b, at), "Insert a blank page")) SelectPages([at]);
    }

    private void InsertFromFile()
    {
        if (_session == null) return;
        var files = FileActions.PickFiles(FileActions.PdfAndImageFilter, true, "Insert pages from…");
        if (files.Length == 0) return;
        try
        {
            var parts = files.Select(f => (Path.GetFileName(f), File.ReadAllBytes(f))).ToList();
            var other = parts.Count == 1 && PdfOps.IsPdf(parts[0].Item2) ? parts[0].Item2 : PdfOps.Combine(parts);
            if (PdfFile.NeedsPassword(other)) { HawkDialog.Error("That PDF is protected", "Open it first and remove its password (Protect), then insert it."); return; }
            int at = _selected.Count > 0 ? _selected.Max + 1 : _cards.Count;
            int count = PdfOps.PageCount(other);
            if (FileActions.Apply(_session, b => PdfOps.Insert(b, at, other), $"Insert {count} page{(count == 1 ? "" : "s")}"))
                SelectPages(Enumerable.Range(at, count));
        }
        catch (Exception ex) { HawkDialog.Error("Couldn't insert those pages", ex.Message); }
    }

    private void ExtractSelected()
    {
        if (_session == null || !Need()) return;
        try
        {
            var bytes = PdfOps.Extract(_session.Bytes, _selected);
            var name = $"{Path.GetFileNameWithoutExtension(_session.FileName)} - {(_selected.Count == 1 ? $"page {_selected.Min + 1}" : "pages")}.pdf";
            if (FileActions.SaveBytes(bytes, name) is { } path) Toaster.Show($"Saved {Path.GetFileName(path)}.");
        }
        catch (Exception ex) { HawkDialog.Error("Couldn't save those pages", ex.Message); }
    }

    private void Split()
    {
        if (_session == null) return;
        var choices = HawkDialog.Choices(["Every page", "Every 2 pages", "Every 5 pages", "Every 10 pages", "In half"], 0);
        if (!HawkDialog.Form("Split into several PDFs", $"{_cards.Count} pages. The parts are saved in a folder you choose, next to each other.", choices, "Choose folder…", Ic.Compare)) return;
        int per = choices.SelectedIndex switch { 0 => 1, 1 => 2, 2 => 5, 3 => 10, _ => (int)Math.Ceiling(_cards.Count / 2.0) };
        var folder = FileActions.PickFolder("Where should the parts go?");
        if (folder == null) return;
        try
        {
            var written = SplitTo(folder, per);
            Toaster.Show($"Saved {written.Count} PDFs.");
        }
        catch (Exception ex) { HawkDialog.Error("Couldn't split the PDF", ex.Message); }
    }

    /// <summary>Writes the parts to <paramref name="folder"/>; returns their paths.</summary>
    public List<string> SplitTo(string folder, int pagesPerPart)
    {
        var parts = PdfOps.Split(_session!.Bytes, pagesPerPart);
        var name = Path.GetFileNameWithoutExtension(_session.FileName);
        var paths = new List<string>();
        for (int i = 0; i < parts.Count; i++)
        {
            int first = i * pagesPerPart + 1, last = Math.Min(_cards.Count, first + pagesPerPart - 1);
            var path = Path.Combine(folder, first == last ? $"{name} - page {first}.pdf" : $"{name} - pages {first}-{last}.pdf");
            File.WriteAllBytes(path, parts[i]);
            paths.Add(path);
        }
        return paths;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) { base.OnPreviewKeyDown(e); return; }
        if (e.Key == Key.Delete && _selected.Count > 0) { DeleteSelected(); e.Handled = true; }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { SelectAll(); e.Handled = true; }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { _session?.Undo(); e.Handled = true; }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _session != null) { FileActions.Save(_session); e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }
}
