using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

public enum FileFilter { All, Open, ThisWeek, Missing }

/// <summary>Your PDFs: the ones open now and the ones you opened recently, with filters and search. Clicking one opens
/// it in the viewer.</summary>
public sealed class FilesView : UserControl
{
    public FileFilter Filter { get; private set; } = FileFilter.All;
    public int RowCount { get; private set; }

    private readonly StackPanel _rows = new();
    private readonly Dictionary<FileFilter, RadioButton> _chips = [];
    private TextBox _search = null!;

    public static string Label(FileFilter f) => f switch
    {
        FileFilter.All => "All files",
        FileFilter.Open => "Open now",
        FileFilter.ThisWeek => "Opened this week",
        _ => "Missing",
    };

    /// <summary>One file in the list: an open PDF and/or a recent file.</summary>
    public sealed record Entry(string Name, string? Path, PdfSession? Session, DateTime Opened, int Page)
    {
        public bool Exists => Session != null || (Path != null && File.Exists(Path));
    }

    public static List<Entry> Entries()
    {
        var list = new List<Entry>();
        var sessions = MainWindow.Instance?.Sessions ?? [];
        foreach (var s in sessions) list.Add(new Entry(s.FileName, s.FilePath, s, DateTime.Now, 1));
        foreach (var r in App.Settings.RecentFiles)
            if (sessions.All(s => !string.Equals(s.FilePath, r.Path, StringComparison.OrdinalIgnoreCase)))
                list.Add(new Entry(Path.GetFileName(r.Path), r.Path, null, r.Opened, r.LastPage));
        return list;
    }

    public static bool Matches(Entry e, FileFilter f) => f switch
    {
        FileFilter.All => true,
        FileFilter.Open => e.Session != null,
        FileFilter.ThisWeek => e.Opened >= DateTime.Now.AddDays(-7),
        _ => !e.Exists,
    };

    public FilesView()
    {
        var root = new StackPanel();
        root.Children.Add(Header());
        var entries = Entries();
        var kpis = new UniformGrid { Rows = 1, Margin = new Thickness(0, 0, -14, 18) };
        kpis.Children.Add(Kpi("Files", entries.Count.ToString(), null));
        kpis.Children.Add(Kpi("Open now", entries.Count(e => e.Session != null).ToString(), "Brush.Accent"));
        kpis.Children.Add(Kpi("Unsaved changes", entries.Count(e => e.Session?.IsDirty == true).ToString(), "Brush.Warn"));
        kpis.Children.Add(Kpi("Signature requests", App.Settings.SignRequests.Count(r => !r.Completed).ToString(), null));
        root.Children.Add(kpis);

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var search = Ui.SearchField("Search by name or folder", out _search, 260);
        _search.TextChanged += (_, _) => Refresh();
        DockPanel.SetDock(search, Dock.Right);
        bar.Children.Add(search);
        var chips = new WrapPanel();
        foreach (var f in Enum.GetValues<FileFilter>())
        {
            var rb = new RadioButton { Style = Ui.S("ChipRadio"), Content = Label(f), GroupName = "FilesFilter", IsChecked = f == Filter, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(14, 6, 14, 6) };
            var filter = f;
            rb.Checked += (_, _) => { Filter = filter; Refresh(); };
            _chips[f] = rb;
            chips.Children.Add(rb);
        }
        bar.Children.Add(chips);
        root.Children.Add(bar);
        root.Children.Add(new Border { Style = Ui.S("Card"), Padding = new Thickness(6), Child = _rows });
        root.Children.Add(DropZone());
        Content = root;
        Refresh();
    }

    public void SetFilter(FileFilter filter)
    {
        Filter = filter;
        if (_chips.TryGetValue(filter, out var rb)) rb.IsChecked = true;
        Refresh();
    }

    private static FrameworkElement Header()
    {
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(Ui.LabeledButton("Create PDF", Ic.CreatePdf, () => MainWindow.Instance?.GoTo("create")).Also(b => b.Margin = new Thickness(0, 0, 8, 0)));
        right.Children.Add(Ui.LabeledButton("Open file…", Ic.Files, FileActions.OpenWithDialog, "PrimaryButton"));
        return ToolKit.Header(Ic.Files, "Files", "PDFs you have open and the ones you opened recently. Click one to open it.", right);
    }

    private static Border Kpi(string label, string value, string? brush)
    {
        var sp = new StackPanel();
        sp.Children.Add(Ui.Text(label, muted: true, size: 12.5));
        sp.Children.Add(Ui.Text(value, size: 26, weight: FontWeights.Bold, brushKey: brush).Also(t => { t.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont"); t.Margin = new Thickness(0, 4, 0, 0); }));
        return Ui.Card(sp).Also(c => c.Margin = new Thickness(0, 0, 14, 0));
    }

    private void Refresh()
    {
        _rows.Children.Clear();
        string q = _search?.Text.Trim() ?? "";
        var list = Entries().Where(e => Matches(e, Filter) && (q.Length == 0 || e.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || (e.Path?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false))).ToList();
        RowCount = list.Count;
        if (list.Count == 0)
            _rows.Children.Add(Ui.Wrap(Filter == FileFilter.All && q.Length == 0 ? "PDFs you open show up here. Open one with the button above, or drop it anywhere in this window." : "No files match.", muted: true, size: 13).Also(t => t.Margin = new Thickness(12, 10, 12, 10)));
        foreach (var e in list) _rows.Children.Add(Row(e));
    }

    private static Button Row(Entry e)
    {
        bool exists = e.Exists;
        var row = new DockPanel { Margin = new Thickness(6, 2, 6, 2) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        string size = e.Session != null ? ToolKit.Size(e.Session.Bytes.Length) : exists && e.Path != null ? ToolKit.Size(new FileInfo(e.Path).Length) : "Missing";
        if (e.Session != null) right.Children.Add(TagPill(e.Session.IsDirty ? "Unsaved" : "Open", e.Session.IsDirty ? "Brush.Warn" : "Brush.Accent"));
        right.Children.Add(Ui.Text(size, muted: true, size: 12).Also(t => { t.Width = 80; t.TextAlignment = TextAlignment.Right; }));
        right.Children.Add(Ui.Text(e.Session != null ? "Now" : When.Ago(e.Opened), muted: true, size: 12).Also(t => { t.Width = 150; t.TextAlignment = TextAlignment.Right; }));
        if (e.Session == null && e.Path != null)
        {
            var path = e.Path;
            right.Children.Add(Ui.IconAction(Ic.Dismiss, "Remove from this list", () =>
            {
                App.Settings.RecentFiles.RemoveAll(x => x.Path == path);
                App.Settings.Save();
                MainWindow.Instance?.GoTo("files", force: true);
            }, 12).Also(b => b.Margin = new Thickness(10, 0, 0, 0)));
        }
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        row.Children.Add(Ui.Icon(Ic.Pdf, 20, exists ? "Brush.Accent" : "Brush.TextMuted", true).Also(i => { i.Margin = new Thickness(0, 0, 12, 0); DockPanel.SetDock(i, Dock.Left); }));
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Ui.Text(e.Name, size: 13.5, weight: FontWeights.SemiBold).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
        texts.Children.Add(Ui.Text(e.Path != null ? Path.GetDirectoryName(e.Path) ?? "" : "Not saved yet", muted: true, size: 11.5).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
        row.Children.Add(texts);
        var b = new Button { Style = Ui.S("RowButton"), Content = row, MinHeight = 52, Padding = new Thickness(6, 4, 6, 4), IsEnabled = exists, ToolTip = exists ? e.Path ?? e.Name : "This file isn't there anymore." };
        b.Click += (_, _) =>
        {
            if (e.Session != null) MainWindow.Instance?.OpenDocument(e.Session.ToDocument());
            else if (e.Path != null) FileActions.OpenPath(e.Path);
        };
        System.Windows.Automation.AutomationProperties.SetName(b, e.Name);
        return b;
    }

    private static Border TagPill(string text, string brush)
    {
        var b = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        b.Child = Ui.Text(text, size: 11, weight: FontWeights.SemiBold, brushKey: brush);
        return b;
    }

    private static FrameworkElement DropZone()
    {
        var border = new Border { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1.5), Padding = new Thickness(24, 20, 24, 20), Margin = new Thickness(0, 18, 0, 0) };
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        sp.Children.Add(Ui.Icon(Ic.Upload, 18, "Brush.Accent").Also(i => i.Margin = new Thickness(0, 0, 10, 0)));
        sp.Children.Add(Ui.Text("Drop PDFs or pictures anywhere in this window to open them.", muted: true, size: 13));
        border.Child = sp;
        return border;
    }
}
