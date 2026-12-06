using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PaperHawk.Models;
using PaperHawk.Views;

namespace PaperHawk.Services;

/// <summary>
/// <c>PaperHawk.exe --screenshots &lt;folder&gt;</c>: captures every page in light and dark mode as PNGs, then exits.
/// Used by CI to publish screenshots.
/// </summary>
public static class Screenshots
{
    public static string? OutputFolder { get; set; }
    public static bool IsRunning => OutputFolder != null;

    private const double Width = 1440, Height = 920, Scale = 1.25;
    private static int _failures;

    public static async Task<int> RunAsync(MainWindow window)
    {
        Directory.CreateDirectory(OutputFolder!);
        window.WindowState = WindowState.Normal;
        window.Left = 0; window.Top = 0;
        window.Width = Width; window.Height = Height;
        await SelfTest.Idle();

        int n = 1;
        foreach (var mode in new[] { AppTheme.Light, AppTheme.Dark })
        {
            App.ApplyTheme(mode);
            foreach (var module in ModuleCatalog.All)
            {
                window.GoTo(module.Key, force: true);
                await Capture(window, $"{n++:00}-{module.Key}-{mode.ToLowerInvariant()}");
            }
            string m = mode.ToLowerInvariant();
            window.OpenComment(SampleDocs.AnnualReport.Pages[2].Annotations[0]);
            await Capture(window, $"{n++:00}-viewer-report-comments-{m}");
            window.OpenDocument(SampleDocs.Lease, 4);
            await Capture(window, $"{n++:00}-viewer-lease-sign-{m}");
            window.OpenDocument(SampleDocs.VolunteerForm, 1, RightPanel.Properties);
            await Capture(window, $"{n++:00}-viewer-form-properties-{m}");
            window.OpenDocument(SampleDocs.QuickStart, 1);
            if (window.CurrentPage is ViewerView v)
            {
                await SelfTest.Idle();
                v.ShowLeftPanel(LeftPanel.Bookmarks);
                v.SetLayout(PageLayout.TwoPage);
            }
            await Capture(window, $"{n++:00}-viewer-guide-two-page-{m}");
            window.OpenDocument(SampleDocs.Receipt);
            await Capture(window, $"{n++:00}-viewer-scan-{m}");

            // A real PDF (a PDF copy of a sample) with a highlight, in the viewer and on the tool pages.
            try
            {
                var session = PdfSession.FromBytes(Printing.SampleToPdf(SampleDocs.QuickStart), "Guardrail EHS Quick Start");
                session.Apply(b => PdfOps.AddAnnotations(b, [new NewAnnotation { Page = 0, Kind = MarkupKind.Highlight, Rects = [new Rect(120, 380, 560, 40)], Author = "Bytehawk Studio", Text = "Start here" },
                    new NewAnnotation { Page = 0, Kind = MarkupKind.Note, Rects = [new Rect(720, 200, 26, 26)], Author = "Bytehawk Studio", Text = "Updated screenshot coming" }]), "Comments");
                window.AddSession(session, show: true);
                if (window.CurrentPage is ViewerView real)
                {
                    real.ShowRightPanel(RightPanel.Comments);
                    await real.WaitForPagesAsync();
                }
                await Capture(window, $"{n++:00}-viewer-real-pdf-{m}");
                foreach (var key in new[] { "organize", "edit", "fillsign", "protect", "export", "scan" })
                {
                    window.SetCurrentDocument(session.ToDocument());
                    window.GoTo(key, force: true);
                    await Task.Delay(400);
                    await Capture(window, $"{n++:00}-{key}-real-pdf-{m}");
                }
                window.SetCurrentDocument(SampleDocs.All[0]);
                window.Sessions.Remove(session);
                session.Dispose();
            }
            catch (Exception ex)
            {
                _failures++;
                File.WriteAllText(Path.Combine(OutputFolder!, $"real-pdf-{m}.error.txt"), ex.ToString());
            }
        }
        return _failures;
    }

    private static async Task Capture(Window window, string name)
    {
        try
        {
            await SelfTest.Idle();
            await Task.Delay(150);
            await SelfTest.Idle();
            var root = (FrameworkElement)window.Content;
            var bmp = new RenderTargetBitmap((int)(root.ActualWidth * Scale), (int)(root.ActualHeight * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            bmp.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using var file = File.Create(Path.Combine(OutputFolder!, name + ".png"));
            png.Save(file);
        }
        catch (Exception ex)
        {
            _failures++;
            File.WriteAllText(Path.Combine(OutputFolder!, name + ".error.txt"), ex.ToString());
        }
    }
}
