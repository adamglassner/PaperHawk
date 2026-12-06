using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Passwords and permissions, redaction and removing hidden information.</summary>
public sealed class ProtectView : UserControl
{
    public ProtectView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Protect, "Protect", "Add a password, black out private details for good and remove hidden information before you share."));
        root.Children.Add(ToolKit.TargetBar("protect", "Protect"));
        var doc = ToolKit.Target;
        var session = doc?.Session;

        // Password
        var pw = new StackPanel { MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
        if (session?.Password != null)
        {
            pw.Children.Add(Ui.Wrap("This PDF is protected with a password. Anyone who opens it needs the password.", size: 13.5).Also(t => t.Margin = new Thickness(0, 0, 0, 12)));
            pw.Children.Add(Ui.LabeledButton("Remove the password", Ic.Lock, () =>
            {
                session.Password = null;
                session.Permissions = new PdfPermissions();
                session.MarkDirty();
                Toaster.Show("Password removed. Save to keep the change.");
                MainWindow.Instance?.GoTo("protect", force: true);
            }).Also(b => b.HorizontalAlignment = HorizontalAlignment.Left));
        }
        else
        {
            var p1 = new PasswordBox();
            var p2 = new PasswordBox();
            pw.Children.Add(HawkDialog.Field("Password to open", p1, "Use at least 6 characters. If it's lost, the PDF can't be opened, so keep it somewhere safe."));
            pw.Children.Add(HawkDialog.Field("Type it again", p2));
            var print = HawkDialog.Check("Allow printing", true);
            var copy = HawkDialog.Check("Allow copying text and pictures", true);
            var edit = HawkDialog.Check("Allow changes (pages, editing)", false);
            var comment = HawkDialog.Check("Allow comments and filling in forms", true);
            var perms = new StackPanel();
            foreach (var c in new[] { print, copy, edit, comment }) perms.Children.Add(c);
            pw.Children.Add(HawkDialog.Field("After opening, people may…", perms));
            var error = Ui.Text("", size: 12.5, brushKey: "Brush.Danger");
            pw.Children.Add(error);
            pw.Children.Add(Ui.LabeledButton("Protect with password", Ic.Lock, () =>
            {
                error.Text = "";
                if (p1.Password.Length < 6) { error.Text = "Use at least 6 characters."; return; }
                if (p1.Password != p2.Password) { error.Text = "The two passwords don't match."; return; }
                var s = ToolKit.RequireSession("protect", "Protect");
                if (s == null) return;
                SetPassword(s, p1.Password, new PdfPermissions(print.IsChecked == true, copy.IsChecked == true, edit.IsChecked == true, comment.IsChecked == true));
                if (s.FilePath == null || HawkDialog.Confirm("Save now?", "The password is added when the PDF is saved.", "Save", "Later", Ic.Save)) FileActions.Save(s);
                MainWindow.Instance?.GoTo("protect", force: true);
            }, "PrimaryButton").Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 6, 0, 0); }));
        }
        root.Children.Add(ToolKit.Card("Password", Ic.Lock, null, pw));

        // Redact
        var redact = new StackPanel();
        redact.Children.Add(Ui.LabeledButton("Mark areas to redact", Ic.Redact, () =>
        {
            var s = ToolKit.RequireSession("protect", "Redact");
            if (s == null) return;
            MainWindow.Instance?.OpenDocument(s.ToDocument());
            if (MainWindow.Instance?.CurrentPage is ViewerView v) v.SetTool(ViewerTool.Redact);
        }, "PrimaryButton").Also(b => b.HorizontalAlignment = HorizontalAlignment.Left));
        var finds = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        finds.Children.Add(Ui.LabeledButton("Find and redact…", Ic.Search, () => FindAndRedact()).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        finds.Children.Add(Ui.LabeledButton("Redact whole pages…", Ic.Pages, () => RedactPages()).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        redact.Children.Add(finds);
        root.Children.Add(ToolKit.Card("Redact", Ic.Redact, "Drag boxes over names, numbers or pictures in the viewer, then apply. Pages with redactions become pictures, so what was under the boxes is gone for good, not just covered.", redact));

        // Hidden information
        var hidden = new StackPanel();
        var info = HawkDialog.Check("Document information (title, author, subject, keywords)", true);
        var comments = HawkDialog.Check("Comments, highlights and drawings", false);
        hidden.Children.Add(info);
        hidden.Children.Add(comments);
        hidden.Children.Add(Ui.LabeledButton("Remove", Ic.Delete, () =>
        {
            if (info.IsChecked != true && comments.IsChecked != true) return;
            var s = ToolKit.RequireSession("protect", "Remove hidden information");
            if (s == null) return;
            bool i = info.IsChecked == true, c = comments.IsChecked == true;
            if (FileActions.Apply(s, b => PdfOps.RemoveHiddenInfo(b, i, c), "Remove hidden information"))
                Toaster.Show("Removed. Save to keep the change.");
        }).Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 6, 0, 0); }));
        root.Children.Add(ToolKit.Card("Remove hidden information", Ic.Eye, "Before sharing, take out details people can't see on the page.", hidden));

        var more = new WrapPanel();
        more.Children.Add(Ui.LabeledButton("Sign with a digital ID", Ic.Certificate, () => MainWindow.Instance?.GoTo("certificates")).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        more.Children.Add(Ui.LabeledButton("Request e-signatures", Ic.DocSign, () => MainWindow.Instance?.GoTo("request")).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        root.Children.Add(ToolKit.Card("Signatures", Ic.Certificate, "A certificate signature proves who signed and shows if anything changes afterwards.", more));
        Content = root;
    }

    /// <summary>Sets the password used when the PDF is saved.</summary>
    public static void SetPassword(PdfSession session, string password, PdfPermissions permissions)
    {
        session.Password = password;
        session.Permissions = permissions;
        session.MarkDirty();
    }

    private static ViewerView? OpenViewer()
    {
        var s = ToolKit.RequireSession("protect", "Redact");
        if (s == null) return null;
        MainWindow.Instance?.OpenDocument(s.ToDocument());
        return MainWindow.Instance?.CurrentPage as ViewerView;
    }

    private static void FindAndRedact() => OpenViewer()?.FindAndRedact();

    private static void RedactPages() => OpenViewer()?.RedactPages();
}
