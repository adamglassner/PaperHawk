using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Make a new PDF from pictures, a text file, the clipboard or blank pages.</summary>
public sealed class CreateView : UserControl
{
    public static readonly (string Name, double W, double H)[] PaperSizes = [("Letter", 612, 792), ("Legal", 612, 1008), ("A4", 595.28, 841.89), ("A5", 419.53, 595.28), ("Tabloid", 792, 1224)];

    public CreateView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.CreatePdf, "Create PDF", "Make a new PDF. It opens in the viewer, ready to save."));
        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, -16, 0) };

        grid.Children.Add(Tile(Ic.Image, "From pictures", "Photos, screenshots and scans (PNG, JPEG, TIFF…). One picture per page.", "Choose pictures…", () =>
        {
            var files = FileActions.PickFiles(FileActions.ImageFilter, true, "Choose pictures");
            if (files.Length > 0) Open(Run(() => PdfOps.FromImages(files.Select(File.ReadAllBytes)), Path.GetFileNameWithoutExtension(files[0])));
        }));
        grid.Children.Add(Tile(Ic.Document, "From a text file", "A .txt file set in tidy pages with 1-inch margins.", "Choose a text file…", () =>
        {
            var file = FileActions.PickFiles("Text files (*.txt;*.md;*.csv;*.log)|*.txt;*.md;*.csv;*.log|All files|*.*", false, "Choose a text file").FirstOrDefault();
            if (file != null) Open(Run(() => PdfOps.FromText(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file)), Path.GetFileNameWithoutExtension(file)));
        }));
        grid.Children.Add(Tile(Ic.Copy, "From the clipboard", "A picture or text you've copied.", "Paste as PDF", FromClipboard));
        grid.Children.Add(Tile(Ic.Page, "Blank PDF", "Empty pages to fill in, sign or draw on.", "Create blank PDF…", Blank));
        grid.Children.Add(Tile(Ic.Scan, "From a scanner", "Scan paper straight into a PDF, with its text recognized.", "Scan…", () => MainWindow.Instance?.GoTo("scan")));
        grid.Children.Add(Tile(Ic.Combine, "From several files", "Put PDFs and pictures together into one PDF.", "Combine files…", () => MainWindow.Instance?.GoTo("combine")));
        root.Children.Add(grid);
        root.Children.Add(ToolKit.Card("More ways to create", Ic.Sparkle, null,
            ToolKit.Soon("Word, Excel and PowerPoint files", "Hawk suite files", "A web page", "The PaperHawk printer for any app")));
        Content = root;
    }

    private static FrameworkElement Tile(string glyph, string title, string text, string action, Action click)
    {
        var sp = new StackPanel();
        var tile = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14) };
        tile.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        tile.Child = Ui.Icon(glyph, 21, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center);
        sp.Children.Add(tile);
        sp.Children.Add(new TextBlock { Text = title, Style = Ui.S("CardTitle") });
        sp.Children.Add(Ui.Wrap(text, muted: true, size: 13, lineHeight: 19).Also(t => t.Margin = new Thickness(0, 4, 0, 14)));
        sp.Children.Add(Ui.LabeledButton(action, null, click, "PrimaryButton").Also(b => b.HorizontalAlignment = HorizontalAlignment.Left));
        return Ui.Card(sp).Also(c => c.Margin = new Thickness(0, 0, 16, 16));
    }

    private static (byte[]? Bytes, string Name) Run(Func<byte[]> make, string name)
    {
        try { return (make(), name); }
        catch (Exception ex) { HawkDialog.Error("Couldn't create the PDF", ex.Message); return (null, name); }
    }

    private static void Open((byte[]? Bytes, string Name) made)
    {
        if (made.Bytes == null) return;
        MainWindow.Instance?.AddSession(PdfSession.FromBytes(made.Bytes, made.Name), show: true);
        Toaster.Show("Created. Save it to keep it (Ctrl+S).");
    }

    private static void FromClipboard()
    {
        try
        {
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
                Open(Run(() => PdfOps.FromImages([Printing.Encode(img, jpeg: false)]), "Pasted picture"));
            else if (Clipboard.ContainsText())
                Open(Run(() => PdfOps.FromText(Clipboard.GetText(), "Pasted text"), "Pasted text"));
            else Toaster.Show("The clipboard has no picture or text. Copy something first.");
        }
        catch (Exception ex) { HawkDialog.Error("Couldn't read the clipboard", ex.Message); }
    }

    private static void Blank()
    {
        var body = new StackPanel { Width = 380 };
        var count = HawkDialog.Choices(["1", "2", "3", "5", "10"], 0);
        body.Children.Add(HawkDialog.Field("Pages", count));
        var size = HawkDialog.Choices(PaperSizes.Select(p => p.Name), 0);
        body.Children.Add(HawkDialog.Field("Paper size", size));
        var orientation = HawkDialog.Choices(["Portrait", "Landscape"], 0);
        body.Children.Add(HawkDialog.Field("Orientation", orientation));
        if (!HawkDialog.Form("Blank PDF", null, body, "Create", Ic.Page)) return;
        var (_, w, h) = PaperSizes[size.SelectedIndex];
        if (orientation.SelectedIndex == 1) (w, h) = (h, w);
        int pages = int.Parse(count.SelectedText);
        Open(Run(() => PdfOps.Blank(pages, w, h), "Untitled"));
    }
}
