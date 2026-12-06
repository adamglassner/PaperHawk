using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Settings: appearance, reading, comments, Fill &amp; Sign, the default PDF app and about.</summary>
public sealed class SettingsView : UserControl
{
    public SettingsView()
    {
        var s = App.Settings;
        var root = new StackPanel { MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left };
        root.Children.Add(ToolKit.Header(Ic.Settings, "Settings", "Saved for you on this computer."));

        var theme = HawkDialog.Choices(["Match Windows", "Light", "Dark"], s.Theme switch { AppTheme.Light => 1, AppTheme.Dark => 2, _ => 0 });
        theme.Changed += () => App.SetThemePreference(theme.SelectedIndex switch { 1 => AppTheme.Light, 2 => AppTheme.Dark, _ => AppTheme.System });
        root.Children.Add(ToolKit.Card("Appearance", Ic.Color, null, HawkDialog.Field("Theme", theme, "PDF pages always stay white, like paper.")));

        var reading = new StackPanel();
        var zoom = HawkDialog.Choices(["Fit width", "Fit page", "100%"], s.DefaultZoom switch { "FitPage" => 1, "100" => 2, _ => 0 });
        zoom.Changed += () => { s.DefaultZoom = zoom.SelectedIndex switch { 1 => "FitPage", 2 => "100", _ => "FitWidth" }; s.Save(); };
        reading.Children.Add(HawkDialog.Field("Open documents at", zoom));
        var layout = HawkDialog.Choices(["One page", "Two pages side by side"], s.DefaultLayout == "TwoPage" ? 1 : 0);
        layout.Changed += () => { s.DefaultLayout = layout.SelectedIndex == 1 ? "TwoPage" : "Single"; s.Save(); };
        reading.Children.Add(HawkDialog.Field("Page layout", layout));
        var reopen = HawkDialog.Check("Reopen documents on the page I left off", s.ReopenAtLastPage);
        reopen.Click += (_, _) => { s.ReopenAtLastPage = reopen.IsChecked == true; s.Save(); };
        reading.Children.Add(reopen);
        var thumbs = HawkDialog.Check("Show page thumbnails when a document opens", s.ShowThumbnails);
        thumbs.Click += (_, _) => { s.ShowThumbnails = thumbs.IsChecked == true; s.Save(); };
        reading.Children.Add(thumbs);
        reading.Children.Add(Ui.LabeledButton("Clear the list of recent files", Ic.History, () => { s.RecentFiles.Clear(); s.Save(); Toaster.Show("Recent files cleared."); MainWindow.Instance?.GoTo("settings", force: true); })
            .Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 6, 0, 0); }));
        root.Children.Add(ToolKit.Card("Reading", Ic.Eye, null, reading));

        var name = new TextBox { Text = s.AuthorName, Width = 320, HorizontalAlignment = HorizontalAlignment.Left };
        name.LostFocus += (_, _) => { if (name.Text.Trim().Length > 0) { s.AuthorName = name.Text.Trim(); s.Save(); } };
        root.Children.Add(ToolKit.Card("Comments", Ic.Comment, null, HawkDialog.Field("Your name", name, "Shown on comments, highlights and drawings you add.")));

        var sign = new StackPanel();
        double[] sizes = [8, 9, 10, 11, 12, 14, 16, 20];
        var textSize = HawkDialog.Choices(sizes.Select(x => $"{x:0} pt"), Math.Max(0, Array.IndexOf(sizes, s.FillTextSize)));
        textSize.Changed += () => { s.FillTextSize = sizes[textSize.SelectedIndex]; s.Save(); };
        sign.Children.Add(HawkDialog.Field("Text size for Fill & Sign", textSize));
        sign.Children.Add(Ui.LabeledButton("Manage your signature and initials", Ic.Signature, () => MainWindow.Instance?.GoTo("fillsign")).Also(b => b.HorizontalAlignment = HorizontalAlignment.Left));
        root.Children.Add(ToolKit.Card("Fill & Sign", Ic.Signature, null, sign));

        var def = new StackPanel();
        def.Children.Add(Ui.Wrap("The installer adds PaperHawk to the \"Open with\" list for PDF files. Windows lets only you choose the default app, in Windows Settings: search for .pdf and pick PaperHawk.", size: 13, lineHeight: 19).Also(t => t.Margin = new Thickness(0, 0, 0, 12)));
        def.Children.Add(Ui.LabeledButton("Open Windows default apps", Ic.Settings, () =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
            catch (Exception ex) { HawkDialog.Error("Couldn't open Windows Settings", ex.Message); }
        }).Also(b => b.HorizontalAlignment = HorizontalAlignment.Left));
        root.Children.Add(ToolKit.Card("Default PDF app", Ic.Pdf, null, def));

        var about = new StackPanel();
        about.Children.Add(Ui.Text($"PaperHawk {App.VersionText}", size: 14, weight: FontWeights.SemiBold));
        about.Children.Add(Ui.Wrap("© 2026 Bytehawk Studio. MIT License.", muted: true, size: 13).Also(t => t.Margin = new Thickness(0, 2, 0, 10)));
        about.Children.Add(Ui.Wrap("Built with pdfium (BSD/Apache 2.0, via Docnet.Core, MIT) to show pages and read text, PDFsharp (MIT) to change and write PDFs, Fluent UI System Icons (MIT), and the text recognition and voices built into Windows.", muted: true, size: 12.5, lineHeight: 18));
        root.Children.Add(ToolKit.Card("About", Ic.Info, null, about));
        Content = root;
    }
}
