using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using PaperHawk.Models;

namespace PaperHawk.Views;

/// <summary>
/// PaperHawk's dialog box: a rounded Hawkline card with an icon, a title, a message, optional fields and buttons.
/// Enter presses the main button and Esc cancels. Replaces the plain Windows message boxes.
/// </summary>
public sealed class HawkDialog : Window
{
    /// <summary>Self-test hook: when set, dialogs don't open; this answers them instead (button index, or null for the
    /// default). Input dialogs return their initial text.</summary>
    public static Func<string, int?>? AutoAnswer { get; set; }

    private int _result = -1;
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
    private readonly StackPanel _body = new();
    private Func<bool>? _validate;
    private int _cancelIndex = -1;

    private HawkDialog(string title, string? message, string glyph, bool danger)
    {
        Title = title;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = false;
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true, IsVisible: true } && owner != this) { Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var card = new Border
        {
            CornerRadius = new CornerRadius(16), Padding = new Thickness(26, 24, 26, 22), Margin = new Thickness(24), BorderThickness = new Thickness(1),
            MinWidth = 400, MaxWidth = 560,
            Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 6, Opacity = 0.3, Direction = 270 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var root = new StackPanel();

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, message == null ? 14 : 10) };
        var tile = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
        tile.SetResourceReference(Border.BackgroundProperty, danger ? "Brush.AccentSoft" : "Brush.AccentSoft");
        tile.Child = Ui.Icon(glyph, 19, danger ? "Brush.Danger" : "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center);
        DockPanel.SetDock(tile, Dock.Left);
        head.Children.Add(tile);
        var t = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        t.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        head.Children.Add(t);
        root.Children.Add(head);
        if (message != null) root.Children.Add(Ui.Wrap(message, muted: true, size: 13.5, lineHeight: 20).Also(m => m.Margin = new Thickness(54, 0, 0, 4)));
        _body.Margin = new Thickness(54, 6, 0, 0);
        root.Children.Add(_body);
        root.Children.Add(_buttons);
        card.Child = root;
        Content = card;

        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is Border or Grid or StackPanel) try { DragMove(); } catch { } };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { _result = _cancelIndex; Close(); e.Handled = true; }
        };
        Loaded += (_, _) =>
        {
            var first = FindFirstInput(_body);
            (first ?? (UIElement?)_buttons.Children.OfType<Button>().LastOrDefault())?.Focus();
        };
    }

    private static UIElement? FindFirstInput(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox or PasswordBox) return (UIElement)child;
            if (FindFirstInput(child) is { } found) return found;
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is TextBox or PasswordBox) return (UIElement)child;
            if (FindFirstInput(child) is { } found) return found;
        }
        return null;
    }

    private void AddButtons(string[] labels, int defaultIndex, int cancelIndex, bool danger)
    {
        _cancelIndex = cancelIndex;
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            bool primary = i == defaultIndex;
            var b = new Button
            {
                Content = labels[i],
                Style = Ui.S(primary ? "PrimaryButton" : "GhostButton"),
                Margin = new Thickness(8, 0, 0, 0),
                MinWidth = 96,
                IsDefault = primary,
                IsCancel = i == cancelIndex,
            };
            if (primary && danger) b.SetResourceReference(BackgroundProperty, "Brush.Danger");
            b.Click += (_, _) =>
            {
                if (index == defaultIndex && _validate != null && !_validate()) return;
                _result = index;
                Close();
            };
            _buttons.Children.Add(b);
        }
    }

    private int Run()
    {
        if (AutoAnswer != null) return -2;
        ShowDialog();
        return _result;
    }

    private static int? Auto(string title) => AutoAnswer?.Invoke(title);

    // ===== Ready-made dialogs =====

    /// <summary>A question with buttons; returns the index of the button clicked, or -1 when closed with Esc.</summary>
    public static int Choose(string title, string message, string[] buttons, int defaultIndex = 0, int cancelIndex = -1, string glyph = Ic.Info, bool danger = false)
    {
        if (AutoAnswer != null) return Auto(title) ?? defaultIndex;
        var d = new HawkDialog(title, message, glyph, danger);
        d.AddButtons(buttons, defaultIndex, cancelIndex < 0 ? buttons.Length - 1 : cancelIndex, danger);
        return d.Run();
    }

    public static bool Confirm(string title, string message, string ok = "OK", string cancel = "Cancel", string glyph = Ic.Info, bool danger = false)
        => Choose(title, message, [cancel, ok], defaultIndex: 1, cancelIndex: 0, glyph, danger) == 1;

    public static void Info(string title, string message, string glyph = Ic.Info) => Choose(title, message, ["OK"], 0, 0, glyph);

    public static void Error(string title, string message) => Choose(title, message, ["OK"], 0, 0, Ic.Warning, danger: true);

    /// <summary>Asks for a line (or lines) of text. Returns null when cancelled.</summary>
    public static string? Input(string title, string? message, string initial = "", string ok = "OK", bool multiline = false, string? label = null, string glyph = Ic.Pencil)
    {
        if (AutoAnswer != null) return Auto(title) == -1 ? null : initial;
        var d = new HawkDialog(title, message, glyph, false);
        if (label != null) d._body.Children.Add(Ui.Text(label, muted: true, size: 12).Also(l => l.Margin = new Thickness(0, 0, 0, 5)));
        var box = new TextBox { Text = initial, MinWidth = 340, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multiline ? 110 : 36, VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center };
        if (multiline) box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        box.Loaded += (_, _) => box.SelectAll();
        d._body.Children.Add(box);
        d.AddButtons(["Cancel", ok], 1, 0, false);
        return d.Run() == 1 ? box.Text : null;
    }

    /// <summary>Asks for a password (with an optional error from the previous try). Returns null when cancelled.</summary>
    public static string? Password(string title, string message, string? error = null, string ok = "Open")
    {
        if (AutoAnswer != null) return null;
        var d = new HawkDialog(title, message, Ic.Lock, false);
        var box = new PasswordBox { MinWidth = 340 };
        d._body.Children.Add(box);
        if (error != null) d._body.Children.Add(Ui.Text(error, size: 12.5, brushKey: "Brush.Danger").Also(e => e.Margin = new Thickness(0, 6, 0, 0)));
        d.AddButtons(["Cancel", ok], 1, 0, false);
        return d.Run() == 1 ? box.Password : null;
    }

    /// <summary>A dialog with your own fields. <paramref name="validate"/> can refuse the main button (show the problem in
    /// the form and return false). Returns true when the main button was clicked.</summary>
    public static bool Form(string title, string? message, FrameworkElement body, string ok = "OK", string glyph = Ic.Settings, Func<bool>? validate = null, string cancel = "Cancel")
    {
        if (AutoAnswer != null) return (Auto(title) ?? 1) == 1 && (validate?.Invoke() ?? true);
        var d = new HawkDialog(title, message, glyph, false) { _validate = validate };
        d._body.Children.Add(body);
        d.AddButtons([cancel, ok], 1, 0, false);
        return d.Run() == 1;
    }

    // ===== Small form helpers =====

    public static FrameworkElement Field(string label, UIElement input, string? hint = null)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        sp.Children.Add(Ui.Text(label, muted: true, size: 12).Also(l => l.Margin = new Thickness(0, 0, 0, 5)));
        sp.Children.Add(input);
        if (hint != null) sp.Children.Add(Ui.Wrap(hint, muted: true, size: 11.5).Also(h => h.Margin = new Thickness(0, 4, 0, 0)));
        return sp;
    }

    public static Segmented Choices(IEnumerable<string> items, int selected = 0) => new(items, selected);

    public static CheckBox Check(string text, bool on = false) => new() { Content = text, IsChecked = on, Margin = new Thickness(0, 0, 0, 8) };
}

/// <summary>A row of chip buttons where one is picked (used instead of drop-down lists).</summary>
public sealed class Segmented : WrapPanel
{
    private readonly List<RadioButton> _items = [];
    public int SelectedIndex { get; private set; }
    public string SelectedText => (string)_items[SelectedIndex].Tag;
    public event Action? Changed;

    public Segmented(IEnumerable<string> items, int selected = 0)
    {
        string group = "Seg" + Guid.NewGuid().ToString("N");
        int i = 0;
        foreach (var text in items)
        {
            int index = i++;
            var rb = new RadioButton { Style = Ui.S("ChipRadio"), Content = text, Tag = text, GroupName = group, IsChecked = index == selected, Margin = new Thickness(0, 0, 6, 6) };
            rb.Checked += (_, _) => { SelectedIndex = index; Changed?.Invoke(); };
            _items.Add(rb);
            Children.Add(rb);
        }
        SelectedIndex = Math.Clamp(selected, 0, Math.Max(0, _items.Count - 1));
    }

    public void Select(int index) { if (index >= 0 && index < _items.Count) _items[index].IsChecked = true; }
}
