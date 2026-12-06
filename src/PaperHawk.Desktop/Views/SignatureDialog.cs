using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Shapes;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Creates a signature or initials: type it (shown in a handwriting font) or draw it with the mouse, pen or finger.</summary>
public static class SignatureDialog
{
    public static readonly string[] Fonts = ["Segoe Script", "Segoe Print", "Ink Free", "Lucida Handwriting"];
    private const double BoxW = 300, BoxH = 100;

    /// <summary>Returns the new signature (also saved in Settings), or null when cancelled.</summary>
    public static SignatureData? Ask(bool initials, SignatureData? current = null)
    {
        string what = initials ? "initials" : "signature";
        var body = new StackPanel { Width = 440 };
        var mode = new Segmented(["Type", "Draw"], current?.IsDrawn == true ? 1 : 0) { Margin = new Thickness(0, 0, 0, 10) };
        body.Children.Add(mode);

        // Type
        var typePanel = new StackPanel();
        var name = new TextBox { Text = current?.Typed ?? (initials ? Initials(App.Settings.AuthorName) : App.Settings.AuthorName) };
        typePanel.Children.Add(HawkDialog.Field(initials ? "Your initials" : "Your name", name));
        var fonts = new Segmented(Fonts, Math.Max(0, Array.IndexOf(Fonts, current?.Font ?? Fonts[0])));
        typePanel.Children.Add(HawkDialog.Field("Style", fonts));
        var preview = new TextBlock { FontSize = 34, Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x3A, 0x8A)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        void Update() { preview.Text = name.Text; preview.FontFamily = new FontFamily(fonts.SelectedText); }
        name.TextChanged += (_, _) => Update();
        fonts.Changed += Update;
        Update();
        typePanel.Children.Add(PaperBox(preview, 110));

        // Draw
        var drawPanel = new StackPanel { Visibility = Visibility.Collapsed };
        var ink = new InkCanvas { Height = 150, Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Pen };
        ink.DefaultDrawingAttributes = new DrawingAttributes { Color = Color.FromRgb(0x1E, 0x3A, 0x8A), Width = 2.6, Height = 2.6, FitToCurve = true, StylusTip = StylusTip.Ellipse };
        if (current?.Strokes is { Count: > 0 } existing)
            foreach (var s in existing)
                ink.Strokes.Add(new Stroke(new System.Windows.Input.StylusPointCollection(s.Select(p => new System.Windows.Input.StylusPoint(p[0] * 440 / BoxW, p[1] * 150 / BoxH)))) { DrawingAttributes = ink.DefaultDrawingAttributes.Clone() });
        var baseline = new Grid();
        baseline.Children.Add(new Border { Height = 1.5, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(24, 0, 24, 30) }.Also(b => b.SetResourceReference(Border.BackgroundProperty, "Brush.Border")));
        baseline.Children.Add(ink);
        drawPanel.Children.Add(PaperBox(baseline, 150));
        var clear = new Button { Style = Ui.S("LinkButton"), Content = "Clear", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        clear.Click += (_, _) => ink.Strokes.Clear();
        drawPanel.Children.Add(clear);

        body.Children.Add(typePanel);
        body.Children.Add(drawPanel);
        var error = Ui.Text("", size: 12.5, brushKey: "Brush.Danger");
        body.Children.Add(error);
        mode.Changed += () =>
        {
            typePanel.Visibility = mode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            drawPanel.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        };
        if (mode.SelectedIndex == 1) { typePanel.Visibility = Visibility.Collapsed; drawPanel.Visibility = Visibility.Visible; }

        bool ok = HawkDialog.Form(initials ? "Your initials" : "Your signature", $"PaperHawk keeps your {what} on this computer so you can add it to documents with one click.", body, "Save", Ic.Signature, () =>
        {
            if (mode.SelectedIndex == 0 && name.Text.Trim().Length == 0) { error.Text = $"Type your {what}."; return false; }
            if (mode.SelectedIndex == 1 && ink.Strokes.Count == 0) { error.Text = $"Draw your {what} in the box."; return false; }
            return true;
        });
        if (!ok) return null;

        SignatureData data;
        if (mode.SelectedIndex == 0) data = new SignatureData { Typed = name.Text.Trim(), Font = fonts.SelectedText };
        else
        {
            var strokes = ink.Strokes.Select(s => s.StylusPoints.Select(p => new[] { Math.Round(p.X * BoxW / 440, 2), Math.Round(p.Y * BoxH / 150, 2) }).ToArray()).ToList();
            data = new SignatureData { Strokes = strokes };
        }
        if (initials) App.Settings.Initials = data; else App.Settings.Signature = data;
        App.Settings.Save();
        return data;
    }

    private static Border PaperBox(UIElement child, double height)
    {
        var b = new Border { Height = height, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Background = Brushes.White, Child = child, ClipToBounds = true };
        b.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        return b;
    }

    public static string Initials(string name) => string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(3).Select(w => char.ToUpperInvariant(w[0])));

    /// <summary>The natural size of a signature in page units for a given height.</summary>
    public static Size SizeFor(SignatureData sig, double height)
    {
        if (sig.IsDrawn)
        {
            var b = Bounds(sig);
            double s = height / Math.Max(1, b.Height);
            return new Size(Math.Max(10, b.Width * s), height);
        }
        var ft = new FormattedText(sig.Typed ?? "", System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(sig.Font), height * 0.62, Brushes.Black, 1.0);
        return new Size(Math.Max(10, ft.WidthIncludingTrailingWhitespace + height * 0.1), height);
    }

    private static Rect Bounds(SignatureData sig)
    {
        var pts = sig.Strokes!.SelectMany(s => s).ToList();
        double x0 = pts.Min(p => p[0]), y0 = pts.Min(p => p[1]), x1 = pts.Max(p => p[0]), y1 = pts.Max(p => p[1]);
        return new Rect(x0 - 2, y0 - 2, Math.Max(4, x1 - x0 + 4), Math.Max(4, y1 - y0 + 4));
    }

    /// <summary>What to draw onto the page for a signature placed in <paramref name="area"/> (page units).</summary>
    public static Overlay ToOverlay(SignatureData sig, int page, Rect area)
    {
        var ink = Color.FromRgb(0x1E, 0x3A, 0x8A);
        if (!sig.IsDrawn)
            return new Overlay { Page = page, Kind = OverlayKind.Text, Area = area, Text = sig.Typed ?? "", Font = sig.Font, FontSize = area.Height * 0.62 / PdfFile.UnitsPerPoint, Color = ink };
        var b = Bounds(sig);
        double s = Math.Min(area.Width / b.Width, area.Height / b.Height);
        var strokes = sig.Strokes!.Select(st => st.Select(p => new Point(area.X + (p[0] - b.X) * s, area.Y + (p[1] - b.Y) * s)).ToArray()).ToList();
        return new Overlay { Page = page, Kind = OverlayKind.Ink, Area = area, Strokes = strokes, Color = ink, StrokeWidth = Math.Max(0.8, 1.4 * s / 1.6) };
    }

    /// <summary>A preview of a signature for the screen.</summary>
    public static FrameworkElement Preview(SignatureData sig, double height)
    {
        var ink = new SolidColorBrush(Color.FromRgb(0x1E, 0x3A, 0x8A));
        if (!sig.IsDrawn)
            return new TextBlock { Text = sig.Typed ?? "", FontFamily = new FontFamily(sig.Font), FontSize = height * 0.62, Foreground = ink, VerticalAlignment = VerticalAlignment.Center };
        var b = Bounds(sig);
        var canvas = new Canvas { Width = b.Width, Height = b.Height };
        foreach (var st in sig.Strokes!)
        {
            var line = new Polyline { Stroke = ink, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            foreach (var p in st) line.Points.Add(new Point(p[0] - b.X, p[1] - b.Y));
            canvas.Children.Add(line);
        }
        return new Viewbox { Height = height, Stretch = Stretch.Uniform, Child = canvas };
    }
}
