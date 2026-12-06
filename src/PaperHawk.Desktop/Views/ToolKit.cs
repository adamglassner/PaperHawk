using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Pieces shared by the tool pages (Organize, Combine, Export, Create, Protect, Scan &amp; OCR, Edit, Fill &amp; Sign).</summary>
public static class ToolKit
{
    public static FrameworkElement Header(string glyph, string title, string tagline, UIElement? right = null, string? pill = null)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 22) };
        if (right != null) { DockPanel.SetDock(right, Dock.Right); header.Children.Add(right); }
        var tile = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 16, 0) };
        tile.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        tile.Child = Ui.Icon(glyph, 24, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center);
        header.Children.Add(tile);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = title, Style = Ui.S("PageTitle") });
        if (pill != null) row.Children.Add(Ui.Pill(pill).Also(p => p.Margin = new Thickness(12, 0, 0, 0)));
        titles.Children.Add(row);
        titles.Children.Add(new TextBlock { Text = tagline, Style = Ui.S("Muted"), FontSize = 14, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        header.Children.Add(titles);
        return header;
    }

    /// <summary>A card with a title (and icon), an optional description and content.</summary>
    public static Border Card(string title, string? glyph, string? description, UIElement body, UIElement? right = null)
    {
        var sp = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, description == null ? 12 : 4) };
        if (right != null) { DockPanel.SetDock(right, Dock.Right); head.Children.Add(right); }
        if (glyph != null) head.Children.Add(Ui.Icon(glyph, 17, "Brush.Accent").Also(i => { i.Margin = new Thickness(0, 0, 10, 0); DockPanel.SetDock(i, Dock.Left); }));
        head.Children.Add(new TextBlock { Text = title, Style = Ui.S("CardTitle"), VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(head);
        if (description != null) sp.Children.Add(Ui.Wrap(description, muted: true, size: 13, lineHeight: 19).Also(t => t.Margin = new Thickness(0, 0, 0, 14)));
        sp.Children.Add(body);
        return Ui.Card(sp).Also(c => c.Margin = new Thickness(0, 0, 0, 16));
    }

    /// <summary>A row of "coming soon" chips for planned pieces of a tool.</summary>
    public static FrameworkElement Soon(params string[] features)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        wrap.Children.Add(Ui.Text("Coming soon:", muted: true, size: 12.5).Also(t => { t.Margin = new Thickness(0, 6, 8, 6); }));
        foreach (var f in features)
        {
            var chip = new Button { Style = Ui.S("GhostButton"), Content = f, Padding = new Thickness(10, 4, 10, 4), MinHeight = 28, Margin = new Thickness(0, 0, 6, 6), Opacity = 0.75, Tag = f };
            chip.Click += (s, _) => Toaster.Soon(s);
            wrap.Children.Add(chip);
        }
        return wrap;
    }

    /// <summary>The document the tool pages work on (the one open in the viewer), or null when no PDF is open.</summary>
    public static PdfDocument? Target => MainWindow.Instance?.CurrentDocument;

    /// <summary>The document the tool works on, with a way to pick another (open documents, Open a PDF…).</summary>
    public static FrameworkElement TargetBar(string pageKey, string toolName)
    {
        var doc = Target;
        var border = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(16, 12, 12, 12), Margin = new Thickness(0, 0, 0, 18) };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceAlt");
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var dock = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button? change = null;
        if (doc == null)
            change = Ui.LabeledButton("Open a PDF…", Ic.Files, () => OpenFor(pageKey), "PrimaryButton");
        else
            change = Ui.LabeledButton("Choose another…", Ic.ChevronDown, () => ShowPicker(change!, pageKey));
        buttons.Children.Add(change);
        DockPanel.SetDock(buttons, Dock.Right);
        dock.Children.Add(buttons);
        dock.Children.Add(Ui.Icon(doc?.IsScan == true ? Ic.Scan : Ic.Pdf, 22, doc == null ? "Brush.TextMuted" : null, true).Also(i => { if (doc != null) i.Foreground = Ui.Hex(doc.Color); i.Margin = new Thickness(0, 0, 12, 0); DockPanel.SetDock(i, Dock.Left); }));
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (doc == null)
        {
            texts.Children.Add(Ui.Text("No PDF open", size: 14.5, weight: FontWeights.SemiBold));
            texts.Children.Add(Ui.Text($"Open a PDF to use {toolName}. You can also drop one anywhere in this window.", muted: true, size: 12).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
        }
        else
        {
            texts.Children.Add(Ui.Text("Working on", muted: true, size: 11.5));
            texts.Children.Add(Ui.Text(doc.Title + (doc.Session.IsDirty ? "  •" : ""), size: 14.5, weight: FontWeights.SemiBold).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
            texts.Children.Add(Ui.Text($"{doc.FileName} · {doc.PageCountText} · {doc.SizeText}", muted: true, size: 12).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
        }
        dock.Children.Add(texts);
        border.Child = dock;
        return border;
    }

    /// <summary>Asks for a PDF, opens it without leaving the tool page, and shows the page again for it.</summary>
    public static PdfSession? OpenFor(string pageKey)
    {
        var w = MainWindow.Instance;
        if (w == null) return null;
        var file = FileActions.PickFiles(FileActions.PdfFilter, false, "Open a PDF").FirstOrDefault();
        if (file == null) return null;
        if (FileActions.OpenPath(file, show: false) is not { } session) return null;
        w.AddSession(session, show: false);
        w.SetCurrentDocument(session.ToDocument());
        w.GoTo(pageKey, force: true);
        return session;
    }

    private static void ShowPicker(FrameworkElement anchor, string pageKey)
    {
        var w = MainWindow.Instance;
        if (w == null) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        foreach (var s in w.Sessions)
        {
            var target = s;
            Add((s.IsDirty ? "• " : "") + s.FileName, () => { w.SetCurrentDocument(target.ToDocument()); w.GoTo(pageKey, force: true); });
        }
        if (w.Sessions.Count > 0) menu.Items.Add(new Separator());
        Add("Open a PDF…", () => OpenFor(pageKey));
        menu.IsOpen = true;
    }

    /// <summary>The PDF to work on; asks to open one when none is open. Null when cancelled.</summary>
    public static PdfSession? RequireSession(string pageKey, string toolName)
    {
        if (Target is { } doc) return doc.Session;
        if (SelfTest.IsRunning) return null;
        return OpenFor(pageKey);
    }

    /// <summary>Parses page ranges like "1-3, 5, 8-" into 0-based page indexes. Returns null if it doesn't make sense.</summary>
    public static List<int>? ParseRange(string text, int pageCount)
    {
        var result = new SortedSet<int>();
        text = text.Trim();
        if (text.Length == 0) return null;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split('-', StringSplitOptions.TrimEntries);
            if (bits.Length == 1 && int.TryParse(bits[0], out int one)) { if (one < 1 || one > pageCount) return null; result.Add(one - 1); }
            else if (bits.Length == 2)
            {
                int a = bits[0].Length == 0 ? 1 : int.TryParse(bits[0], out int x) ? x : -1;
                int b = bits[1].Length == 0 ? pageCount : int.TryParse(bits[1], out int y) ? y : -1;
                if (a < 1 || b < a || b > pageCount) return null;
                for (int i = a; i <= b; i++) result.Add(i - 1);
            }
            else return null;
        }
        return result.Count == 0 ? null : [.. result];
    }

    /// <summary>Runs work while a button shows it's busy; errors go to a dialog.</summary>
    public static async Task Busy(Button button, string busyText, Func<Task> work, string errorTitle)
    {
        var old = button.Content;
        button.IsEnabled = false;
        button.Content = busyText;
        try { await work(); }
        catch (Exception ex) { HawkDialog.Error(errorTitle, ex.Message); }
        finally
        {
            button.Content = old;
            button.IsEnabled = true;
        }
    }

    public static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.0} MB" : $"{Math.Max(1, bytes / 1024.0):0} KB";
}
