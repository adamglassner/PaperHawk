using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>One tool on the All tools page. <see cref="Module"/> opens that sidebar section; "comments" opens the
/// viewer with the comments panel; anything else just says it's coming soon.</summary>
public sealed record PdfTool(string Name, string Glyph, string Description, string? Module = null, bool Works = false);

/// <summary>All tools, grouped like Acrobat's tool center. Each card opens its section or says it's coming soon.</summary>
public sealed class ToolsView : UserControl
{
    public static readonly (string Group, PdfTool[] Tools)[] Groups =
    [
        ("Create and edit", new PdfTool[]
        {
            new("Create PDF", Ic.CreatePdf, "Make a PDF from pictures, text or blank pages.", "create", Works: true),
            new("Edit PDF", Ic.Edit, "Edit the text, add pictures, watermarks and page numbers.", "edit", Works: true),
            new("Combine files", Ic.Combine, "Merge PDFs and pictures into one PDF.", "combine", Works: true),
            new("Organize pages", Ic.Pages, "Reorder, rotate, delete, insert and split pages.", "organize", Works: true),
            new("Export PDF", Ic.Export, "Turn a PDF into Word, Excel, PowerPoint or pictures.", "export", Works: true),
            new("Compress PDF", Ic.Compress, "Make a PDF smaller to email or upload.", "compress", Works: true),
        }),
        ("Review and share", new PdfTool[]
        {
            new("Comment", Ic.Comments, "Highlight, underline, add notes and draw.", "comments", Works: true),
            new("Compare files", Ic.Compare, "See what changed between two versions.", "compare", Works: true),
            new("Measure", Ic.Ruler, "Measure distances, perimeters and areas on drawings.", "measure", Works: true),
            new("Read aloud", Ic.ReadAloud, "Listen to a page with the voices built into Windows.", "readaloud", Works: true),
        }),
        ("Sign and protect", new PdfTool[]
        {
            new("Fill & Sign", Ic.Signature, "Fill in forms and add your signature.", "fillsign", Works: true),
            new("Request e-signatures", Ic.DocSign, "Send a document to others to sign and follow along.", "request", Works: true),
            new("Prepare a form", Ic.Form, "Turn a PDF into a fillable form.", "forms", Works: true),
            new("Protect a PDF", Ic.Protect, "Add a password and limit what others can do.", "protect", Works: true),
            new("Redact", Ic.Redact, "Remove private details for good.", "redact", Works: true),
            new("Certificates", Ic.Certificate, "Sign with a digital ID and check signatures.", "certificates", Works: true),
        }),
        ("Scan and accessibility", new PdfTool[]
        {
            new("Scan & OCR", Ic.Scan, "Scan paper and recognize the text in scans.", "scan", Works: true),
            new("Accessibility check", Ic.Accessibility, "Find and fix problems for screen readers.", "accessibility", Works: true),
            new("Translate", Ic.Translate, "Translate a whole PDF and keep its layout.", "translate", Works: true),
        }),
    ];

    public int ToolCount { get; }

    public ToolsView()
    {
        var root = new StackPanel();
        root.Children.Add(Header(out var search));
        var sections = new List<(TextBlock Label, UniformGrid Grid, List<(FrameworkElement Card, PdfTool Tool)> Cards)>();
        foreach (var (group, tools) in Groups)
        {
            var label = new TextBlock { Text = group.ToUpperInvariant(), Style = Ui.S("SectionLabel"), Margin = new Thickness(2, 6, 0, 10) };
            root.Children.Add(label);
            var grid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -14, 14) };
            var cards = new List<(FrameworkElement, PdfTool)>();
            foreach (var t in tools)
            {
                var card = Card(t).Also(c => c.Margin = new Thickness(0, 0, 14, 14));
                grid.Children.Add(card);
                cards.Add((card, t));
                ToolCount++;
            }
            root.Children.Add(grid);
            sections.Add((label, grid, cards));
        }
        search.TextChanged += (_, _) =>
        {
            string q = search.Text.Trim();
            foreach (var (label, grid, cards) in sections)
            {
                int shown = 0;
                foreach (var (card, tool) in cards)
                {
                    bool match = q.Length == 0 || tool.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || tool.Description.Contains(q, StringComparison.CurrentCultureIgnoreCase);
                    card.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    if (match) shown++;
                }
                label.Visibility = grid.Visibility = shown > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        };
        Content = root;
    }

    /// <summary>What clicking a tool does (also used by the self-test).</summary>
    public static void Open(PdfTool tool)
    {
        var window = MainWindow.Instance;
        if (window == null) return;
        // Tools that work in the viewer need an open PDF.
        if (tool.Module is "comments" or "compress" or "readaloud" or "redact" or "measure" && window.CurrentDocument == null)
        {
            if (SelfTest.IsRunning || ToolKit.OpenFor("tools") == null) return;
        }
        var doc = window.CurrentDocument!;
        switch (tool.Module)
        {
            case "comments": window.OpenDocument(doc, null, RightPanel.Comments); break;
            case "compress": CompressDialog.Show(doc); break;
            case "readaloud": window.OpenDocument(doc); break;
            case "redact":
                window.OpenDocument(doc);
                if (window.CurrentPage is ViewerView v) v.SetTool(ViewerTool.Redact);
                break;
            case "measure":
                window.OpenDocument(doc);
                if (window.CurrentPage is ViewerView mv) mv.StartMeasuring(MeasureKind.Distance);
                break;
            case null: Toaster.Soon(tool.Name); break;
            default: window.GoTo(tool.Module); break;
        }
    }

    private static FrameworkElement Header(out TextBox searchBox)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 22) };
        var search = Ui.SearchField("Search tools…", out searchBox, 260);
        search.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(search, Dock.Right);
        header.Children.Add(search);
        var tile = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 16, 0) };
        tile.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        tile.Child = Ui.Icon(Ic.Tools, 24, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center);
        header.Children.Add(tile);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "All tools", Style = Ui.S("PageTitle") });
        titles.Children.Add(new TextBlock { Text = "Everything PaperHawk does with a PDF.", Style = Ui.S("Muted"), FontSize = 14, Margin = new Thickness(0, 4, 0, 0) });
        header.Children.Add(titles);
        return header;
    }

    private static FrameworkElement Card(PdfTool t)
    {
        var dock = new DockPanel();
        var tile = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
        tile.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        tile.Child = Ui.Icon(t.Glyph, 20, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center);
        DockPanel.SetDock(tile, Dock.Left);
        dock.Children.Add(tile);
        var texts = new StackPanel();
        texts.Children.Add(Ui.Text(t.Name, size: 14.5, weight: FontWeights.SemiBold));
        if (!t.Works) texts.Children.Add(Ui.Pill("COMING SOON").Also(p => { p.Margin = new Thickness(0, 5, 0, 0); p.HorizontalAlignment = HorizontalAlignment.Left; }));
        texts.Children.Add(Ui.Wrap(t.Description, muted: true, size: 12.5, lineHeight: 18).Also(w => w.Margin = new Thickness(0, 5, 0, 0)));
        dock.Children.Add(texts);

        var b = new Button
        {
            Style = Ui.S("CardButton"),
            Content = new Border { Style = Ui.S("Card"), Padding = new Thickness(16, 15, 16, 15), Child = dock, MinHeight = 98 },
            ToolTip = t.Module == null ? $"{t.Name} is coming soon" : $"Open {t.Name}",
        };
        b.Click += (_, _) => Open(t);
        System.Windows.Automation.AutomationProperties.SetName(b, t.Name);
        return b;
    }
}
