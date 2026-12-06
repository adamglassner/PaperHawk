using System.IO;
using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Translate: a translated copy of the PDF with the same layout, using a translation service you pick.</summary>
public sealed class TranslateView : UserControl
{
    public TranslateView()
    {
        var root = new StackPanel();
        root.Children.Add(ToolKit.Header(Ic.Translate, "Translate", "Make a translated copy of a PDF that keeps its layout: each paragraph is replaced by its translation in the same spot."));
        root.Children.Add(ToolKit.TargetBar("translate", "Translate"));
        var doc = ToolKit.Target;
        var s = App.Settings;

        if (doc != null)
        {
            var form = new StackPanel { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left };
            var fromList = new[] { ("", "Detect automatically") }.Concat(Translator.Languages).ToArray();
            var from = new ComboBox { ItemsSource = fromList.Select(l => l.Item2), SelectedIndex = 0, Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
            var to = new ComboBox { ItemsSource = Translator.Languages.Select(l => l.Name), SelectedIndex = Math.Max(0, Array.FindIndex(Translator.Languages, l => l.Tag == s.TranslateTo)), Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
            form.Children.Add(HawkDialog.Field("From", from));
            form.Children.Add(HawkDialog.Field("To", to));
            var pages = HawkDialog.Choices(["All pages", "Pages…"], 0);
            var range = new TextBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
            var pp = new StackPanel();
            pp.Children.Add(pages);
            pp.Children.Add(range);
            pages.Changed += () => range.Visibility = pages.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            form.Children.Add(HawkDialog.Field("Pages", pp, $"{doc.PageCountText}. Scanned pages need their text recognized first (Scan & OCR)."));
            var status = Ui.Text("", muted: true, size: 12.5);
            var error = Ui.Text("", size: 12.5, brushKey: "Brush.Danger");
            Button? go = null;
            go = Ui.LabeledButton("Translate", Ic.Translate, () =>
            {
                error.Text = "";
                ISet<int>? set = null;
                if (pages.SelectedIndex == 1)
                {
                    var list = ToolKit.ParseRange(range.Text, doc.Pages.Length);
                    if (list == null) { error.Text = $"Type pages between 1 and {doc.Pages.Length}, like 1-3, 5."; return; }
                    set = list.ToHashSet();
                }
                var toTag = Translator.Languages[to.SelectedIndex].Tag;
                s.TranslateTo = toTag;
                s.Save();
                _ = ToolKit.Busy(go!, "Translating…", async () =>
                {
                    var session = await TranslateAsync(doc, fromList[from.SelectedIndex].Item1, toTag, set, new Progress<string>(p => status.Text = p));
                    status.Text = "";
                    MainWindow.Instance?.OpenDocument(session.ToDocument());
                    Toaster.Show("Translated copy ready. Save it to keep it.");
                }, "Couldn't translate");
            }, "PrimaryButton");
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(go);
            row.Children.Add(status.Also(t => { t.Margin = new Thickness(12, 0, 0, 0); t.VerticalAlignment = VerticalAlignment.Center; }));
            form.Children.Add(row);
            form.Children.Add(error);
            root.Children.Add(ToolKit.Card("Translate this PDF", Ic.Translate, "The original stays as it is; the translation opens as a new PDF.", form));
        }

        // Service
        var svc = new StackPanel { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left };
        int current = Math.Max(0, Array.FindIndex(Translator.Providers, p => p.Id == s.TranslateProvider));
        var provider = HawkDialog.Choices(Translator.Providers.Select(p => p.Name), current);
        var note = Ui.Wrap(Translator.Providers[current].Note, muted: true, size: 12.5).Also(t => t.Margin = new Thickness(0, 6, 0, 0));
        var pv = new StackPanel();
        pv.Children.Add(provider);
        pv.Children.Add(note);
        svc.Children.Add(HawkDialog.Field("Service", pv));
        var url = new TextBox { Text = s.TranslateUrl };
        var urlField = HawkDialog.Field("Server address", url, "Your own LibreTranslate server, or a public one.");
        var key = new TextBox { Text = s.TranslateKey };
        var keyField = HawkDialog.Field("API key", key, "Kept in PaperHawk's settings on this PC.");
        var region = new TextBox { Text = s.TranslateRegion };
        var regionField = HawkDialog.Field("Region (for example eastus)", region);
        var email = new TextBox { Text = s.Email };
        var emailField = HawkDialog.Field("Your email (optional)", email, "MyMemory allows about 10 times more words a day when you give an email address.");
        svc.Children.Add(urlField);
        svc.Children.Add(keyField);
        svc.Children.Add(regionField);
        svc.Children.Add(emailField);
        void Show()
        {
            string id = Translator.Providers[provider.SelectedIndex].Id;
            note.Text = Translator.Providers[provider.SelectedIndex].Note;
            urlField.Visibility = id == "LibreTranslate" ? Visibility.Visible : Visibility.Collapsed;
            keyField.Visibility = id is "LibreTranslate" or "DeepL" or "Microsoft" ? Visibility.Visible : Visibility.Collapsed;
            regionField.Visibility = id == "Microsoft" ? Visibility.Visible : Visibility.Collapsed;
            emailField.Visibility = id == "MyMemory" ? Visibility.Visible : Visibility.Collapsed;
        }
        provider.Changed += Show;
        Show();
        svc.Children.Add(Ui.LabeledButton("Save", Ic.Save, () =>
        {
            s.TranslateProvider = Translator.Providers[provider.SelectedIndex].Id;
            s.TranslateUrl = url.Text.Trim();
            s.TranslateKey = key.Text.Trim();
            s.TranslateRegion = region.Text.Trim();
            if (email.Text.Trim().Length > 0) s.Email = email.Text.Trim();
            s.Save();
            Toaster.Show("Saved.");
        }).Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 4, 0, 0); }));
        root.Children.Add(ToolKit.Card("Translation service", Ic.Cloud, "The text is sent to the service you choose to be translated; nothing else leaves this PC.", svc));
        Content = root;
    }

    /// <summary>Translates into a new, unsaved PDF and returns it.</summary>
    public static async Task<PdfSession> TranslateAsync(PdfDocument doc, string from, string to, ISet<int>? pages, IProgress<string>? progress)
    {
        var bytes = doc.Session.Bytes;
        var result = await Translator.TranslatePdfAsync(bytes, doc.Pages.Length, pages, from, to, progress);
        string lang = Translator.Languages.FirstOrDefault(l => l.Tag == to).Name ?? to;
        var session = PdfSession.FromBytes(result, $"{Path.GetFileNameWithoutExtension(doc.FileName)} ({lang})");
        MainWindow.Instance?.AddSession(session, show: false);
        return session;
    }
}
