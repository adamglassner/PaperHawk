using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Placing form fields: for Prepare a form (no signers) or a signature request (fields for each signer).</summary>
public sealed class FieldPlacement
{
    public string Title { get; init; } = "Prepare a form";
    public List<(string Name, string Email)> Signers { get; init; } = [];
    /// <summary>The page to go back to when done.</summary>
    public string ReturnTo { get; init; } = "forms";
}

public sealed partial class ViewerView
{
    private static readonly Brush FieldFill = Frozen(Color.FromArgb(0x38, 0x3B, 0x82, 0xF6));
    private static readonly Brush FieldFocus = Frozen(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
    private static readonly Brush FieldEdge = Frozen(Color.FromArgb(0x99, 0x3B, 0x82, 0xF6));
    private static readonly Brush ParagraphEdge = Frozen(Color.FromArgb(0x88, 0x3B, 0x82, 0xF6));
    private static readonly Color MeasureColor = Color.FromRgb(0x1E, 0x6F, 0xD9);

    // ===== Tool changes =====

    private void OnToolChanged()
    {
        if (Tool != ViewerTool.Measure) { _measurePts.Clear(); _measurePage = -1; _measureHover = null; }
        if (Tool != ViewerTool.AddField) _placement = null;
        if (Tool != ViewerTool.SignCertificate) _signCert = null;
        if (Tool != ViewerTool.EditText) CloseTextEditor(commit: true);
        foreach (var rp in _rendered) rp.Forms.IsHitTestVisible = Tool is ViewerTool.Select or ViewerTool.EditText;
        for (int i = 0; i < _rendered.Count; i++) RefreshOverlay(i);
        BuildBanner();
    }

    /// <summary>Esc: stops what's in progress. Returns true when it did something.</summary>
    private bool CancelFeature()
    {
        if (_editor != null) { CloseTextEditor(commit: false); return true; }
        if (Tool == ViewerTool.Measure && _measurePts.Count > 0)
        {
            int page = _measurePage;
            _measurePts.Clear(); _measurePage = -1; _measureHover = null;
            RefreshOverlay(page);
            return true;
        }
        if (Tool is ViewerTool.AddField or ViewerTool.SignCertificate) { SetTool(ViewerTool.Select); return true; }
        return false;
    }

    private bool FeatureMouseDown(int index, Point p, MouseButtonEventArgs e)
    {
        switch (Tool)
        {
            case ViewerTool.EditText:
            {
                var para = ParagraphsOn(index).FirstOrDefault(x => Inflate(x.Box, 3).Contains(p));
                if (para != null) OpenTextEditor(index, para);
                else CloseTextEditor(commit: true);
                return true;
            }
            case ViewerTool.Measure:
                if (_measurePage != index) { int old = _measurePage; _measurePts.Clear(); _measurePage = index; if (old >= 0) RefreshOverlay(old); }
                if (e.ClickCount == 2 && _measureKind != MeasureKind.Distance) { FinishMeasurement(); return true; }
                _measurePts.Add(p);
                if (_measureKind == MeasureKind.Distance && _measurePts.Count == 2) FinishMeasurement();
                else RefreshOverlay(index);
                return true;
        }
        return false;
    }

    private void FeatureMouseMove(int index, Point p)
    {
        if (Tool == ViewerTool.Measure && _measurePage == index && _measurePts.Count > 0)
        {
            _measureHover = p;
            RefreshOverlay(index);
        }
    }

    private static Rect Inflate(Rect r, double d) { r.Inflate(d, d); return r; }

    /// <summary>Extra drawings on a page's overlay for the new tools.</summary>
    private void AddFeatureOverlay(int index, Canvas canvas)
    {
        if (Tool == ViewerTool.EditText)
            foreach (var para in ParagraphsOn(index))
            {
                if (_editing == para) continue;
                var box = Inflate(para.Box, 2);
                var b = new Border { Width = box.Width, Height = box.Height, BorderThickness = new Thickness(1), BorderBrush = ParagraphEdge, CornerRadius = new CornerRadius(2), IsHitTestVisible = false };
                Canvas.SetLeft(b, box.X);
                Canvas.SetTop(b, box.Y);
                canvas.Children.Add(b);
            }
        if (Tool == ViewerTool.Measure && _measurePage == index && _measurePts.Count > 0)
        {
            var pts = _measurePts.ToList();
            if (_measureHover is Point h) pts.Add(h);
            var brush = Frozen(MeasureColor);
            Shape shape = _measureKind == MeasureKind.Area && pts.Count > 2
                ? new Polygon { Points = new PointCollection(pts), Stroke = brush, StrokeThickness = 2, Fill = Frozen(Color.FromArgb(0x33, MeasureColor.R, MeasureColor.G, MeasureColor.B)), IsHitTestVisible = false }
                : new Polyline { Points = new PointCollection(pts), Stroke = brush, StrokeThickness = 2, IsHitTestVisible = false };
            canvas.Children.Add(shape);
            foreach (var pt in _measurePts)
            {
                var dot = new Ellipse { Width = 7, Height = 7, Fill = brush, IsHitTestVisible = false };
                Canvas.SetLeft(dot, pt.X - 3.5);
                Canvas.SetTop(dot, pt.Y - 3.5);
                canvas.Children.Add(dot);
            }
            if (pts.Count >= 2)
            {
                var label = new Border { Background = Brushes.White, BorderBrush = brush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2), IsHitTestVisible = false,
                    Child = new TextBlock { Text = Scale.Describe(_measureKind, pts), Foreground = brush, FontSize = 12, FontWeight = FontWeights.SemiBold } };
                var at = pts[^1];
                Canvas.SetLeft(label, at.X + 10);
                Canvas.SetTop(label, at.Y + 8);
                canvas.Children.Add(label);
            }
        }
    }

    // ===== Form fields on the page =====

    private readonly Dictionary<string, Control> _fieldControls = [];
    private string? _focusAfterChange;

    private void BuildForms(int index)
    {
        var rp = _rendered[index];
        rp.Forms.Children.Clear();
        rp.Forms.IsHitTestVisible = Tool is ViewerTool.Select or ViewerTool.EditText;
        if (index == 0) _fieldControls.Clear();
        foreach (var f in Document.Fields.Where(f => f.Page == index && !f.Area.IsEmpty && f.Kind != FieldKind.Button))
        {
            var control = FieldControl(f);
            if (control == null) continue;
            control.Width = Math.Max(4, f.Area.Width);
            control.Height = Math.Max(4, f.Area.Height);
            Canvas.SetLeft(control, f.Area.X);
            Canvas.SetTop(control, f.Area.Y);
            control.ToolTip = f.Label + (f.Required ? " (required)" : "") + (f.Signer.Length > 0 ? $"\nFor {f.Signer}" : "");
            System.Windows.Automation.AutomationProperties.SetName(control, f.Label);
            rp.Forms.Children.Add(control);
            _fieldControls.TryAdd(f.Kind == FieldKind.Radio ? f.Name + "\u0001" + f.OnValue : f.Name, control);
        }
        if (_focusAfterChange != null && index == _rendered.Count - 1)
        {
            var name = _focusAfterChange;
            _focusAfterChange = null;
            Dispatcher.BeginInvoke(new Action(() => FocusField(name)), DispatcherPriority.Loaded);
        }
    }

    /// <summary>Puts the keyboard in a field (by name).</summary>
    public void FocusField(string name)
    {
        if (_fieldControls.TryGetValue(name, out var c) || (_fieldControls.FirstOrDefault(kv => kv.Key.StartsWith(name + "\u0001", StringComparison.Ordinal)).Value is { } r && (c = r) != null))
        {
            c.Focus();
            if (c is TextBox tb) tb.CaretIndex = tb.Text.Length;
        }
    }

    private Control? FieldControl(FormField f)
    {
        double fs = f.FontSize > 0 ? f.FontSize * PdfFile.UnitsPerPoint : Math.Clamp(f.Area.Height * (f.Multiline ? 0.4 : 0.62), 7, 17);
        switch (f.Kind)
        {
            case FieldKind.Text:
            {
                var tb = new TextBox
                {
                    Text = f.Value, Tag = f.Name, IsReadOnly = f.ReadOnly, AcceptsReturn = f.Multiline, TextWrapping = f.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    FontFamily = new FontFamily("Arial"), FontSize = fs, Padding = new Thickness(2, 0, 2, 0), BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = FieldEdge,
                    Background = FieldFill, Foreground = Brushes.Transparent, CaretBrush = Brushes.Black, VerticalContentAlignment = f.Multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
                    Style = null, MinHeight = 0,
                };
                // The page shows the field's own look; the text box only shows its text while you type in it.
                tb.GotKeyboardFocus += (_, _) => { tb.Background = FieldFocus; tb.Foreground = Brushes.Black; };
                tb.LostKeyboardFocus += (_, e) =>
                {
                    tb.Background = FieldFill;
                    tb.Foreground = Brushes.Transparent;
                    if (tb.Text != f.Value) CommitField(f, tb.Text, (e.NewFocus as FrameworkElement)?.Tag as string);
                };
                tb.KeyDown += (_, e) => { if (e.Key == Key.Enter && !f.Multiline) { e.Handled = true; tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)); } };
                return tb;
            }
            case FieldKind.CheckBox:
            case FieldKind.Radio:
            {
                var toggle = new ToggleButton { Tag = f.Name, IsChecked = f.IsChecked, IsEnabled = !f.ReadOnly, Background = FieldFill, BorderBrush = FieldEdge, BorderThickness = new Thickness(1), Padding = new Thickness(0), Cursor = Cursors.Hand, Focusable = true };
                toggle.Template = CheckTemplate(f.Kind == FieldKind.Radio);
                toggle.Click += (_, _) =>
                {
                    string value = f.Kind == FieldKind.Radio ? f.OnValue : toggle.IsChecked == true ? f.OnValue : "Off";
                    CommitField(f, value, f.Name);
                };
                return toggle;
            }
            case FieldKind.ComboBox:
            case FieldKind.ListBox:
            {
                var combo = new ComboBox { Tag = f.Name, ItemsSource = f.Options, SelectedItem = f.Options.Contains(f.Value) ? f.Value : null, IsEnabled = !f.ReadOnly, FontSize = fs, FontFamily = new FontFamily("Arial"), Padding = new Thickness(2, 0, 2, 0), Background = FieldFill, MinHeight = 0, Opacity = 0.55 };
                combo.GotKeyboardFocus += (_, _) => combo.Opacity = 1;
                combo.LostKeyboardFocus += (_, _) => combo.Opacity = 0.55;
                combo.SelectionChanged += (_, _) => { if (combo.IsDropDownOpen || combo.IsKeyboardFocusWithin) { var v = combo.SelectedItem as string ?? ""; if (v != f.Value) CommitField(f, v, f.Name); } };
                return combo;
            }
            case FieldKind.Signature:
            {
                var b = new Button { Tag = f.Name, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand, Focusable = true };
                b.Template = TransparentTemplate();
                b.Click += (_, _) => SignField(f, b);
                return b;
            }
        }
        return null;
    }

    private static ControlTemplate CheckTemplate(bool radio)
    {
        var t = new ControlTemplate(typeof(ToggleButton));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radio ? 50 : 2));
        t.VisualTree = border;
        return t;
    }

    private static ControlTemplate TransparentTemplate()
    {
        var t = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        t.VisualTree = border;
        return t;
    }

    /// <summary>Saves a field's new value into the PDF (one undo step per field), then puts the keyboard back.</summary>
    private void CommitField(FormField f, string value, string? focusNext)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _focusAfterChange = focusNext;
            var values = new Dictionary<string, string> { [f.Name] = value };
            if (!Change(b => PdfOps.SetFieldValues(b, values), $"Fill in {f.Label}")) _focusAfterChange = null;
        }), DispatcherPriority.Input);
    }

    /// <summary>Fills in fields by name right away (self-test and Request signatures).</summary>
    public bool FillFields(IReadOnlyDictionary<string, string> values) => Change(b => PdfOps.SetFieldValues(b, values), "Fill in the form");

    private void SignField(FormField f, FrameworkElement anchor)
    {
        if (f.Signed)
        {
            HawkDialog.Info("Signed", f.SignedBy.Length > 0 ? $"This field was signed by {f.SignedBy}." : "This field is signed.", Ic.Verified);
            return;
        }
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        var mine = new MenuItem { Header = App.Settings.Signature == null ? "Create and add your signature…" : "Sign with your signature" };
        mine.Click += (_, _) => ESignField(f);
        menu.Items.Add(mine);
        var cert = new MenuItem { Header = "Sign with a digital ID…" };
        cert.Click += (_, _) => CertificateSignField(f);
        menu.Items.Add(cert);
        menu.IsOpen = true;
    }

    /// <summary>Signs a signature field with your saved (typed or drawn) signature.</summary>
    public bool ESignField(FormField f)
    {
        var sig = App.Settings.Signature;
        if (sig == null)
        {
            if (SelfTest.IsRunning) sig = App.Settings.Signature = new SignatureData { Typed = "Self Test" };
            else sig = SignatureDialog.Ask(false);
        }
        if (sig == null) return false;
        var size = SignatureDialog.SizeFor(sig, f.Area.Height * 0.8);
        double k = Math.Min(1, f.Area.Width * 0.95 / Math.Max(1, size.Width));
        var w = size.Width * k; var h = size.Height * k;
        var rect = new Rect(f.Area.X + (f.Area.Width - w) / 2, f.Area.Y + (f.Area.Height - h) / 2, w, h);
        var overlay = SignatureDialog.ToOverlay(sig, f.Page, rect);
        string who = App.Settings.AuthorName;
        return Change(b => PdfOps.MarkESigned(PdfOps.Stamp(b, [overlay]), f.Name, who), "Sign");
    }

    /// <summary>Signs a signature field with a digital ID.</summary>
    public bool CertificateSignField(FormField f, X509Certificate2? cert = null)
    {
        var pick = cert != null ? (cert, App.Settings.SignReason, App.Settings.SignLocation) : CertificatesView.PickId();
        if (pick == null) return false;
        var (c, reason, location) = pick.Value;
        var options = new SignOptions { Certificate = c, FieldName = f.Name, Reason = reason, Location = location };
        bool ok = Change(b => PdfSigning.Sign(b, options), "Sign with a digital ID");
        if (ok) Toaster.Show("Signed. Save to keep the signature.");
        return ok;
    }

    // ===== Requests: sending back =====

    private bool IsMyRequest()
    {
        string id = PdfOps.ReadCustomInfo(Document.Session.Bytes, SignRequests.RequestKey);
        return id.Length > 0 && App.Settings.SignRequests.Any(r => r.Id == id);
    }

    private async Task SendBackAsync()
    {
        var s = Document.Session;
        if ((s.IsDirty || s.FilePath == null) && !FileActions.Save(s)) return;
        await SignRequests.ReturnSignedAsync(Document.RequestedBy, Document.RequestedByEmail, Document.Title, s.FilePath!, App.Settings.AuthorName);
    }

    // ===== Edit text =====

    private readonly Dictionary<int, List<PdfParagraph>> _paragraphs = [];
    private byte[]? _paragraphBytes;
    private TextBox? _editor;
    private PdfParagraph? _editing;
    private int _editingPage = -1;
    private readonly Popup _editBar = new() { AllowsTransparency = true, StaysOpen = true, Placement = PlacementMode.Top, PopupAnimation = PopupAnimation.Fade };
    private TextStyle? _editStyle;

    /// <summary>The paragraphs of a page's own text (cached until the PDF changes).</summary>
    public List<PdfParagraph> ParagraphsOn(int page)
    {
        if (!ReferenceEquals(_paragraphBytes, Document.Session.Bytes)) { _paragraphs.Clear(); _paragraphBytes = Document.Session.Bytes; }
        if (!_paragraphs.TryGetValue(page, out var list))
        {
            try { list = PdfFile.Paragraphs(Document.Session.Bytes, page); } catch { list = []; }
            _paragraphs[page] = list;
        }
        return list;
    }

    private static readonly string[] EditFonts = ["Arial", "Calibri", "Cambria", "Georgia", "Segoe UI", "Tahoma", "Times New Roman", "Trebuchet MS", "Verdana", "Courier New", "Consolas"];

    private void OpenTextEditor(int page, PdfParagraph para)
    {
        if (_editing == para) return;
        CloseTextEditor(commit: true);
        if (!ReferenceEquals(_paragraphBytes, Document.Session.Bytes)) return; // the PDF just changed under us
        string family = PdfFile.MatchFamily(para.Font);
        _editStyle = new TextStyle(family, para.Size, para.Bold, para.Italic, para.Color);
        _editing = para;
        _editingPage = page;
        var box = Inflate(para.Box, 3);
        var tb = new TextBox
        {
            Text = para.EditText, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(1.5), Padding = new Thickness(1),
            Background = Brushes.White, Foreground = new SolidColorBrush(para.Color), CaretBrush = Brushes.Black, MinHeight = box.Height, Width = Math.Max(120, box.Width + 8),
            VerticalContentAlignment = VerticalAlignment.Top, Style = null,
        };
        tb.SetResourceReference(Control.BorderBrushProperty, "Brush.Accent");
        ApplyEditStyle(tb);
        Canvas.SetLeft(tb, box.X - 2);
        Canvas.SetTop(tb, box.Y - 2);
        tb.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; CloseTextEditor(commit: false); }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; CloseTextEditor(commit: true); }
        };
        _editor = tb;
        _rendered[page].Forms.Children.Add(tb);
        _rendered[page].Forms.IsHitTestVisible = true;
        RefreshOverlay(page);
        ShowEditBar(tb);
        tb.Loaded += (_, _) => { tb.Focus(); tb.CaretIndex = tb.Text.Length; };
    }

    private void ApplyEditStyle(TextBox tb)
    {
        if (_editStyle == null) return;
        tb.FontFamily = new FontFamily(_editStyle.Family);
        tb.FontSize = _editStyle.Size * PdfFile.UnitsPerPoint;
        tb.FontWeight = _editStyle.Bold ? FontWeights.Bold : FontWeights.Normal;
        tb.FontStyle = _editStyle.Italic ? FontStyles.Italic : FontStyles.Normal;
        tb.Foreground = new SolidColorBrush(_editStyle.Color);
        tb.TextAlignment = _editStyle.Align;
    }

    private void ShowEditBar(TextBox tb)
    {
        if (SelfTest.IsRunning) return;
        var bar = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(6), BorderThickness = new Thickness(1), Margin = new Thickness(6), Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.25 } };
        bar.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        bar.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var fonts = new ComboBox { Width = 150, MinHeight = 30, Margin = new Thickness(0, 0, 6, 0), ItemsSource = EditFonts.Contains(_editStyle!.Family) ? EditFonts : EditFonts.Prepend(_editStyle.Family).ToArray(), SelectedItem = _editStyle.Family, ToolTip = "Font" };
        fonts.SelectionChanged += (_, _) => { if (fonts.SelectedItem is string f) { _editStyle = _editStyle! with { Family = f }; ApplyEditStyle(tb); } };
        row.Children.Add(fonts);
        double[] sizes = [7, 8, 9, 10, 10.5, 11, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 60, 72];
        var size = new ComboBox { Width = 70, MinHeight = 30, IsEditable = true, Margin = new Thickness(0, 0, 6, 0), ItemsSource = sizes.Select(x => x.ToString("0.#")), Text = _editStyle.Size.ToString("0.#"), ToolTip = "Size (points)" };
        void SetSize() { if (double.TryParse(size.Text, out var v) && v >= 3 && v <= 200) { _editStyle = _editStyle! with { Size = v }; ApplyEditStyle(tb); } }
        size.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(new Action(SetSize));
        size.LostKeyboardFocus += (_, _) => SetSize();
        row.Children.Add(size);
        ToggleButton Toggle(string glyph, string tip, bool on, Action<bool> set)
        {
            var t = new ToggleButton { Style = Ui.S("ChipRadio") is Style st && st.TargetType.IsAssignableFrom(typeof(ToggleButton)) ? st : null, Content = Ui.Icon(glyph, 14), IsChecked = on, ToolTip = tip, Width = 32, Height = 30, Margin = new Thickness(0, 0, 4, 0) };
            t.Click += (_, _) => { set(t.IsChecked == true); ApplyEditStyle(tb); };
            return t;
        }
        row.Children.Add(Toggle(Ic.Bold, "Bold", _editStyle.Bold, v => _editStyle = _editStyle! with { Bold = v }));
        row.Children.Add(Toggle(Ic.Italic, "Italic", _editStyle.Italic, v => _editStyle = _editStyle! with { Italic = v }));
        var colors = new (string Name, Color C)[] { ("Original", _editStyle.Color), ("Black", Colors.Black), ("Gray", Color.FromRgb(0x55, 0x55, 0x55)), ("Red", Color.FromRgb(0xC4, 0x2F, 0x3D)), ("Blue", Color.FromRgb(0x1E, 0x40, 0xAF)), ("Green", Color.FromRgb(0x1F, 0x7A, 0x55)) };
        var color = new ComboBox { Width = 92, MinHeight = 30, Margin = new Thickness(0, 0, 6, 0), ItemsSource = colors.Select(c => c.Name), SelectedIndex = 0, ToolTip = "Color" };
        color.SelectionChanged += (_, _) => { if (color.SelectedIndex >= 0) { _editStyle = _editStyle! with { Color = colors[color.SelectedIndex].C }; ApplyEditStyle(tb); } };
        row.Children.Add(color);
        var align = new ComboBox { Width = 86, MinHeight = 30, Margin = new Thickness(0, 0, 8, 0), ItemsSource = new[] { "Left", "Center", "Right" }, SelectedIndex = 0, ToolTip = "Alignment" };
        align.SelectionChanged += (_, _) => { _editStyle = _editStyle! with { Align = align.SelectedIndex switch { 1 => TextAlignment.Center, 2 => TextAlignment.Right, _ => TextAlignment.Left } }; ApplyEditStyle(tb); };
        row.Children.Add(align);
        row.Children.Add(Ui.LabeledButton("Done", Ic.Check, () => CloseTextEditor(commit: true), "PrimaryButton").Also(b => { b.MinHeight = 30; b.Padding = new Thickness(12, 4, 12, 4); b.Margin = new Thickness(0, 0, 4, 0); b.ToolTip = "Apply (Ctrl+Enter)"; }));
        row.Children.Add(Ui.IconAction(Ic.Dismiss, "Cancel (Esc)", () => CloseTextEditor(commit: false), 14));
        bar.Child = row;
        _editBar.Child = bar;
        _editBar.PlacementTarget = tb;
        _editBar.IsOpen = true;
    }

    private void CloseTextEditor(bool commit)
    {
        if (_editor == null || _editing == null) { _editBar.IsOpen = false; return; }
        var tb = _editor;
        var para = _editing;
        int page = _editingPage;
        var style = _editStyle!;
        _editor = null;
        _editing = null;
        _editingPage = -1;
        _editBar.IsOpen = false;
        (tb.Parent as Panel)?.Children.Remove(tb);
        if (page >= 0 && page < _rendered.Count)
        {
            _rendered[page].Forms.IsHitTestVisible = Tool is ViewerTool.Select or ViewerTool.EditText;
            RefreshOverlay(page);
        }
        var original = new TextStyle(PdfFile.MatchFamily(para.Font), para.Size, para.Bold, para.Italic, para.Color);
        if (!commit || (tb.Text == para.EditText && style == original)) return;
        EditParagraph(para, tb.Text, style);
    }

    /// <summary>Replaces a paragraph's text (and look). Public for the self-test.</summary>
    public bool EditParagraph(PdfParagraph para, string text, TextStyle? style = null)
    {
        var s = style ?? new TextStyle(PdfFile.MatchFamily(para.Font), para.Size, para.Bold, para.Italic, para.Color);
        return Change(b => PdfFile.EditText(b, [new TextEdit(para, text, s)]), "Edit text");
    }

    /// <summary>Find and replace across the document: every paragraph with a match is rewritten.</summary>
    public void FindAndReplace()
    {
        var body = new StackPanel { Width = 400 };
        var find = new TextBox { Text = SearchQuery };
        var replace = new TextBox();
        body.Children.Add(HawkDialog.Field("Find", find));
        body.Children.Add(HawkDialog.Field("Replace with", replace));
        var matchCase = HawkDialog.Check("Match case");
        var whole = HawkDialog.Check("Whole words only");
        body.Children.Add(matchCase);
        body.Children.Add(whole);
        if (!HawkDialog.Form("Find and replace", "Replaces the text everywhere in this PDF. Paragraphs that change are set again in a matching font.", body, "Replace all", Ic.Search, () => find.Text.Length > 0)) return;
        int n = ReplaceAll(find.Text, replace.Text, matchCase.IsChecked == true, whole.IsChecked == true);
        Toaster.Show(n == 0 ? $"“{find.Text}” wasn't found." : $"Replaced {n} time{(n == 1 ? "" : "s")}. Ctrl+Z undoes it.");
    }

    /// <summary>Replaces text everywhere. Returns how many matches were replaced.</summary>
    public int ReplaceAll(string find, string replace, bool matchCase, bool wholeWords)
    {
        var pattern = wholeWords ? $@"\b{Regex.Escape(find)}\b" : Regex.Escape(find);
        var regex = new Regex(pattern, matchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
        var edits = new List<TextEdit>();
        int count = 0;
        for (int p = 0; p < PageCount; p++)
            foreach (var para in ParagraphsOn(p))
            {
                int matches = regex.Matches(para.EditText).Count;
                if (matches == 0) continue;
                count += matches;
                edits.Add(new TextEdit(para, regex.Replace(para.EditText, replace.Replace("$", "$$")), new TextStyle(PdfFile.MatchFamily(para.Font), para.Size, para.Bold, para.Italic, para.Color)));
            }
        if (edits.Count == 0) return 0;
        return Change(b => PdfFile.EditText(b, edits), $"Replace “{find}”") ? count : 0;
    }

    // ===== Find and redact, redact pages =====

    private static readonly (string Name, string Pattern)[] RedactPatterns =
    [
        ("Phone numbers", @"(\+?\d{1,2}[\s.-]?)?\(?\d{3}\)?[\s.-]?\d{3}[\s.-]?\d{4}"),
        ("Email addresses", @"[\w.+-]+@[\w-]+\.[\w.-]+"),
        ("Card numbers", @"\b(?:\d[ -]?){13,16}\b"),
        ("ID numbers (like 123-45-6789)", @"\b\d{3}-\d{2}-\d{4}\b"),
        ("Dates", @"\b\d{1,2}[/-]\d{1,2}[/-]\d{2,4}\b"),
    ];

    public void FindAndRedact()
    {
        var body = new StackPanel { Width = 420 };
        var words = new TextBox();
        body.Children.Add(HawkDialog.Field("Words or phrases", words, "Separate several with commas."));
        var checks = RedactPatterns.Select(p => HawkDialog.Check(p.Name)).ToList();
        var sp = new StackPanel();
        foreach (var c in checks) sp.Children.Add(c);
        body.Children.Add(HawkDialog.Field("Also find", sp));
        if (!HawkDialog.Form("Find and redact", "Every match is marked for redaction. Check them, then apply to remove them for good.", body, "Mark matches", Ic.Redact)) return;
        var patterns = words.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Regex.Escape).ToList();
        for (int i = 0; i < checks.Count; i++) if (checks[i].IsChecked == true) patterns.Add(RedactPatterns[i].Pattern);
        if (patterns.Count == 0) return;
        int n = MarkMatches(new Regex(string.Join("|", patterns.Select(x => $"(?:{x})")), RegexOptions.IgnoreCase));
        Toaster.Show(n == 0 ? "No matches found." : $"Marked {n} match{(n == 1 ? "" : "es")} for redaction.");
        if (n > 0) SetTool(ViewerTool.Redact);
    }

    /// <summary>Marks every match of a pattern for redaction. Returns how many.</summary>
    public int MarkMatches(Regex regex)
    {
        int n = 0;
        for (int p = 0; p < PageCount; p++)
        {
            var chars = Chars(p);
            if (chars.Length == 0) continue;
            var text = new string(chars.Select(c => c.C is '\r' or '\n' ? ' ' : c.C).ToArray());
            foreach (Match m in regex.Matches(text))
            {
                if (m.Length == 0) continue;
                var rects = MergeLines(chars.Skip(m.Index).Take(m.Length).Where(c => !char.IsWhiteSpace(c.C) && c.Box.Width > 0).Select(c => c.Box));
                foreach (var r in rects)
                {
                    if (!_redactions.TryGetValue(p, out var list)) _redactions[p] = list = [];
                    list.Add(Inflate(r, 1));
                }
                n++;
            }
            RefreshOverlay(p);
        }
        BuildBanner();
        return n;
    }

    public void RedactPages()
    {
        var range = HawkDialog.Input("Redact whole pages", $"Which pages? For example 2, 4-6. ({PageCount} pages)", CurrentPage.ToString(), "Mark pages", glyph: Ic.Redact);
        if (range == null) return;
        var pages = ToolKit.ParseRange(range, PageCount);
        if (pages == null) { HawkDialog.Error("Those pages don't make sense", $"Type pages between 1 and {PageCount}, like 2, 4-6."); return; }
        foreach (var p in pages)
        {
            if (!_redactions.TryGetValue(p, out var list)) _redactions[p] = list = [];
            list.Add(new Rect(0, 0, Document.Pages[p].Width, Document.Pages[p].Height));
            RefreshOverlay(p);
        }
        BuildBanner();
        SetTool(ViewerTool.Redact);
    }

    // ===== Measure =====

    private MeasureKind _measureKind = MeasureKind.Distance;
    private readonly List<Point> _measurePts = [];
    private int _measurePage = -1;
    private Point? _measureHover;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PdfSession, MeasureScale> Scales = new();

    public MeasureScale Scale
    {
        get => Scales.TryGetValue(Document.Session, out var s) ? s : new MeasureScale();
        set => Scales.AddOrUpdate(Document.Session, value);
    }

    public MeasureKind MeasureMode => _measureKind;

    public void StartMeasuring(MeasureKind kind)
    {
        _measureKind = kind;
        _measurePts.Clear();
        _measurePage = -1;
        if (Tool != ViewerTool.Measure) SetTool(ViewerTool.Measure);
        else { BuildBanner(); UpdateStatus(); }
    }

    /// <summary>Saves the measurement in progress as a comment on the page.</summary>
    public void FinishMeasurement()
    {
        int page = _measurePage;
        var pts = _measurePts.ToArray();
        _measurePts.Clear();
        _measurePage = -1;
        _measureHover = null;
        if (page >= 0) RefreshOverlay(page);
        if (page < 0 || pts.Length < 2 || (_measureKind == MeasureKind.Area && pts.Length < 3)) return;
        var label = Scale.Describe(_measureKind, pts);
        var m = new Measurement { Page = page, Kind = _measureKind, Points = pts, Label = label, Author = App.Settings.AuthorName, Color = MeasureColor };
        if (Change(b => PdfOps.AddMeasurements(b, [m]), "Measure")) Toaster.Show(label);
    }

    /// <summary>Measures without the mouse (self-test).</summary>
    public void Measure(int page, MeasureKind kind, params Point[] points)
    {
        StartMeasuring(kind);
        _measurePage = page;
        _measurePts.AddRange(points);
        FinishMeasurement();
    }

    private void SetScale()
    {
        var current = Scale;
        var body = new StackPanel { Width = 400 };
        var value = new TextBox { Text = current.Value.ToString("0.####"), Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
        var unit = HawkDialog.Choices(MeasureScale.Units, Math.Max(0, Array.IndexOf(MeasureScale.Units, current.Unit)));
        body.Children.Add(HawkDialog.Field("1 inch on the page equals", value));
        body.Children.Add(HawkDialog.Field("Unit", unit));
        var presets = new WrapPanel();
        foreach (var (label, v, u) in new[] { ("Actual size", 1.0, "in"), ("1/4 in = 1 ft", 4.0, "ft"), ("1/8 in = 1 ft", 8.0, "ft"), ("1:100 (metric)", 2.54, "m"), ("1:50 (metric)", 1.27, "m") })
            presets.Children.Add(Ui.LabeledButton(label, null, () => { value.Text = v.ToString("0.####"); unit.Select(Array.IndexOf(MeasureScale.Units, u)); }).Also(b => { b.Margin = new Thickness(0, 0, 6, 6); b.Padding = new Thickness(10, 4, 10, 4); }));
        body.Children.Add(HawkDialog.Field("Common scales", presets));
        if (!HawkDialog.Form("Set the scale", "Match the drawing's scale so measurements come out in real units.", body, "Save", Ic.Ruler,
            () => double.TryParse(value.Text, out var x) && x > 0)) return;
        Scale = new MeasureScale(double.Parse(value.Text), MeasureScale.Units[unit.SelectedIndex]);
        BuildBanner();
    }

    // ===== Placing form fields =====

    private FieldPlacement? _placement;
    private FieldKind _placeKind = FieldKind.Text;
    private bool _placeDate;
    private int _placeSigner;

    /// <summary>Starts placing fields (Prepare a form, or a signature request's fields for each signer).</summary>
    public void StartFieldPlacement(FieldPlacement? placement)
    {
        _placement = placement ?? new FieldPlacement();
        _placeKind = _placement.Signers.Count > 0 ? FieldKind.Signature : FieldKind.Text;
        _placeDate = false;
        _placeSigner = 0;
        SetTool(ViewerTool.AddField);
        _placement = placement ?? _placement;
        BuildBanner();
    }

    public void SetFieldKind(FieldKind kind, bool date = false) { _placeKind = kind; _placeDate = date; BuildBanner(); }

    private static Size DefaultSize(FieldKind kind, bool date) => kind switch
    {
        FieldKind.CheckBox or FieldKind.Radio => new Size(16, 16),
        FieldKind.Signature => new Size(200, 48),
        FieldKind.ComboBox => new Size(170, 22),
        _ => date ? new Size(110, 22) : new Size(200, 22),
    };

    /// <summary>Adds a field where you dragged (or at the usual size where you clicked). Public for the self-test.</summary>
    public void PlaceField(int page, Rect drag, Point p)
    {
        if (_placement == null) return;
        var size = DefaultSize(_placeKind, _placeDate);
        double u = PdfFile.UnitsPerPoint;
        var area = drag.Width > 8 && drag.Height > 8 && _placeKind is not (FieldKind.CheckBox or FieldKind.Radio)
            ? drag
            : new Rect(p.X - (_placeKind is FieldKind.CheckBox or FieldKind.Radio ? size.Width * u / 2 : 0), p.Y - size.Height * u / 2, size.Width * u, size.Height * u);
        var signer = _placement.Signers.Count > 0 ? _placement.Signers[Math.Clamp(_placeSigner, 0, _placement.Signers.Count - 1)] : (Name: "", Email: "");
        string kindName = _placeDate ? "Date" : _placeKind switch { FieldKind.CheckBox => "Check box", FieldKind.Radio => "Choice", FieldKind.ComboBox => "Dropdown", FieldKind.Signature => "Signature", _ => "Text" };
        string first = signer.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        string suggested = PdfOps.UniqueName(Document.Fields.Select(f => f.Name), first.Length > 0 ? $"{kindName} ({first})" : kindName);
        string[] options = [];
        string export = "Yes";
        string name = suggested;
        if (_placeKind == FieldKind.ComboBox)
        {
            var body = new StackPanel { Width = 380 };
            var nameBox = new TextBox { Text = suggested };
            var opts = new TextBox { AcceptsReturn = true, MinHeight = 100, TextWrapping = TextWrapping.Wrap, Text = SelfTest.IsRunning ? "Red\nGreen\nBlue" : "" };
            body.Children.Add(HawkDialog.Field("Name", nameBox));
            body.Children.Add(HawkDialog.Field("Choices", opts, "One per line."));
            if (!HawkDialog.Form("Add a dropdown", null, body, "Add", Ic.Form, () => nameBox.Text.Trim().Length > 0 && opts.Text.Trim().Length > 0)) return;
            name = nameBox.Text.Trim();
            options = opts.Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        else if (_placeKind == FieldKind.Radio)
        {
            var groups = Document.Fields.Where(f => f.Kind == FieldKind.Radio).Select(f => f.Name).Distinct().ToList();
            var body = new StackPanel { Width = 380 };
            var group = new TextBox { Text = groups.LastOrDefault() ?? "Choice" };
            var value = new TextBox { Text = $"Option {Document.Fields.Count(f => f.Kind == FieldKind.Radio && f.Name == group.Text) + 1}" };
            body.Children.Add(HawkDialog.Field("Group", group, "Buttons in the same group: only one can be picked."));
            body.Children.Add(HawkDialog.Field("This button's value", value));
            if (!HawkDialog.Form("Add a choice button", null, body, "Add", Ic.Form, () => group.Text.Trim().Length > 0 && value.Text.Trim().Length > 0)) return;
            name = group.Text.Trim();
            export = value.Text.Trim();
        }
        else if (_placement.Signers.Count == 0 && !SelfTest.IsRunning)
        {
            var typed = HawkDialog.Input($"Name this {kindName.ToLowerInvariant()} field", "Shown to people filling in the form (and read by screen readers).", suggested, "Add", glyph: Ic.Form);
            if (string.IsNullOrWhiteSpace(typed)) return;
            name = typed.Trim();
        }
        var field = new NewField
        {
            Kind = _placeKind, Name = name, Page = page, Area = area, Options = options, ExportValue = export,
            Tooltip = _placeKind == FieldKind.Radio ? name : name, Signer = signer.Name, SignerEmail = signer.Email,
            Value = _placeDate && _placement.Signers.Count == 0 ? "" : "",
        };
        Change(b => PdfOps.AddFields(b, [field]), $"Add {kindName.ToLowerInvariant()} field");
    }

    // ===== Certificate signatures =====

    private (X509Certificate2 Cert, string Reason, string Location)? _signCert;

    /// <summary>Picks a digital ID, then lets you drag where the signature goes.</summary>
    public void StartCertificateSigning(X509Certificate2? cert = null)
    {
        var unsigned = Document.Fields.FirstOrDefault(f => f.NeedsSigning);
        var pick = cert != null ? (cert, App.Settings.SignReason, App.Settings.SignLocation) : CertificatesView.PickId();
        if (pick == null) return;
        if (unsigned != null && !SelfTest.IsRunning && HawkDialog.Choose("Sign the signature field?", $"This PDF has a signature field ({unsigned.Label}). Sign it, or put your signature somewhere else?", ["Somewhere else", "Sign the field"], 1, 0, Ic.Certificate) == 1)
        {
            CertificateSignField(unsigned, pick.Value.Item1);
            return;
        }
        SetTool(ViewerTool.SignCertificate);
        _signCert = pick;
        BuildBanner();
    }

    public void PlaceCertificateSignature(int page, Rect drag, Point p)
    {
        if (_signCert is not { } sc) return;
        double u = PdfFile.UnitsPerPoint;
        var area = drag.Width > 30 && drag.Height > 14 ? drag : new Rect(p.X - 110 * u, p.Y - 28 * u, 220 * u, 56 * u);
        SignWithCertificate(page, area, sc.Cert, sc.Reason, sc.Location);
    }

    /// <summary>Signs with a digital ID at a spot on a page (Rect.Empty for an invisible signature).</summary>
    public bool SignWithCertificate(int page, Rect area, X509Certificate2 cert, string reason, string location)
    {
        var options = new SignOptions { Certificate = cert, Page = page, Area = area, Reason = reason, Location = location };
        SetTool(ViewerTool.Select);
        bool ok = Change(b => PdfSigning.Sign(b, options), "Sign with a digital ID");
        if (ok) Toaster.Show("Signed. Save to keep the signature.");
        return ok;
    }

    // ===== Signatures panel =====

    private List<SignatureCheck>? _checks;
    private byte[]? _checksBytes;

    /// <summary>The certificate signatures in the PDF and how they check out (cached until the PDF changes).</summary>
    public List<SignatureCheck> Signatures()
    {
        if (!ReferenceEquals(_checksBytes, Document.Session.Bytes))
        {
            try { _checks = PdfSigning.Verify(Document.Session.Bytes, App.Settings.TrustedCertificates); }
            catch { _checks = []; }
            _checksBytes = Document.Session.Bytes;
        }
        return _checks ?? [];
    }

    private FrameworkElement BuildSignaturesPanel()
    {
        var sp = new StackPanel { Margin = new Thickness(14, 0, 14, 16) };
        var checks = Signatures();
        var fields = Document.Fields.Where(f => f.Kind == FieldKind.Signature).ToList();
        if (checks.Count == 0 && fields.Count == 0)
        {
            var empty = new StackPanel { Margin = new Thickness(0, 30, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            empty.Children.Add(Ui.Icon(Ic.Certificate, 26, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center));
            empty.Children.Add(Ui.Text("Not signed", size: 14, weight: FontWeights.SemiBold).Also(t => { t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 8, 0, 2); }));
            empty.Children.Add(Ui.Wrap("Sign with a digital ID to prove who signed and show if anything changes afterwards.", muted: true, size: 12.5).Also(t => t.TextAlignment = TextAlignment.Center));
            sp.Children.Add(empty);
        }
        foreach (var c in checks)
        {
            var card = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var (glyph, brush) = !c.Intact ? (Ic.Dismiss, "Brush.Danger") : c.ChangedAfter ? (Ic.Warning, "Brush.Warn") : c.Trusted ? (Ic.Verified, "Brush.Accent") : (Ic.CheckCircle, "Brush.Accent");
            head.Children.Add(Ui.Icon(glyph, 18, brush, true).Also(i => { i.Margin = new Thickness(0, 0, 10, 0); DockPanel.SetDock(i, Dock.Left); }));
            var who = new StackPanel();
            who.Children.Add(Ui.Text(c.Signer, size: 13.5, weight: FontWeights.SemiBold));
            who.Children.Add(Ui.Text(c.When is { } w ? When.Full(w) : c.FieldName, muted: true, size: 11.5));
            head.Children.Add(who);
            card.Children.Add(head);
            card.Children.Add(Ui.Wrap(c.Summary, size: 12.5, lineHeight: 18));
            if (c.Reason.Length > 0) card.Children.Add(Ui.Text("Reason: " + c.Reason, muted: true, size: 12).Also(t => t.Margin = new Thickness(0, 4, 0, 0)));
            if (c.Location.Length > 0) card.Children.Add(Ui.Text("Location: " + c.Location, muted: true, size: 12));
            if (c.Problem.Length > 0 && !c.Intact) card.Children.Add(Ui.Wrap(c.Problem, muted: true, size: 11.5).Also(t => t.Margin = new Thickness(0, 4, 0, 0)));
            var actions = new WrapPanel { Margin = new Thickness(-8, 6, 0, -6) };
            if (!c.Area.IsEmpty) actions.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Show" }.Also(b => b.Click += (_, _) => ShowSpot(c.Page, c.Area)));
            if (c.Certificate is { } cert)
            {
                actions.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Certificate" }.Also(b => b.Click += (_, _) => CertificatesView.ShowCertificate(cert)));
                if (!c.Trusted)
                    actions.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Trust this identity" }.Also(b => b.Click += (_, _) =>
                    {
                        if (!HawkDialog.Confirm("Trust this identity?", $"Only do this if you know this certificate really belongs to {c.Signer} (for example, they gave it to you). Its fingerprint is {cert.Thumbprint}.", "Trust", "Cancel", Ic.Verified)) return;
                        App.Settings.TrustedCertificates.Add(cert.Thumbprint);
                        App.Settings.Save();
                        _checksBytes = null;
                        ShowRightPanel(RightPanel.Signatures);
                        BuildBanner();
                    }));
            }
            card.Children.Add(actions);
            sp.Children.Add(new Border { Style = Ui.S("Card"), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10), Child = card });
        }
        var open = fields.Where(f => !f.Signed).ToList();
        if (open.Count > 0)
        {
            sp.Children.Add(new TextBlock { Text = "WAITING TO BE SIGNED", Style = Ui.S("SectionLabel"), Margin = new Thickness(2, 10, 0, 8) });
            foreach (var f in open)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                var target = f;
                row.Children.Add(Ui.LabeledButton("Sign", Ic.Signature, () => SignField(target, row), "PrimaryButton").Also(b => { b.Padding = new Thickness(10, 3, 10, 3); b.MinHeight = 28; DockPanel.SetDock(b, Dock.Right); }));
                var t = new StackPanel();
                t.Children.Add(Ui.Text(f.Label, size: 13));
                t.Children.Add(Ui.Text($"Page {f.Page + 1}" + (f.Signer.Length > 0 ? $" · for {f.Signer}" : ""), muted: true, size: 11.5));
                row.Children.Add(t);
                sp.Children.Add(row);
            }
        }
        foreach (var f in fields.Where(f => f.Signed && f.SignedBy.Length > 0 && !checks.Any(c => c.FieldName == f.Name)))
            sp.Children.Add(Ui.Wrap($"“{f.Label}” signed by {f.SignedBy} (electronic signature, page {f.Page + 1}).", muted: true, size: 12.5).Also(t => t.Margin = new Thickness(2, 0, 0, 8)));
        var sign = Ui.LabeledButton("Sign", Ic.Certificate, () => StartCertificateSigning(), "PrimaryButton").Also(b => { b.Padding = new Thickness(12, 5, 12, 5); b.MinHeight = 30; b.ToolTip = "Sign with a digital ID"; });
        return PanelShell("Signatures", checks.Count == 0 ? "Certificate signatures" : checks.Count == 1 ? "1 signature" : $"{checks.Count} signatures", sp, sign);
    }

    // ===== Accessibility tags panel =====

    private FrameworkElement BuildTagsPanel()
    {
        var sp = new StackPanel { Margin = new Thickness(8, 0, 8, 16) };
        List<(int Page, List<PdfFile.TagNode> Tags)> tags;
        try { tags = PdfFile.Tags(Document.Session.Bytes); } catch { tags = []; }
        if (tags.Count == 0)
        {
            sp.Children.Add(Ui.Wrap("This PDF isn't tagged, so screen readers can't follow its structure.", muted: true, size: 12.5).Also(t => t.Margin = new Thickness(8, 4, 8, 10)));
            sp.Children.Add(Ui.LabeledButton("Check accessibility", Ic.Accessibility, () => MainWindow.Instance?.GoTo("accessibility"), "PrimaryButton").Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(8, 0, 0, 0); }));
            return PanelShell("Tags", "Reading order", sp);
        }
        var tree = new TreeView { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        foreach (var (page, nodes) in tags)
        {
            var pageItem = new TreeViewItem { Header = $"Page {page + 1}", IsExpanded = page < 2, FontWeight = FontWeights.SemiBold };
            int p = page;
            pageItem.Selected += (_, e) => { if (e.OriginalSource == pageItem) GoToPage(p + 1); };
            foreach (var n in nodes) pageItem.Items.Add(TagItem(n, 0));
            tree.Items.Add(pageItem);
        }
        tree.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        sp.Children.Add(tree);
        return PanelShell("Tags", "Reading order for screen readers", sp);
    }

    private static TreeViewItem TagItem(PdfFile.TagNode n, int depth)
    {
        string label = n.Type switch { "P" => "Paragraph", "H1" => "Heading 1", "H2" => "Heading 2", "H3" => "Heading 3", "Figure" => "Picture", "Table" => "Table", "L" => "List", "LI" => "List item", "Link" => "Link", "Document" => "Document", "Sect" => "Section", "Span" => "Span", _ => n.Type };
        if (n.Type == "Figure") label += n.AltText.Length > 0 ? $": “{n.AltText}”" : " (no description)";
        else if (n.Title.Length > 0) label += $": {n.Title}";
        var item = new TreeViewItem { Header = label, IsExpanded = depth < 1, FontWeight = FontWeights.Normal };
        if (n.Type == "Figure" && n.AltText.Length == 0) item.SetResourceReference(Control.ForegroundProperty, "Brush.Warn");
        if (depth < 10) foreach (var c in n.Children) item.Items.Add(TagItem(c, depth + 1));
        return item;
    }

    // ===== Banner for the new tools =====

    private bool FeatureBanner(ref string? glyph, ref string? text, List<Button> actions)
    {
        Button Chip(string label, bool on, Action click) => Ui.LabeledButton(label, null, click, on ? "PrimaryButton" : "GhostButton");
        if (Tool == ViewerTool.AddField && _placement != null)
        {
            glyph = Ic.Form;
            var signer = _placement.Signers.Count > 0 ? _placement.Signers[Math.Clamp(_placeSigner, 0, _placement.Signers.Count - 1)] : (Name: "", Email: "");
            text = signer.Name.Length > 0 ? $"Add fields for {signer.Name}. Drag a box where each goes." : "Add fields: pick a kind, then drag a box where it goes.";
            if (_placement.Signers.Count > 1)
                actions.Add(Ui.LabeledButton($"For: {signer.Name.Split(' ')[0]}", Ic.Person, () => { _placeSigner = (_placeSigner + 1) % _placement.Signers.Count; BuildBanner(); }));
            if (_placement.Signers.Count > 0)
            {
                actions.Add(Chip("Signature", _placeKind == FieldKind.Signature, () => SetFieldKind(FieldKind.Signature)));
                actions.Add(Chip("Date", _placeKind == FieldKind.Text && _placeDate, () => SetFieldKind(FieldKind.Text, date: true)));
                actions.Add(Chip("Text", _placeKind == FieldKind.Text && !_placeDate, () => SetFieldKind(FieldKind.Text)));
                actions.Add(Chip("Check box", _placeKind == FieldKind.CheckBox, () => SetFieldKind(FieldKind.CheckBox)));
            }
            else
            {
                actions.Add(Chip("Text", _placeKind == FieldKind.Text && !_placeDate, () => SetFieldKind(FieldKind.Text)));
                actions.Add(Chip("Check box", _placeKind == FieldKind.CheckBox, () => SetFieldKind(FieldKind.CheckBox)));
                actions.Add(Chip("Choice", _placeKind == FieldKind.Radio, () => SetFieldKind(FieldKind.Radio)));
                actions.Add(Chip("Dropdown", _placeKind == FieldKind.ComboBox, () => SetFieldKind(FieldKind.ComboBox)));
                actions.Add(Chip("Date", _placeKind == FieldKind.Text && _placeDate, () => SetFieldKind(FieldKind.Text, date: true)));
                actions.Add(Chip("Signature", _placeKind == FieldKind.Signature, () => SetFieldKind(FieldKind.Signature)));
            }
            var back = _placement.ReturnTo;
            actions.Add(Ui.LabeledButton("Done", Ic.Check, () => { SetTool(ViewerTool.Select); MainWindow.Instance?.GoTo(back, force: true); }, "PrimaryButton"));
            return true;
        }
        if (Tool == ViewerTool.Measure)
        {
            glyph = Ic.Ruler;
            text = Scale.Value == 1 && Scale.Unit == "in" ? "Actual size" : $"1 in = {Scale.Value:0.##} {Scale.Unit}";
            actions.Add(Chip("Distance", _measureKind == MeasureKind.Distance, () => StartMeasuring(MeasureKind.Distance)));
            actions.Add(Chip("Perimeter", _measureKind == MeasureKind.Perimeter, () => StartMeasuring(MeasureKind.Perimeter)));
            actions.Add(Chip("Area", _measureKind == MeasureKind.Area, () => StartMeasuring(MeasureKind.Area)));
            actions.Add(Ui.LabeledButton("Set scale…", Ic.Settings, SetScale));
            actions.Add(Ui.LabeledButton("Done", Ic.Check, () => SetTool(ViewerTool.Select), "PrimaryButton"));
            return true;
        }
        if (Tool == ViewerTool.SignCertificate && _signCert is { } sc)
        {
            glyph = Ic.Certificate;
            text = $"Drag a box where the signature of {PdfSigning.DisplayName(sc.Cert)} should go.";
            actions.Add(Ui.LabeledButton("Sign without a visible signature", null, () => SignWithCertificate(0, Rect.Empty, sc.Cert, sc.Reason, sc.Location)));
            actions.Add(Ui.LabeledButton("Cancel", null, () => SetTool(ViewerTool.Select)));
            return true;
        }
        if (Tool == ViewerTool.EditText)
        {
            glyph = Ic.Pencil;
            text = "Edit text: click a paragraph to change it. Ctrl+Enter applies, Esc cancels.";
            actions.Add(Ui.LabeledButton("Find and replace…", Ic.Search, FindAndReplace));
            actions.Add(Ui.LabeledButton("Done", Ic.Check, () => SetTool(ViewerTool.Select), "PrimaryButton"));
            return true;
        }
        return false;
    }
}
