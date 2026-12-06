using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Edit PDF: edit the existing text, find and replace, add text and pictures, watermarks, page numbers, headers
/// and footers.</summary>
public sealed class EditView : UserControl
{
    public EditView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Edit, "Edit PDF", "Edit the text that's already there, add text, pictures, watermarks, page numbers and headers and footers."));
        root.Children.Add(ToolKit.TargetBar("edit", "Edit PDF"));

        var change = new WrapPanel();
        change.Children.Add(Ui.LabeledButton("Edit text", Ic.Pencil, () => OpenWith(ViewerTool.EditText), "PrimaryButton").Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        change.Children.Add(Ui.LabeledButton("Find and replace…", Ic.Search, () =>
        {
            var s = ToolKit.RequireSession("edit", "Find and replace");
            if (s == null) return;
            MainWindow.Instance?.OpenDocument(s.ToDocument());
            if (MainWindow.Instance?.CurrentPage is ViewerView v) v.FindAndReplace();
        }).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        root.Children.Add(ToolKit.Card("Change what's already there", Ic.Pencil, "Click any paragraph to fix a typo or rewrite it. The text rewraps in the same spot, in a matching font.", change));

        var add = new WrapPanel();
        add.Children.Add(Ui.LabeledButton("Add a text box", Ic.TextTool, () => OpenWith(ViewerTool.TextBox)).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        add.Children.Add(Ui.LabeledButton("Add a picture", Ic.Image, () => OpenWith(ViewerTool.Image)).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        add.Children.Add(Ui.LabeledButton("Draw", Ic.Draw, () => OpenWith(ViewerTool.Draw)).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        root.Children.Add(ToolKit.Card("Add text and pictures", Ic.TextTool, "Opens the viewer: click where it should go.", add));

        root.Children.Add(WatermarkCard());
        root.Children.Add(PageNumberCard());
        root.Children.Add(HeaderFooterCard());
        Content = root;
    }

    private static void OpenWith(ViewerTool tool)
    {
        var s = ToolKit.RequireSession("edit", "Edit PDF");
        if (s == null) return;
        MainWindow.Instance?.OpenDocument(s.ToDocument());
        if (MainWindow.Instance?.CurrentPage is ViewerView v) v.SetTool(tool);
    }

    private static readonly (string Name, Color C)[] Colors_ = [("Gray", Color.FromRgb(0x80, 0x80, 0x80)), ("Red", Color.FromRgb(0xC4, 0x2F, 0x3D)), ("Blue", Color.FromRgb(0x1E, 0x40, 0xAF)), ("Black", Colors.Black)];

    private static Border WatermarkCard()
    {
        var form = new StackPanel { MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        var text = new TextBox { Text = "CONFIDENTIAL" };
        form.Children.Add(HawkDialog.Field("Text", text));
        var size = HawkDialog.Choices(["Small", "Medium", "Large"], 2);
        form.Children.Add(HawkDialog.Field("Size", size));
        var angle = HawkDialog.Choices(["Diagonal", "Straight"], 0);
        form.Children.Add(HawkDialog.Field("Direction", angle));
        var opacity = HawkDialog.Choices(["Light", "Medium", "Strong"], 0);
        form.Children.Add(HawkDialog.Field("Strength", opacity));
        var color = HawkDialog.Choices(Colors_.Select(c => c.Name), 0);
        form.Children.Add(HawkDialog.Field("Color", color));
        form.Children.Add(Ui.LabeledButton("Add watermark to every page", Ic.Check, () =>
        {
            if (text.Text.Trim().Length == 0) return;
            var s = ToolKit.RequireSession("edit", "Watermark");
            if (s == null) return;
            var overlays = Watermark(s.File, text.Text.Trim(), new[] { 36.0, 60, 90 }[size.SelectedIndex], angle.SelectedIndex == 0, new[] { 0.15, 0.3, 0.5 }[opacity.SelectedIndex], Colors_[color.SelectedIndex].C);
            if (FileActions.Apply(s, b => PdfOps.Stamp(b, overlays), "Add a watermark")) Toaster.Show("Watermark added. Ctrl+Z in the viewer undoes it; save to keep it.");
        }, "PrimaryButton").Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 4, 0, 0); }));
        return ToolKit.Card("Watermark", Ic.Layers, "Big, see-through text across every page, like DRAFT or CONFIDENTIAL.", form);
    }

    private static Border PageNumberCard()
    {
        var form = new StackPanel { MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        var position = HawkDialog.Choices(["Bottom center", "Bottom right", "Bottom left", "Top right", "Top center"], 0);
        form.Children.Add(HawkDialog.Field("Where", position));
        var style = HawkDialog.Choices(["1", "Page 1", "Page 1 of 9", "1 / 9"], 1);
        form.Children.Add(HawkDialog.Field("Style", style));
        var start = new TextBox { Text = "1", Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        form.Children.Add(HawkDialog.Field("First number", start));
        var skipFirst = HawkDialog.Check("Leave the first page without a number (cover)");
        form.Children.Add(skipFirst);
        var error = Ui.Text("", size: 12.5, brushKey: "Brush.Danger");
        form.Children.Add(error);
        form.Children.Add(Ui.LabeledButton("Add page numbers", Ic.Check, () =>
        {
            error.Text = "";
            if (!int.TryParse(start.Text.Trim(), out int first) || first < 0) { error.Text = "Type a whole number for the first number."; return; }
            var s = ToolKit.RequireSession("edit", "Page numbers");
            if (s == null) return;
            var overlays = PageNumbers(s.File, position.SelectedIndex, style.SelectedIndex, first, skipFirst.IsChecked == true);
            if (FileActions.Apply(s, b => PdfOps.Stamp(b, overlays), "Add page numbers")) Toaster.Show("Page numbers added. Save to keep them.");
        }, "PrimaryButton").Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 4, 0, 0); }));
        return ToolKit.Card("Page numbers", Ic.Outline, null, form);
    }

    private static Border HeaderFooterCard()
    {
        var form = new StackPanel { MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        var header = new TextBox();
        var footer = new TextBox();
        form.Children.Add(HawkDialog.Field("Header (top of every page)", header));
        form.Children.Add(HawkDialog.Field("Footer (bottom of every page)", footer, "Use {date} for today's date and {file} for the file name."));
        var align = HawkDialog.Choices(["Left", "Center", "Right"], 1);
        form.Children.Add(HawkDialog.Field("Alignment", align));
        form.Children.Add(Ui.LabeledButton("Add header and footer", Ic.Check, () =>
        {
            if (header.Text.Trim().Length == 0 && footer.Text.Trim().Length == 0) return;
            var s = ToolKit.RequireSession("edit", "Header and footer");
            if (s == null) return;
            var overlays = HeaderFooter(s.File, Fill(header.Text, s), Fill(footer.Text, s), (TextAlignment)new[] { 0, 2, 1 }[align.SelectedIndex]);
            if (FileActions.Apply(s, b => PdfOps.Stamp(b, overlays), "Add a header and footer")) Toaster.Show("Header and footer added. Save to keep them.");
        }, "PrimaryButton").Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 4, 0, 0); }));
        return ToolKit.Card("Header and footer", Ic.Rows, null, form);
    }

    private static string Fill(string text, PdfSession s) => text.Trim().Replace("{date}", DateTime.Today.ToString("MMMM d, yyyy")).Replace("{file}", s.FileName);

    // ===== Builders (also used by the self-test) =====

    public static List<Overlay> Watermark(PdfFile file, string text, double sizePt, bool diagonal, double opacity, Color color)
    {
        var list = new List<Overlay>();
        for (int i = 0; i < file.PageCount; i++)
        {
            var page = file.PageSizes[i];
            double fs = sizePt * PdfFile.UnitsPerPoint;
            double w = text.Length * fs * 0.62, h = fs * 1.3;
            list.Add(new Overlay
            {
                Page = i, Kind = OverlayKind.Text, Text = text, FontSize = sizePt, Bold = true, Color = color, Opacity = opacity,
                Area = new Rect((page.Width - w) / 2, (page.Height - h) / 2, w, h), Align = TextAlignment.Center, Angle = diagonal ? -Math.Atan2(page.Height, page.Width) * 180 / Math.PI : 0,
            });
        }
        return list;
    }

    /// <summary>position: 0 bottom center, 1 bottom right, 2 bottom left, 3 top right, 4 top center. style: 0 "1", 1 "Page 1", 2 "Page 1 of 9", 3 "1 / 9".</summary>
    public static List<Overlay> PageNumbers(PdfFile file, int position, int style, int first, bool skipFirst)
    {
        var list = new List<Overlay>();
        int total = file.PageCount - (skipFirst ? 1 : 0) + first - 1;
        for (int i = skipFirst ? 1 : 0; i < file.PageCount; i++)
        {
            int n = i - (skipFirst ? 1 : 0) + first;
            string text = style switch { 0 => $"{n}", 2 => $"Page {n} of {total}", 3 => $"{n} / {total}", _ => $"Page {n}" };
            var page = file.PageSizes[i];
            double margin = 36 * PdfFile.UnitsPerPoint, w = 200, h = 16;
            double y = position >= 3 ? margin - h : page.Height - margin;
            double x = position switch { 1 or 3 => page.Width - margin - w, 2 => margin, _ => (page.Width - w) / 2 };
            var align = position switch { 1 or 3 => TextAlignment.Right, 2 => TextAlignment.Left, _ => TextAlignment.Center };
            list.Add(new Overlay { Page = i, Kind = OverlayKind.Text, Text = text, FontSize = 10, Color = Color.FromRgb(0x44, 0x44, 0x44), Area = new Rect(x, y, w, h), Align = align });
        }
        return list;
    }

    public static List<Overlay> HeaderFooter(PdfFile file, string header, string footer, TextAlignment align)
    {
        var list = new List<Overlay>();
        for (int i = 0; i < file.PageCount; i++)
        {
            var page = file.PageSizes[i];
            double margin = 36 * PdfFile.UnitsPerPoint, h = 16, w = page.Width - margin * 2;
            if (header.Length > 0) list.Add(new Overlay { Page = i, Kind = OverlayKind.Text, Text = header, FontSize = 9, Color = Color.FromRgb(0x55, 0x55, 0x55), Area = new Rect(margin, margin - h - 4, w, h), Align = align });
            if (footer.Length > 0) list.Add(new Overlay { Page = i, Kind = OverlayKind.Text, Text = footer, FontSize = 9, Color = Color.FromRgb(0x55, 0x55, 0x55), Area = new Rect(margin, page.Height - margin + 4, w, h), Align = align });
        }
        return list;
    }
}
