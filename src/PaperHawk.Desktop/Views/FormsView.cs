using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Prepare a form: find where fields belong automatically, add fields by hand, and manage the fields a PDF
/// has (description, required, remove), plus flattening the form when it's done.</summary>
public sealed class FormsView : UserControl
{
    public int FieldCount { get; }

    public FormsView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Form, "Prepare a form", "Turn a PDF into a form people can fill in and sign in any PDF app."));
        root.Children.Add(ToolKit.TargetBar("forms", "Prepare a form"));
        var doc = ToolKit.Target;
        if (doc == null) { Content = root; return; }

        var start = new WrapPanel();
        Button? detect = null;
        detect = Ui.LabeledButton("Find fields automatically", Ic.Sparkle, () => _ = ToolKit.Busy(detect!, "Looking…", async () =>
        {
            int n = await DetectAsync(doc.Session);
            if (n == 0) HawkDialog.Info("No fields found", "PaperHawk looks for blank lines, underscores and small boxes. Add fields by hand instead: pick a kind and drag where it goes.", Ic.Form);
            else
            {
                Toaster.Show($"Added {n} field{(n == 1 ? "" : "s")}. Check them, then save.");
                MainWindow.Instance?.OpenDocument(doc.Session.ToDocument());
            }
        }, "Couldn't find fields"), "PrimaryButton");
        start.Children.Add(detect.Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        start.Children.Add(Ui.LabeledButton("Add fields by hand", Ic.Add, () => Place(doc.Session)).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        root.Children.Add(ToolKit.Card("Add fields", Ic.Form, "Finds blank lines, underscores and check boxes on the pages and puts the right field on each, named from its label. Or drag fields onto the page yourself: text, check boxes, choices, dropdowns, dates and signatures.", start));

        var fields = doc.Fields.GroupBy(f => f.Name).Select(g => g.First()).ToList();
        FieldCount = fields.Count;
        var list = new StackPanel();
        if (fields.Count == 0) list.Children.Add(Ui.Wrap("This PDF has no form fields yet.", muted: true, size: 13));
        foreach (var f in fields)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var target = f;
            actions.Children.Add(Ui.IconAction(Ic.Eye, "Show on the page", () => { MainWindow.Instance?.OpenDocument(doc.Session.ToDocument(), f.Page + 1); if (MainWindow.Instance?.CurrentPage is ViewerView v) v.FocusField(target.Name); }, 14));
            actions.Children.Add(Ui.IconAction(Ic.Pencil, "Description and required", () => EditDetails(doc.Session, target), 14));
            actions.Children.Add(Ui.IconAction(Ic.Delete, "Remove this field", () =>
            {
                if (FileActions.Apply(doc.Session, b => PdfOps.RemoveField(b, target.Name), $"Remove field {target.Name}"))
                    MainWindow.Instance?.GoTo("forms", force: true);
            }, 14));
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            row.Children.Add(Ui.Icon(Glyph(f.Kind), 16, "Brush.Accent").Also(i => { i.Margin = new Thickness(0, 0, 10, 0); DockPanel.SetDock(i, Dock.Left); }));
            var texts = new StackPanel();
            texts.Children.Add(Ui.Text(f.Name + (f.Required ? "  *" : ""), size: 13.5, weight: FontWeights.SemiBold));
            string detail = $"{KindName(f.Kind)} · page {f.Page + 1}" + (f.Tooltip.Length > 0 && f.Tooltip != f.Name ? $" · “{f.Tooltip}”" : "") + (f.Value.Length > 0 && f.Value != "Off" ? $" · filled in: {f.Value}" : "") + (f.Signer.Length > 0 ? $" · for {f.Signer}" : "");
            texts.Children.Add(Ui.Text(detail, muted: true, size: 11.5).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
            row.Children.Add(texts);
            list.Children.Add(row);
        }
        root.Children.Add(ToolKit.Card(fields.Count == 1 ? "1 field" : $"{fields.Count} fields", Ic.Rows, null, list));

        var finish = new WrapPanel();
        finish.Children.Add(Ui.LabeledButton("Fill in the form", Ic.TextTool, () => MainWindow.Instance?.OpenDocument(doc.Session.ToDocument())).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        finish.Children.Add(Ui.LabeledButton("Clear every field", Ic.Dismiss, () =>
        {
            var values = doc.Fields.Where(f => f.Kind is not (FieldKind.Signature or FieldKind.Button)).GroupBy(f => f.Name).ToDictionary(g => g.Key, g => g.First().Kind is FieldKind.CheckBox or FieldKind.Radio ? "Off" : "");
            if (values.Count > 0 && FileActions.Apply(doc.Session, b => PdfOps.SetFieldValues(b, values), "Clear the form")) MainWindow.Instance?.GoTo("forms", force: true);
        }).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        finish.Children.Add(Ui.LabeledButton("Flatten (make fields part of the page)", Ic.Stack, () =>
        {
            if (!HawkDialog.Confirm("Flatten the form?", "Fields and comments become part of the pages: what's typed in stays, but nobody can change it anymore. You can undo this until you save.", "Flatten", "Cancel", Ic.Stack)) return;
            if (FileActions.Apply(doc.Session, b => PdfFile.Flatten(b), "Flatten the form")) MainWindow.Instance?.GoTo("forms", force: true);
        }).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        finish.Children.Add(Ui.LabeledButton("Send for signatures", Ic.DocSign, () => MainWindow.Instance?.GoTo("request")).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        root.Children.Add(ToolKit.Card("When it's ready", Ic.CheckCircle, "Save the PDF to share it. Fields work in PaperHawk, Acrobat, browsers and phone PDF apps.", finish));
        Content = root;
    }

    private static string Glyph(FieldKind k) => k switch
    {
        FieldKind.CheckBox => Ic.Checked,
        FieldKind.Radio => Ic.CheckCircle,
        FieldKind.ComboBox or FieldKind.ListBox => Ic.ChevronDown,
        FieldKind.Signature => Ic.Signature,
        _ => Ic.TextBox,
    };

    public static string KindName(FieldKind k) => k switch
    {
        FieldKind.CheckBox => "Check box",
        FieldKind.Radio => "Choice",
        FieldKind.ComboBox => "Dropdown",
        FieldKind.ListBox => "List",
        FieldKind.Signature => "Signature",
        FieldKind.Button => "Button",
        _ => "Text",
    };

    private static void Place(PdfSession s)
    {
        MainWindow.Instance?.OpenDocument(s.ToDocument());
        if (MainWindow.Instance?.CurrentPage is ViewerView v) v.StartFieldPlacement(new FieldPlacement { Title = "Prepare a form", ReturnTo = "forms" });
    }

    /// <summary>Finds and adds fields. Returns how many were added.</summary>
    public static async Task<int> DetectAsync(PdfSession s)
    {
        var bytes = s.Bytes;
        var file = s.File;
        var existing = await Task.Run(() => PdfOps.ReadFields(bytes));
        var found = await Task.Run(() => FormDetect.Detect(bytes, file, existing));
        if (found.Count == 0) return 0;
        return FileActions.Apply(s, b => PdfOps.AddFields(b, found), "Find fields") ? found.Count : 0;
    }

    private static void EditDetails(PdfSession s, FormField f)
    {
        var body = new StackPanel { Width = 400 };
        var tip = new TextBox { Text = f.Tooltip.Length > 0 ? f.Tooltip : PdfOps.Humanize(f.Name) };
        body.Children.Add(HawkDialog.Field("Description", tip, "Shown as a tooltip and read by screen readers."));
        var required = HawkDialog.Check("Required", f.Required);
        body.Children.Add(required);
        if (!HawkDialog.Form($"Field “{f.Name}”", null, body, "Save", Ic.Form)) return;
        if (FileActions.Apply(s, b => PdfOps.SetFieldDetails(b, new Dictionary<string, string> { [f.Name] = tip.Text.Trim() }, new Dictionary<string, bool> { [f.Name] = required.IsChecked == true }), "Change field details"))
            MainWindow.Instance?.GoTo("forms", force: true);
    }
}
