using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Home: greeting with quick actions, PDFs to continue reading, open PDFs that need you, your signature
/// requests and recommended tools.</summary>
public sealed class HomeView : UserControl
{
    public HomeView()
    {
        var root = new StackPanel();
        root.Children.Add(Hero());

        root.Children.Add(SectionHeader("Continue reading", "All files", () => MainWindow.Instance?.GoTo("files")));
        var real = App.Settings.RecentFiles.Where(r => r.Exists).Take(4).ToList();
        if (real.Count == 0) root.Children.Add(EmptyRecent());
        else
        {
            var cards = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, -14, 22) };
            foreach (var r in real) cards.Children.Add(FileCard(r).Also(c => c.Margin = new Thickness(0, 0, 14, 0)));
            for (int i = real.Count; i < 4; i++) cards.Children.Add(new Border());
            root.Children.Add(cards);
        }

        var mid = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        mid.ColumnDefinitions.Add(new ColumnDefinition());
        mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        mid.ColumnDefinitions.Add(new ColumnDefinition());
        mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        mid.ColumnDefinitions.Add(new ColumnDefinition());
        mid.Children.Add(WaitingForYou().At(0));
        mid.Children.Add(Requests().At(2));
        mid.Children.Add(Recommended().At(4));
        root.Children.Add(mid);
        Content = root;
    }

    private static FrameworkElement Hero()
    {
        var hero = new Border { CornerRadius = new CornerRadius(18), Padding = new Thickness(30, 26, 30, 26), Margin = new Thickness(0, 0, 0, 26) };
        hero.SetResourceReference(Border.BackgroundProperty, "Brush.Hero");
        var dock = new DockPanel();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(HeroAction(Ic.Files, "Open file", FileActions.OpenWithDialog));
        actions.Children.Add(HeroAction(Ic.CreatePdf, "Create PDF", () => MainWindow.Instance?.GoTo("create")));
        actions.Children.Add(HeroAction(Ic.Combine, "Combine files", () => MainWindow.Instance?.GoTo("combine")));
        actions.Children.Add(HeroAction(Ic.Signature, "Fill & Sign", () => MainWindow.Instance?.GoTo("fillsign")));
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        int hour = DateTime.Now.Hour;
        string greeting = hour < 12 ? "Good morning" : hour < 17 ? "Good afternoon" : "Good evening";
        var title = new TextBlock { Text = greeting, FontSize = 30, FontWeight = FontWeights.Bold };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.HeroText");
        text.Children.Add(title);
        text.Children.Add(Ui.Text($"{DateTime.Now:dddd, MMMM d}", size: 14, brushKey: "Brush.HeroMuted").Also(t => t.Margin = new Thickness(0, 6, 0, 0)));
        int open = MainWindow.Instance?.Sessions.Count ?? 0;
        string line = open > 0 ? $"{open} PDF{(open == 1 ? "" : "s")} open" : "Open a PDF or drop one here";
        text.Children.Add(Ui.Text(line, size: 13, brushKey: "Brush.HeroMuted").Also(t => t.Margin = new Thickness(0, 3, 0, 0)));
        dock.Children.Add(text);
        hero.Child = dock;
        return hero;
    }

    private static Button HeroAction(string glyph, string label, Action click)
    {
        var b = new Button { Style = Ui.S("BaseButton"), Width = 108, Padding = new Thickness(8, 12, 8, 10), Margin = new Thickness(8, 0, 0, 0) };
        b.SetResourceReference(BackgroundProperty, "Brush.SidebarCard");
        var sp = new StackPanel();
        sp.Children.Add(Ui.Icon(glyph, 22, "Brush.Highlight").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center));
        sp.Children.Add(Ui.Text(label, size: 12.5, brushKey: "Brush.HeroText").Also(t => { t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 7, 0, 0); }));
        b.Content = sp;
        b.Click += (_, _) => click();
        System.Windows.Automation.AutomationProperties.SetName(b, label);
        return b;
    }

    private static DockPanel SectionHeader(string title, string? link, Action? onLink)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        if (link != null)
        {
            var b = new Button { Style = Ui.S("LinkButton"), Content = link };
            b.Click += (_, _) => onLink?.Invoke();
            DockPanel.SetDock(b, Dock.Right);
            dock.Children.Add(b);
        }
        dock.Children.Add(new TextBlock { Text = title, Style = Ui.S("CardTitle"), VerticalAlignment = VerticalAlignment.Center });
        return dock;
    }

    private static FrameworkElement EmptyRecent()
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 18) };
        sp.Children.Add(Ui.Icon(Ic.Pdf, 30, "Brush.Accent", true).Also(i => i.HorizontalAlignment = HorizontalAlignment.Center));
        sp.Children.Add(Ui.Text("No PDFs yet", size: 15, weight: FontWeights.SemiBold).Also(t => { t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 10, 0, 4); }));
        sp.Children.Add(Ui.Wrap("PDFs you open show up here so you can pick up where you left off. Drop one anywhere in this window to start.", muted: true, size: 13).Also(t => { t.TextAlignment = TextAlignment.Center; t.MaxWidth = 440; }));
        sp.Children.Add(Ui.LabeledButton("Open a PDF…", Ic.Files, FileActions.OpenWithDialog, "PrimaryButton").Also(b => { b.HorizontalAlignment = HorizontalAlignment.Center; b.Margin = new Thickness(0, 14, 0, 0); }));
        return Ui.Card(sp).Also(c => c.Margin = new Thickness(0, 0, 0, 22));
    }

    /// <summary>A recent PDF from disk: first-page picture (drawn in the background), name and where you left off.</summary>
    private static FrameworkElement FileCard(RecentFile r)
    {
        var sp = new StackPanel();
        var preview = new Border { Height = 150, CornerRadius = new CornerRadius(10), ClipToBounds = true, Margin = new Thickness(0, 0, 0, 14) };
        preview.SetResourceReference(Border.BackgroundProperty, "Brush.Canvas");
        var picture = new System.Windows.Controls.Image { Width = 110, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 14, 0, 0), Stretch = System.Windows.Media.Stretch.Uniform };
        var paper = new Border { Background = System.Windows.Media.Brushes.White, Child = picture, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 14, 0, 0),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 10, ShadowDepth = 1.5, Opacity = 0.2, Direction = 270 } };
        picture.Margin = new Thickness(0);
        var icon = Ui.Icon(Ic.Pdf, 38, "Brush.Accent", true).Also(i => { i.HorizontalAlignment = HorizontalAlignment.Center; i.VerticalAlignment = VerticalAlignment.Center; });
        var grid = new Grid();
        grid.Children.Add(icon);
        grid.Children.Add(paper);
        paper.Visibility = Visibility.Collapsed;
        preview.Child = grid;
        sp.Children.Add(preview);
        var path = r.Path;
        _ = Task.Run(() =>
        {
            try
            {
                var bytes = System.IO.File.ReadAllBytes(path);
                if (bytes.Length > 60_000_000 || PdfFile.NeedsPassword(bytes)) return null;
                using var file = PdfFile.Load(bytes);
                return file.Render(0, 0.3, onWhite: true);
            }
            catch { return null; }
        }).ContinueWith(t =>
        {
            if (t.Result is { } bmp) { picture.Source = bmp; paper.Visibility = Visibility.Visible; icon.Visibility = Visibility.Collapsed; }
        }, TaskScheduler.FromCurrentSynchronizationContext());

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        top.Children.Add(Ui.Icon(Ic.Pdf, 12, "Brush.Accent", true).Also(x => { x.Margin = new Thickness(0, 0, 7, 0); DockPanel.SetDock(x, Dock.Left); }));
        top.Children.Add(Ui.Text("PDF", muted: true, size: 11.5));
        sp.Children.Add(top);
        sp.Children.Add(Ui.Text(System.IO.Path.GetFileNameWithoutExtension(path), size: 14.5, weight: FontWeights.SemiBold).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
        sp.Children.Add(Ui.Text(System.IO.Path.GetDirectoryName(path) ?? "", muted: true, size: 11.5).Also(t => { t.Margin = new Thickness(0, 2, 0, 10); t.TextTrimming = TextTrimming.CharacterEllipsis; }));
        var foot = new DockPanel();
        foot.Children.Add(Ui.Text(When.Ago(r.Opened), muted: true, size: 11.5).Also(t => DockPanel.SetDock(t, Dock.Right)));
        foot.Children.Add(Ui.Text($"Page {r.LastPage}", size: 11.5, brushKey: "Brush.Accent"));
        sp.Children.Add(foot);
        var button = new Button { Style = Ui.S("CardButton"), Content = new Border { Style = Ui.S("Card"), Padding = new Thickness(14, 14, 14, 14), Child = sp }, ToolTip = path };
        button.Click += (_, _) => FileActions.OpenPath(path);
        System.Windows.Automation.AutomationProperties.SetName(button, System.IO.Path.GetFileName(path));
        return button;
    }

    private static Button Row(string glyph, string glyphBrush, string title, string subtitle, string right, Action click, string? rightBrush = null, bool filled = false)
    {
        var b = new Button { Style = Ui.S("BaseButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(-10, 0, -10, 0) };
        var row = new DockPanel();
        row.Children.Add(Ui.Icon(glyph, 16, glyphBrush, filled).Also(i => { i.Margin = new Thickness(0, 0, 11, 0); DockPanel.SetDock(i, Dock.Left); }));
        row.Children.Add(Ui.Text(right, muted: rightBrush == null, size: 12, brushKey: rightBrush).Also(x => { x.Margin = new Thickness(10, 0, 0, 0); DockPanel.SetDock(x, Dock.Right); }));
        var texts = new StackPanel();
        texts.Children.Add(Ui.Text(title, size: 13.5));
        texts.Children.Add(Ui.Text(subtitle, muted: true, size: 11.5));
        row.Children.Add(texts);
        b.Content = row;
        b.Click += (_, _) => click();
        System.Windows.Automation.AutomationProperties.SetName(b, title);
        return b;
    }

    private static FrameworkElement WaitingForYou()
    {
        var sp = new StackPanel();
        sp.Children.Add(Ui.CardHeader(Ic.Signature, "Waiting for you"));
        var docs = (MainWindow.Instance?.Sessions ?? []).Select(x => { try { return x.ToDocument(); } catch { return null; } }).Where(d => d != null && (d.NeedsSignature || d.IsForm || d.IsScan)).Cast<PdfDocument>().ToList();
        foreach (var d in docs)
        {
            var (what, brush) = d.NeedsSignature ? ("Sign", "Brush.Warn") : d.IsForm ? ("Fill in", "Brush.Accent") : ("Recognize text", "Brush.TextMuted");
            int page = d.NeedsSignature ? d.Fields.First(f => f.NeedsSigning).Page + 1 : 1;
            sp.Children.Add(Row(d.IsScan ? Ic.Scan : d.NeedsSignature ? Ic.Signature : Ic.Form, brush, d.Title, $"{d.Kind} · {d.PageCountText}", what, () => MainWindow.Instance?.OpenDocument(d, page), brush));
        }
        if (docs.Count == 0) sp.Children.Add(Ui.Wrap("Nothing waiting. Open PDFs with forms to fill in, signature fields or scans show up here.", muted: true, size: 13));
        return Ui.Card(sp);
    }

    private static FrameworkElement Requests()
    {
        var sp = new StackPanel();
        sp.Children.Add(Ui.CardHeader(Ic.DocSign, "Signature requests", null, new Button { Style = Ui.S("LinkButton"), Content = "New" }
            .Also(b => b.Click += (_, _) => MainWindow.Instance?.GoTo("request"))));
        var list = App.Settings.SignRequests.OrderByDescending(r => r.Created).Take(4).ToList();
        foreach (var r in list)
        {
            string brush = r.Completed ? "Brush.Accent" : "Brush.Warn";
            sp.Children.Add(Row(r.Completed ? Ic.CheckCircle : Ic.Clock, brush, r.Title, $"{r.Signers.Count(x => x.Signed)} of {r.Signers.Count} signed · {When.Ago(r.Created)}", r.Completed ? "Done" : "Open", () => MainWindow.Instance?.GoTo("request"), brush));
        }
        if (list.Count == 0) sp.Children.Add(Ui.Wrap("Send a PDF to others to sign and follow who has signed here.", muted: true, size: 13));
        return Ui.Card(sp);
    }

    private static FrameworkElement Recommended()
    {
        var sp = new StackPanel();
        sp.Children.Add(Ui.CardHeader(Ic.Sparkle, "Tools", null, new Button { Style = Ui.S("LinkButton"), Content = "All tools" }
            .Also(b => b.Click += (_, _) => MainWindow.Instance?.GoTo("tools"))));
        var picks = new[] { "Edit PDF", "Fill & Sign", "Request e-signatures", "Export PDF" };
        foreach (var name in picks)
        {
            var tool = ToolsView.Groups.SelectMany(g => g.Tools).First(t => t.Name == name);
            sp.Children.Add(Row(tool.Glyph, "Brush.Accent", tool.Name, tool.Description, "Open", () => ToolsView.Open(tool)));
        }
        return Ui.Card(sp);
    }
}
