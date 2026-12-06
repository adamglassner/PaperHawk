using System.IO;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Merge PDFs and pictures into one PDF: add files, put them in order, combine.</summary>
public sealed class CombineView : UserControl
{
    public sealed record Item(string Name, byte[] Bytes, string Kind, int Pages);

    private static readonly List<Item> Remembered = [];
    public List<Item> Items => Remembered;
    private readonly StackPanel _list = new();
    private readonly TextBlock _summary = Ui.Text("", muted: true, size: 13);
    private Button _combine = null!;

    public CombineView()
    {
        var root = new StackPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(Ui.LabeledButton("Add files…", Ic.Add, AddWithDialog).Also(b => b.Margin = new Thickness(0, 0, 8, 0)));
        _combine = Ui.LabeledButton("Combine", Ic.Combine, () => Combine(), "PrimaryButton");
        buttons.Children.Add(_combine);
        root.Children.Add(ToolKit.Header(Ic.Combine, "Combine files", "Merge PDFs and pictures into one PDF. Drag files here or add them, then put them in order.", buttons));

        var addOpen = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        var w = MainWindow.Instance;
        if (w != null && w.Sessions.Count > 0)
        {
            addOpen.Children.Add(Ui.Text("Add an open document:", muted: true, size: 12.5).Also(t => t.Margin = new Thickness(0, 6, 8, 6)));
            foreach (var s in w.Sessions)
            {
                var target = s;
                addOpen.Children.Add(Ui.LabeledButton(s.FileName, Ic.Pdf, () => AddBytes(target.FileName, target.Bytes)).Also(b => b.Margin = new Thickness(0, 0, 6, 6)));
            }
            root.Children.Add(addOpen);
        }

        root.Children.Add(_summary.Also(s => s.Margin = new Thickness(2, 0, 0, 10)));
        root.Children.Add(new Border { Style = Ui.S("Card"), Padding = new Thickness(8), Child = _list });
        root.Children.Add(ToolKit.Soon("Word and Excel files", "Choose page ranges", "PDF portfolios").Also(s => ((FrameworkElement)s).Margin = new Thickness(0, 14, 0, 0)));
        Content = root;
        Refresh();
    }

    private void AddWithDialog() => AddFiles(FileActions.PickFiles(FileActions.PdfAndImageFilter, true, "Add files to combine"));

    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try { AddBytes(Path.GetFileName(path), File.ReadAllBytes(path), refresh: false); }
            catch (Exception ex) { HawkDialog.Error($"Couldn't add {Path.GetFileName(path)}", ex.Message); }
        }
        Refresh();
    }

    public void AddBytes(string name, byte[] bytes, bool refresh = true)
    {
        if (PdfOps.IsPdf(bytes))
        {
            if (PdfFile.NeedsPassword(bytes))
            {
                var pw = HawkDialog.Password("This PDF is protected", $"Enter the password for {name} to combine it.");
                if (pw == null) return;
                bytes = PdfFile.Unlock(bytes, pw);
            }
            Remembered.Add(new Item(name, bytes, "PDF", PdfOps.PageCount(bytes)));
        }
        else if (FileActions.IsImage(name)) Remembered.Add(new Item(name, bytes, "Picture", 1));
        else throw new InvalidDataException("Only PDFs and pictures can be combined so far.");
        if (refresh) Refresh();
    }

    private void Refresh()
    {
        _list.Children.Clear();
        int pages = Remembered.Sum(i => i.Pages);
        _summary.Text = Remembered.Count == 0 ? "No files yet." : $"{Remembered.Count} file{(Remembered.Count == 1 ? "" : "s")} · {pages} page{(pages == 1 ? "" : "s")} · {ToolKit.Size(Remembered.Sum(i => (long)i.Bytes.Length))}";
        if (_combine != null) _combine.IsEnabled = Remembered.Count > 0;
        if (Remembered.Count == 0)
        {
            var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 36, 0, 36) };
            empty.Children.Add(Ui.Icon(Ic.Upload, 28, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center));
            empty.Children.Add(Ui.Text("Drop PDFs and pictures here", size: 15, weight: FontWeights.SemiBold).Also(t => { t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 10, 0, 2); }));
            empty.Children.Add(Ui.Text("Or click Add files.", muted: true).Also(t => t.HorizontalAlignment = HorizontalAlignment.Center));
            _list.Children.Add(empty);
            return;
        }
        for (int i = 0; i < Remembered.Count; i++)
        {
            var item = Remembered[i];
            int index = i;
            var row = new DockPanel { Margin = new Thickness(10, 8, 6, 8) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            actions.Children.Add(Ui.IconAction(Ic.ChevronUp, "Move up", () => Move(index, -1), 13).Also(b => b.IsEnabled = index > 0));
            actions.Children.Add(Ui.IconAction(Ic.ChevronDown, "Move down", () => Move(index, 1), 13).Also(b => b.IsEnabled = index < Remembered.Count - 1));
            actions.Children.Add(Ui.IconAction(Ic.Dismiss, "Remove", () => { Remembered.RemoveAt(index); Refresh(); }, 13));
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            row.Children.Add(Ui.Text($"{i + 1}", muted: true, size: 13).Also(t => { t.Width = 26; t.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(t, Dock.Left); }));
            row.Children.Add(Ui.Icon(item.Kind == "PDF" ? Ic.Pdf : Ic.Image, 20, "Brush.Accent", true).Also(x => { x.Margin = new Thickness(0, 0, 12, 0); DockPanel.SetDock(x, Dock.Left); }));
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(Ui.Text(item.Name, size: 13.5, weight: FontWeights.SemiBold).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
            texts.Children.Add(Ui.Text($"{item.Kind} · {item.Pages} page{(item.Pages == 1 ? "" : "s")} · {ToolKit.Size(item.Bytes.Length)}", muted: true, size: 12));
            row.Children.Add(texts);
            _list.Children.Add(row);
            if (i < Remembered.Count - 1) _list.Children.Add(Ui.Separator(vertical: false).Also(s => s.Margin = new Thickness(10, 0, 10, 0)));
        }
    }

    private void Move(int index, int delta)
    {
        int to = index + delta;
        if (to < 0 || to >= Remembered.Count) return;
        var item = Remembered[index];
        Remembered.RemoveAt(index);
        Remembered.Insert(to, item);
        Refresh();
    }

    /// <summary>Combines the files into a new (unsaved) PDF and opens it.</summary>
    public PdfSession? Combine(bool show = true)
    {
        if (Remembered.Count == 0) { Toaster.Show("Add some files first."); return null; }
        try
        {
            var bytes = PdfOps.Combine(Remembered.Select(i => (i.Name, i.Bytes)));
            var name = Remembered.Count == 1 ? Path.GetFileNameWithoutExtension(Remembered[0].Name) : "Combined";
            var session = PdfSession.FromBytes(bytes, name);
            Remembered.Clear();
            MainWindow.Instance?.AddSession(session, show);
            Toaster.Show("Combined. Save the new PDF to keep it.");
            if (!show) Refresh();
            return session;
        }
        catch (Exception ex)
        {
            HawkDialog.Error("Couldn't combine the files", ex.Message);
            return null;
        }
    }
}
