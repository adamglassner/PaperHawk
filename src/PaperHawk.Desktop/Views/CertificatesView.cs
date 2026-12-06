using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Certificates: your digital IDs (create, import, export, remove), signing the open PDF with one, and the
/// signatures in it (who signed, whether they're valid, identities you trust).</summary>
public sealed class CertificatesView : UserControl
{
    /// <summary>Self-test: the digital ID to use instead of asking.</summary>
    public static X509Certificate2? TestCertificate { get; set; }

    public CertificatesView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Certificate, "Certificates", "Sign PDFs with a digital ID, and check who signed a PDF and whether it changed since."));
        root.Children.Add(ToolKit.TargetBar("certificates", "Certificates"));
        var doc = ToolKit.Target;

        // Sign
        var sign = new StackPanel();
        if (doc != null)
        {
            var buttons = new WrapPanel();
            buttons.Children.Add(Ui.LabeledButton("Sign with a digital ID", Ic.Certificate, () =>
            {
                MainWindow.Instance?.OpenDocument(doc.Session.ToDocument());
                if (MainWindow.Instance?.CurrentPage is ViewerView v) v.StartCertificateSigning();
            }, "PrimaryButton").Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
            buttons.Children.Add(Ui.LabeledButton("Signature details", Ic.Verified, () => MainWindow.Instance?.OpenDocument(doc.Session.ToDocument(), null, RightPanel.Signatures)).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
            sign.Children.Add(buttons);
            var checks = PdfSigning.Verify(doc.Session.Bytes, App.Settings.TrustedCertificates);
            sign.Children.Add(Ui.Wrap(checks.Count == 0 ? "This PDF isn't signed with a certificate yet." : string.Join("\n", checks.Select(c => $"{c.Signer}: {c.Summary}")), muted: true, size: 13, lineHeight: 19));
        }
        else sign.Children.Add(Ui.Wrap("Open a PDF to sign it.", muted: true, size: 13));
        root.Children.Add(ToolKit.Card("Sign", Ic.Certificate, "Your signature goes where you drag on the page (or in a signature field). Each signature is added after the ones before it, so earlier signatures stay valid.", sign));

        // Digital IDs
        var ids = new StackPanel();
        var list = DigitalIds.List();
        if (list.Count == 0) ids.Children.Add(Ui.Wrap("You don't have a digital ID on this PC yet. Make one (a self-signed ID, good for most uses), or import one from your company or a certificate authority.", muted: true, size: 13).Also(t => t.Margin = new Thickness(0, 0, 0, 10)));
        foreach (var c in list)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            bool isDefault = string.Equals(App.Settings.DigitalId, c.Thumbprint, StringComparison.OrdinalIgnoreCase);
            var target = c;
            if (!isDefault) actions.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Use by default" }.Also(b => b.Click += (_, _) => { App.Settings.DigitalId = target.Thumbprint; App.Settings.Save(); MainWindow.Instance?.GoTo("certificates", force: true); }));
            actions.Children.Add(Ui.IconAction(Ic.Info, "Details", () => ShowCertificate(target), 14));
            actions.Children.Add(Ui.IconAction(Ic.Share, "Save the public certificate (.cer) to share", () =>
            {
                var path = FileActions.PickSavePath(PdfSigning.DisplayName(target) + ".cer", "Certificates (*.cer)|*.cer", "Save certificate");
                if (path == null) return;
                try { DigitalIds.ExportPublic(target, path); Toaster.Show("Saved. Others can use it to trust your signatures."); }
                catch (Exception ex) { HawkDialog.Error("Couldn't save the certificate", ex.Message); }
            }, 14));
            actions.Children.Add(Ui.IconAction(Ic.Delete, "Remove from this PC", () =>
            {
                if (!HawkDialog.Confirm("Remove this digital ID?", $"{PdfSigning.DisplayName(target)} is removed from your Windows certificate store. Signatures you've already made stay valid, but you can't sign with it again unless you import it.", "Remove", "Cancel", Ic.Delete, danger: true)) return;
                try { DigitalIds.Remove(target); } catch (Exception ex) { HawkDialog.Error("Couldn't remove it", ex.Message); }
                MainWindow.Instance?.GoTo("certificates", force: true);
            }, 14));
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            row.Children.Add(Ui.Icon(Ic.Certificate, 20, isDefault ? "Brush.Accent" : "Brush.TextMuted", true).Also(i => { i.Margin = new Thickness(0, 0, 12, 0); DockPanel.SetDock(i, Dock.Left); }));
            var t = new StackPanel();
            t.Children.Add(Ui.Text(PdfSigning.DisplayName(c) + (isDefault ? "  (default)" : ""), size: 13.5, weight: FontWeights.SemiBold));
            t.Children.Add(Ui.Text(DigitalIds.Describe(c), muted: true, size: 11.5).Also(x => x.TextTrimming = TextTrimming.CharacterEllipsis));
            row.Children.Add(t);
            ids.Children.Add(row);
        }
        var idButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        idButtons.Children.Add(Ui.LabeledButton("Make a digital ID…", Ic.Add, () => { if (CreateId() != null) MainWindow.Instance?.GoTo("certificates", force: true); }, list.Count == 0 ? "PrimaryButton" : "GhostButton").Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        idButtons.Children.Add(Ui.LabeledButton("Import from a file…", Ic.Upload, () => { if (ImportId() != null) MainWindow.Instance?.GoTo("certificates", force: true); }).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        ids.Children.Add(idButtons);
        root.Children.Add(ToolKit.Card("Your digital IDs", Ic.Person, "Kept in your Windows certificate store, so smart cards and IDs from your company show up here too.", ids));

        // Trusted identities
        var trusted = new StackPanel();
        if (App.Settings.TrustedCertificates.Count == 0)
            trusted.Children.Add(Ui.Wrap("Signatures from certificates Windows trusts (from certificate authorities) show as verified. To trust someone's self-signed ID, open a PDF they signed and choose Trust this identity in the Signatures panel, or import their .cer file.", muted: true, size: 13, lineHeight: 19));
        foreach (var thumb in App.Settings.TrustedCertificates.ToList())
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var th = thumb;
            row.Children.Add(Ui.IconAction(Ic.Dismiss, "Stop trusting", () => { App.Settings.TrustedCertificates.Remove(th); App.Settings.Save(); MainWindow.Instance?.GoTo("certificates", force: true); }, 13).Also(b => DockPanel.SetDock(b, Dock.Right)));
            row.Children.Add(Ui.Text("Fingerprint " + thumb, size: 12.5).Also(x => x.VerticalAlignment = VerticalAlignment.Center));
            trusted.Children.Add(row);
        }
        trusted.Children.Add(Ui.LabeledButton("Trust a certificate file (.cer)…", Ic.Verified, () =>
        {
            var file = FileActions.PickFiles("Certificates (*.cer;*.crt)|*.cer;*.crt", false, "Choose a certificate").FirstOrDefault();
            if (file == null) return;
            try
            {
                var cert = new X509Certificate2(file);
                if (!App.Settings.TrustedCertificates.Contains(cert.Thumbprint, StringComparer.OrdinalIgnoreCase)) App.Settings.TrustedCertificates.Add(cert.Thumbprint);
                App.Settings.Save();
                Toaster.Show($"Signatures from {PdfSigning.DisplayName(cert)} now show as verified.");
                MainWindow.Instance?.GoTo("certificates", force: true);
            }
            catch (Exception ex) { HawkDialog.Error("Couldn't read that certificate", ex.Message); }
        }).Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 8, 0, 0); }));
        root.Children.Add(ToolKit.Card("Identities you trust", Ic.Verified, null, trusted));
        Content = root;
    }

    /// <summary>Asks which digital ID to sign with (making or importing one if needed), and the reason and place.</summary>
    public static (X509Certificate2 Cert, string Reason, string Location)? PickId()
    {
        if (TestCertificate != null) return (TestCertificate, "Self-test", "CI");
        var ids = DigitalIds.List();
        if (ids.Count == 0)
        {
            int choice = HawkDialog.Choose("You need a digital ID", "A digital ID is a certificate that proves a signature is yours. Make one now (self-signed), or import one from a .pfx file.", ["Cancel", "Import from a file…", "Make one"], 2, 0, Ic.Certificate);
            var made = choice == 2 ? CreateId() : choice == 1 ? ImportId() : null;
            if (made == null) return null;
            ids = [made];
        }
        var body = new StackPanel { Width = 420 };
        int selected = Math.Max(0, ids.FindIndex(c => string.Equals(c.Thumbprint, App.Settings.DigitalId, StringComparison.OrdinalIgnoreCase)));
        var picker = HawkDialog.Choices(ids.Select(PdfSigning.DisplayName), selected);
        picker.Orientation = Orientation.Vertical;
        body.Children.Add(HawkDialog.Field("Sign as", picker, ids.Count > 1 ? null : DigitalIds.Describe(ids[0])));
        var reason = new TextBox { Text = App.Settings.SignReason };
        body.Children.Add(HawkDialog.Field("Reason (optional)", reason));
        var location = new TextBox { Text = App.Settings.SignLocation };
        body.Children.Add(HawkDialog.Field("Location (optional)", location));
        if (!HawkDialog.Form("Sign with a digital ID", null, body, "Continue", Ic.Certificate)) return null;
        var cert = ids[picker.SelectedIndex];
        App.Settings.DigitalId = cert.Thumbprint;
        App.Settings.SignReason = reason.Text.Trim();
        App.Settings.SignLocation = location.Text.Trim();
        App.Settings.Save();
        return (cert, reason.Text.Trim(), location.Text.Trim());
    }

    public static X509Certificate2? CreateId()
    {
        var body = new StackPanel { Width = 420 };
        var name = new TextBox { Text = App.Settings.AuthorName };
        var email = new TextBox { Text = App.Settings.Email };
        var org = new TextBox();
        body.Children.Add(HawkDialog.Field("Your name", name));
        body.Children.Add(HawkDialog.Field("Email", email));
        body.Children.Add(HawkDialog.Field("Organization (optional)", org));
        if (!HawkDialog.Form("Make a digital ID", "A self-signed ID, valid for 5 years and kept in your Windows certificate store. Others see your signatures as valid; to see them as verified, they trust your certificate (send them its .cer file).", body, "Make it", Ic.Certificate, () => name.Text.Trim().Length > 0)) return null;
        try
        {
            var cert = DigitalIds.Create(name.Text, email.Text, org.Text);
            App.Settings.DigitalId = cert.Thumbprint;
            if (email.Text.Trim().Length > 0) App.Settings.Email = email.Text.Trim();
            App.Settings.Save();
            Toaster.Show("Digital ID made.");
            return cert;
        }
        catch (Exception ex) { HawkDialog.Error("Couldn't make the digital ID", ex.Message); return null; }
    }

    public static X509Certificate2? ImportId()
    {
        var file = FileActions.PickFiles("Digital IDs (*.pfx;*.p12)|*.pfx;*.p12", false, "Choose a digital ID").FirstOrDefault();
        if (file == null) return null;
        string? error = null;
        while (true)
        {
            var pw = HawkDialog.Password("Digital ID password", $"Enter the password for {System.IO.Path.GetFileName(file)}.", error, "Import");
            if (pw == null) return null;
            try
            {
                var cert = DigitalIds.Import(file, pw);
                App.Settings.DigitalId = cert.Thumbprint;
                App.Settings.Save();
                Toaster.Show($"Imported {PdfSigning.DisplayName(cert)}.");
                return cert;
            }
            catch (Exception ex) { error = ex.Message; }
        }
    }

    public static void ShowCertificate(X509Certificate2 c)
    {
        string text = $"Issued to: {c.Subject}\nIssued by: {c.Issuer}\nValid: {c.NotBefore:MMM d, yyyy} to {c.NotAfter:MMM d, yyyy}\nFingerprint (SHA-1): {c.Thumbprint}\nSerial number: {c.SerialNumber}"
            + (c.Subject == c.Issuer ? "\n\nThis is a self-signed certificate: it isn't vouched for by a certificate authority." : "");
        HawkDialog.Info(PdfSigning.DisplayName(c), text, Ic.Certificate);
    }
}
