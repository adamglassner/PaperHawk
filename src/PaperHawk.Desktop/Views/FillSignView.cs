using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Fill &amp; Sign: your saved signature and initials, and quick ways to fill in and sign the current document.</summary>
public sealed class FillSignView : UserControl
{
    public FillSignView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Signature, "Fill & Sign", "Fill in forms and sign documents without printing them."));
        root.Children.Add(ToolKit.TargetBar("fillsign", "Fill & Sign"));

        var actions = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -12, 0) };
        void Add(string glyph, string label, string text, ViewerTool tool)
        {
            var sp = new StackPanel();
            sp.Children.Add(Ui.Icon(glyph, 22, "Brush.Accent").Also(i => { i.HorizontalAlignment = HorizontalAlignment.Left; i.Margin = new Thickness(0, 0, 0, 10); }));
            sp.Children.Add(Ui.Text(label, size: 14.5, weight: FontWeights.SemiBold));
            sp.Children.Add(Ui.Wrap(text, muted: true, size: 12.5, lineHeight: 18).Also(t => t.Margin = new Thickness(0, 4, 0, 0)));
            var b = new Button { Style = Ui.S("CardButton"), Content = new Border { Style = Ui.S("Card"), Padding = new Thickness(16, 14, 16, 14), Child = sp, MinHeight = 120 }, Margin = new Thickness(0, 0, 12, 12) };
            b.Click += (_, _) => Start(tool);
            System.Windows.Automation.AutomationProperties.SetName(b, label);
            actions.Children.Add(b);
        }
        Add(Ic.Signature, "Sign", "Add your signature where you click.", ViewerTool.Signature);
        Add(Ic.Person, "Initials", "Add your initials.", ViewerTool.Initials);
        Add(Ic.TextTool, "Add text", "Type into blanks and boxes on the page.", ViewerTool.Text);
        Add(Ic.Calendar, "Date", "Today's date, one click.", ViewerTool.Date);
        Add(Ic.Check, "Check mark", "Tick boxes on paper-style forms.", ViewerTool.Check);
        Add(Ic.Dismiss, "X mark", "Cross out or mark a box.", ViewerTool.Cross);
        root.Children.Add(ToolKit.Card("Fill in and sign", Ic.Pen, "Pick one, then click on the page. Everything you add can be undone until you save.", actions));

        var saved = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, -12, 0) };
        saved.Children.Add(SignatureTile(false));
        saved.Children.Add(SignatureTile(true));
        root.Children.Add(ToolKit.Card("Your signature and initials", Ic.DocSign, "Saved on this computer only.", saved));

        var more = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -12, 0) };
        void Go(string glyph, string label, string text, string key)
        {
            var sp = new StackPanel();
            sp.Children.Add(Ui.Icon(glyph, 22, "Brush.Accent").Also(i => { i.HorizontalAlignment = HorizontalAlignment.Left; i.Margin = new Thickness(0, 0, 0, 10); }));
            sp.Children.Add(Ui.Text(label, size: 14.5, weight: FontWeights.SemiBold));
            sp.Children.Add(Ui.Wrap(text, muted: true, size: 12.5, lineHeight: 18).Also(t => t.Margin = new Thickness(0, 4, 0, 0)));
            var b = new Button { Style = Ui.S("CardButton"), Content = new Border { Style = Ui.S("Card"), Padding = new Thickness(16, 14, 16, 14), Child = sp, MinHeight = 120 }, Margin = new Thickness(0, 0, 12, 12) };
            b.Click += (_, _) => MainWindow.Instance?.GoTo(key);
            System.Windows.Automation.AutomationProperties.SetName(b, label);
            more.Children.Add(b);
        }
        Go(Ic.DocSign, "Request e-signatures", "Send a PDF to others to sign and follow who has signed.", "request");
        Go(Ic.Certificate, "Sign with a digital ID", "A certificate signature that shows if the PDF changes later.", "certificates");
        Go(Ic.Form, "Prepare a form", "Add fields people can type into, tick and sign.", "forms");
        root.Children.Add(ToolKit.Card("More ways to sign", Ic.People, "Fields in a PDF's own form can be filled in right on the page in the viewer.", more));
        Content = root;
    }

    private static void Start(ViewerTool tool)
    {
        var s = ToolKit.RequireSession("fillsign", "Fill & Sign");
        if (s == null) return;
        MainWindow.Instance?.OpenDocument(s.ToDocument());
        if (MainWindow.Instance?.CurrentPage is ViewerView v) v.SetTool(tool);
    }

    private static FrameworkElement SignatureTile(bool initials)
    {
        var data = initials ? App.Settings.Initials : App.Settings.Signature;
        var sp = new StackPanel();
        sp.Children.Add(Ui.Text(initials ? "Initials" : "Signature", muted: true, size: 12.5));
        var paper = new Border { Height = 90, CornerRadius = new CornerRadius(10), Background = System.Windows.Media.Brushes.White, Margin = new Thickness(0, 6, 0, 10), BorderThickness = new Thickness(1), Padding = new Thickness(14, 6, 14, 6) };
        paper.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        paper.Child = data != null
            ? SignatureDialog.Preview(data, 60).Also(p => { p.HorizontalAlignment = HorizontalAlignment.Center; p.VerticalAlignment = VerticalAlignment.Center; })
            : Ui.Text("Not created yet", size: 13).Also(t => { t.Foreground = System.Windows.Media.Brushes.Gray; t.HorizontalAlignment = HorizontalAlignment.Center; t.VerticalAlignment = VerticalAlignment.Center; });
        sp.Children.Add(paper);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Ui.LabeledButton(data == null ? "Create" : "Change", Ic.Pencil, () =>
        {
            if (SignatureDialog.Ask(initials, data) != null) MainWindow.Instance?.GoTo("fillsign", force: true);
        }, data == null ? "PrimaryButton" : "GhostButton").Also(b => b.Margin = new Thickness(0, 0, 8, 0)));
        if (data != null)
            row.Children.Add(Ui.LabeledButton("Delete", Ic.Delete, () =>
            {
                if (initials) App.Settings.Initials = null; else App.Settings.Signature = null;
                App.Settings.Save();
                MainWindow.Instance?.GoTo("fillsign", force: true);
            }));
        sp.Children.Add(row);
        return Ui.Card(sp).Also(c => c.Margin = new Thickness(0, 0, 12, 0));
    }
}
