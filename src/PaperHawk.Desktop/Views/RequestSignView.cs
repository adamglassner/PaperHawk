using System.IO;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Request e-signatures: who signs, in order; their fields on the pages; a message; then PaperHawk emails the
/// PDF to the first signer with your email app and follows along as signed copies come back.</summary>
public sealed class RequestSignView : UserControl
{
    /// <summary>The request being written (kept while you place fields in the viewer).</summary>
    public sealed class DraftRequest
    {
        public List<(string Name, string Email)> Signers { get; } = [("", "")];
        public string Message { get; set; } = "";
    }

    public static DraftRequest Draft { get; private set; } = new();

    public RequestSignView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.DocSign, "Request e-signatures", "Send a PDF to others to sign, one after another, and see who has signed."));
        root.Children.Add(ToolKit.TargetBar("request", "Request e-signatures"));
        var doc = ToolKit.Target;
        if (doc != null) root.Children.Add(NewRequest(doc));
        root.Children.Add(Requests());
        root.Children.Add(ToolKit.Card("How it works", Ic.Info, null, Ui.Wrap(
            "1. Add the people who sign, in the order they sign, and place a signature field (and any dates or text) for each.\n" +
            "2. PaperHawk opens a new email in your email app with the PDF attached, addressed to the first signer.\n" +
            "3. They sign in PaperHawk (or another PDF app that signs signature fields) and email it back.\n" +
            "4. Open the signed copy here: PaperHawk records who signed and sends it on to the next person.",
            muted: true, size: 13, lineHeight: 20)));
        Content = root;
    }

    private static FrameworkElement NewRequest(PdfDocument doc)
    {
        var body = new StackPanel { MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        var me = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        me.ColumnDefinitions.Add(new ColumnDefinition());
        me.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        me.ColumnDefinitions.Add(new ColumnDefinition());
        var myName = new TextBox { Text = App.Settings.AuthorName };
        var myEmail = new TextBox { Text = App.Settings.Email };
        me.Children.Add(HawkDialog.Field("Your name", myName).At(0));
        me.Children.Add(HawkDialog.Field("Your email (signed copies come back here)", myEmail).At(2));
        body.Children.Add(me);

        body.Children.Add(Ui.Text("Signers, in order", muted: true, size: 12).Also(t => t.Margin = new Thickness(0, 4, 0, 6)));
        var rows = new StackPanel();
        void Rebuild()
        {
            rows.Children.Clear();
            for (int i = 0; i < Draft.Signers.Count; i++)
            {
                int index = i;
                var g = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.Children.Add(Ui.Text($"{i + 1}.", muted: true, size: 13).Also(t => t.VerticalAlignment = VerticalAlignment.Center).At(0));
                var name = new TextBox { Text = Draft.Signers[i].Name, ToolTip = "Name" };
                var email = new TextBox { Text = Draft.Signers[i].Email, ToolTip = "Email" };
                name.TextChanged += (_, _) => Draft.Signers[index] = (name.Text, Draft.Signers[index].Email);
                email.TextChanged += (_, _) => Draft.Signers[index] = (Draft.Signers[index].Name, email.Text);
                g.Children.Add(Placeholder(name, "Name").At(1));
                g.Children.Add(Placeholder(email, "Email").At(3));
                if (Draft.Signers.Count > 1)
                    g.Children.Add(Ui.IconAction(Ic.Dismiss, "Remove", () => { Draft.Signers.RemoveAt(index); Rebuild(); }, 13).Also(b => b.Margin = new Thickness(6, 0, 0, 0)).At(4));
                rows.Children.Add(g);
            }
        }
        Rebuild();
        body.Children.Add(rows);
        body.Children.Add(Ui.LabeledButton("Add a signer", Ic.Add, () => { Draft.Signers.Add(("", "")); Rebuild(); }).Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(28, 0, 0, 14); }));
        var message = new TextBox { Text = Draft.Message, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        message.TextChanged += (_, _) => Draft.Message = message.Text;
        body.Children.Add(HawkDialog.Field("Message (optional)", message));

        int sigFields = doc.Fields.Count(f => f.Kind == FieldKind.Signature);
        var fieldsNote = Ui.Wrap(sigFields == 0 ? "No signature fields yet: place one for each signer." : $"{sigFields} signature field{(sigFields == 1 ? "" : "s")} on the pages.", muted: true, size: 12.5);
        var error = Ui.Text("", size: 12.5, brushKey: "Brush.Danger");
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(Ui.LabeledButton("Place fields…", Ic.Form, () =>
        {
            error.Text = Validate();
            if (error.Text.Length > 0) return;
            MainWindow.Instance?.OpenDocument(doc.Session.ToDocument());
            if (MainWindow.Instance?.CurrentPage is ViewerView v)
                v.StartFieldPlacement(new FieldPlacement { Title = "Request e-signatures", ReturnTo = "request", Signers = Draft.Signers.Select(s => (s.Name.Trim(), s.Email.Trim())).ToList() });
        }).Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        Button? send = null;
        send = Ui.LabeledButton("Send", Ic.Mail, () =>
        {
            error.Text = Validate();
            if (error.Text.Length > 0) return;
            App.Settings.AuthorName = myName.Text.Trim().Length > 0 ? myName.Text.Trim() : App.Settings.AuthorName;
            App.Settings.Email = myEmail.Text.Trim();
            App.Settings.Save();
            _ = ToolKit.Busy(send!, "Opening your email…", async () =>
            {
                var request = await CreateAndSendAsync(doc.Session, doc.Title, Draft.Signers.Select(s => (s.Name.Trim(), s.Email.Trim())).ToList(), Draft.Message.Trim());
                if (request == null) return;
                Draft = new DraftRequest();
                Toaster.Show($"Email ready for {request.Signers[0].Name}. Send it from your email app.");
                MainWindow.Instance?.GoTo("request", force: true);
            }, "Couldn't send the request");
        }, "PrimaryButton");
        buttons.Children.Add(send.Also(b => b.Margin = new Thickness(0, 0, 8, 8)));
        body.Children.Add(fieldsNote);
        body.Children.Add(buttons);
        body.Children.Add(error);
        return ToolKit.Card("New request", Ic.DocSign, null, body);
    }

    private static FrameworkElement Placeholder(TextBox box, string hint)
    {
        var grid = new Grid();
        var label = Ui.Text(hint, muted: true, size: 13).Also(t => { t.Margin = new Thickness(10, 0, 0, 0); t.VerticalAlignment = VerticalAlignment.Center; t.IsHitTestVisible = false; });
        label.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        box.TextChanged += (_, _) => label.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        grid.Children.Add(box);
        grid.Children.Add(label);
        return grid;
    }

    private static string Validate()
    {
        var signers = Draft.Signers.Where(s => s.Name.Trim().Length > 0 || s.Email.Trim().Length > 0).ToList();
        if (signers.Count == 0) return "Add at least one signer.";
        foreach (var s in signers)
        {
            if (s.Name.Trim().Length == 0) return $"Enter a name for {s.Email}.";
            if (!s.Email.Contains('@') || !s.Email.Contains('.')) return $"Enter an email address for {s.Name}.";
        }
        Draft.Signers.RemoveAll(s => s.Name.Trim().Length == 0 && s.Email.Trim().Length == 0);
        return "";
    }

    /// <summary>Makes the request: adds a signature field for any signer without one, records the request in the PDF and
    /// in PaperHawk, and opens an email to the first signer. Returns null when cancelled.</summary>
    public static async Task<SignRequest?> CreateAndSendAsync(PdfSession session, string title, List<(string Name, string Email)> signers, string message)
    {
        var fields = PdfOps.ReadFields(session.Bytes);
        var missing = signers.Where(s => !fields.Any(f => f.Kind == FieldKind.Signature && (string.Equals(f.SignerEmail, s.Email, StringComparison.OrdinalIgnoreCase) || f.Signer == s.Name))).ToList();
        var extra = new List<NewField>();
        if (missing.Count > 0)
        {
            if (!SelfTest.IsRunning && !HawkDialog.Confirm("Add signature fields?", $"{string.Join(", ", missing.Select(m => m.Name))} {(missing.Count == 1 ? "has" : "have")} no signature field yet. PaperHawk can add one at the bottom of the last page for each, or you can place them yourself first.", "Add them", "Cancel", Ic.Signature)) return null;
            int last = session.File.PageCount - 1;
            var size = session.File.PageSizes[last];
            double u = PdfFile.UnitsPerPoint;
            for (int i = 0; i < missing.Count; i++)
            {
                var area = new Rect(72 * u + (i % 2) * 250 * u, size.Height - (150 + (i / 2) * 70) * u, 220 * u, 48 * u);
                extra.Add(new NewField { Kind = FieldKind.Signature, Name = $"Signature ({missing[i].Name.Split(' ')[0]})", Page = last, Area = area, Signer = missing[i].Name, SignerEmail = missing[i].Email, Tooltip = $"Signature of {missing[i].Name}" });
            }
        }
        var request = new SignRequest
        {
            Title = title,
            FileName = session.FileName,
            Message = message,
            FromName = App.Settings.AuthorName,
            FromEmail = App.Settings.Email,
            Signers = signers.Select(s => new RequestSigner { Name = s.Name, Email = s.Email }).ToList(),
        };
        byte[]? prepared = null;
        if (!FileActions.Apply(session, b => prepared = SignRequests.Prepare(b, request, extra), "Prepare for signing")) return null;
        if (SelfTest.IsRunning)
        {
            request.LatestPath = Path.Combine(Path.GetTempPath(), $"PaperHawk request {request.Id}.pdf");
            File.WriteAllBytes(request.LatestPath, prepared!);
        }
        App.Settings.SignRequests.Add(request);
        App.Settings.Save();
        await SignRequests.SendToNextAsync(request);
        return request;
    }

    private static FrameworkElement Requests()
    {
        var list = new StackPanel();
        var all = App.Settings.SignRequests.OrderByDescending(r => r.Created).ToList();
        if (all.Count == 0) list.Children.Add(Ui.Wrap("Requests you send show up here, with who has signed.", muted: true, size: 13));
        foreach (var r in all)
        {
            var card = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            var head = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var target = r;
            if (!r.Completed)
                actions.Children.Add(Ui.LabeledButton(r.Next?.SentAt == null ? $"Send to {r.Next?.Name.Split(' ')[0]}" : "Remind", Ic.Mail, () => _ = SendAsync(target)).Also(b => { b.Margin = new Thickness(0, 0, 6, 0); b.Padding = new Thickness(10, 3, 10, 3); b.MinHeight = 28; }));
            actions.Children.Add(Ui.IconAction(Ic.Files, "Open the latest copy", () => { if (File.Exists(target.LatestPath)) FileActions.OpenPath(target.LatestPath); else HawkDialog.Error("The copy isn't there", $"{target.LatestPath} was moved or deleted."); }, 14));
            actions.Children.Add(Ui.IconAction(Ic.Download, "Open a signed copy that came back…", () => CheckCopy(target), 14));
            actions.Children.Add(Ui.IconAction(Ic.Delete, "Remove from this list", () =>
            {
                if (!HawkDialog.Confirm("Remove this request?", "It's removed from this list. The PDFs aren't deleted.", "Remove", "Cancel", Ic.Delete)) return;
                App.Settings.SignRequests.Remove(target);
                App.Settings.Save();
                MainWindow.Instance?.GoTo("request", force: true);
            }, 14));
            DockPanel.SetDock(actions, Dock.Right);
            head.Children.Add(actions);
            var t = new StackPanel();
            t.Children.Add(Ui.Text(r.Title, size: 14, weight: FontWeights.SemiBold));
            t.Children.Add(Ui.Text($"{r.Status} · sent {When.Ago(r.Created).ToLowerInvariant()}", size: 12, brushKey: r.Completed ? "Brush.Accent" : "Brush.TextMuted"));
            head.Children.Add(t);
            card.Children.Add(head);
            var chips = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var s in r.Signers)
            {
                var chip = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 6) };
                chip.SetResourceReference(Border.BackgroundProperty, s.Signed ? "Brush.AccentSoft" : "Brush.SurfaceAlt");
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Ui.Icon(s.Signed ? Ic.CheckCircle : s.SentAt != null ? Ic.Clock : Ic.Person, 13, s.Signed ? "Brush.Accent" : "Brush.TextMuted", s.Signed).Also(i => i.Margin = new Thickness(0, 0, 6, 0)));
                row.Children.Add(Ui.Text(s.Name + (s.Signed && s.SignedAt is { } at ? $" · signed {When.Ago(at).ToLowerInvariant()}" : s.SentAt != null ? " · waiting" : ""), size: 12));
                chip.Child = row;
                chip.ToolTip = s.Email;
                chips.Children.Add(chip);
            }
            card.Children.Add(chips);
            list.Children.Add(card);
        }
        return ToolKit.Card("Your requests", Ic.History, null, list);
    }

    private static async Task SendAsync(SignRequest r)
    {
        if (!File.Exists(r.LatestPath)) { HawkDialog.Error("The copy isn't there", $"{r.LatestPath} was moved or deleted."); return; }
        try { await SignRequests.SendToNextAsync(r); }
        catch (Exception ex) { HawkDialog.Error("Couldn't open your email", ex.Message); }
        MainWindow.Instance?.GoTo("request", force: true);
    }

    private static void CheckCopy(SignRequest r)
    {
        var file = FileActions.PickFiles(FileActions.PdfFilter, false, "Open the signed copy").FirstOrDefault();
        if (file == null) return;
        try
        {
            var bytes = File.ReadAllBytes(file);
            var (request, changed) = SignRequests.Update(bytes, file);
            if (request == null) { HawkDialog.Info("Not from this request", "That PDF isn't one of your signature requests.", Ic.Info); return; }
            if (!changed) HawkDialog.Info("No new signatures", request.Completed ? "Everyone has signed already." : $"Still waiting for {request.Next?.Name}.", Ic.Clock);
            else Toaster.Show(request.Completed ? "Everyone has signed." : $"Recorded. {request.Next?.Name} is next.");
        }
        catch (Exception ex) { HawkDialog.Error("Couldn't read that PDF", ex.Message); }
        MainWindow.Instance?.GoTo("request", force: true);
    }
}
