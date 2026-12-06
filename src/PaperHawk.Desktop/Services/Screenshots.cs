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
            try
            {
                double u = PdfFile.UnitsPerPoint;
                var bytes = DemoPdf.Make();
                using (var probe = PdfFile.Load(bytes))
                    bytes = PdfOps.AddFields(bytes, FormDetect.Detect(bytes, probe, []));
                bytes = PdfOps.AddAnnotations(bytes, [new NewAnnotation { Page = 0, Kind = MarkupKind.Highlight, Rects = [new Rect(96, 252 * u, 520, 18 * u)], Author = "Bytehawk Studio", Text = "Love this idea" },
                    new NewAnnotation { Page = 0, Kind = MarkupKind.Note, Rects = [new Rect(700, 330, 26, 26)], Author = "Bytehawk Studio", Text = "Can we add a compost area?" }]);
                bytes = PdfOps.AddMeasurements(bytes, [new Measurement { Page = 0, Kind = MeasureKind.Distance, Points = [new Point(120, 970), new Point(640, 970)], Label = "5.42 in" }]);
                var session = PdfSession.FromBytes(bytes, DemoPdf.Title);
                window.AddSession(session, show: true);
                if (window.CurrentPage is ViewerView real)
                {
                    real.ShowRightPanel(RightPanel.Comments);
                    await real.WaitForPagesAsync();
                }
                await Capture(window, $"{n++:00}-viewer-comments-{m}");
                window.OpenDocument(session.ToDocument(), 3);
                if (window.CurrentPage is ViewerView form) { await form.WaitForPagesAsync(); form.FillFields(new Dictionary<string, string> { ["Name"] = "Ada Lovelace" }); }
                await Task.Delay(300);
                if (window.CurrentPage is ViewerView form2) { form2.ShowLeftPanel(LeftPanel.None); form2.GoToPage(3); await form2.WaitForPagesAsync(); }
                await Capture(window, $"{n++:00}-viewer-form-{m}");
                if (window.CurrentPage is ViewerView edit)
                {
                    edit.GoToPage(1);
                    edit.SetTool(ViewerTool.EditText);
                    await edit.WaitForPagesAsync();
                }
                await Capture(window, $"{n++:00}-viewer-edit-text-{m}");
                if (window.CurrentPage is ViewerView measure) { measure.StartMeasuring(MeasureKind.Area); await measure.WaitForPagesAsync(); }
                await Capture(window, $"{n++:00}-viewer-measure-{m}");
                if (window.CurrentPage is ViewerView tags) { tags.SetTool(ViewerTool.Select); tags.ShowLeftPanel(LeftPanel.Tags); tags.ShowRightPanel(RightPanel.Signatures); }
                await Capture(window, $"{n++:00}-viewer-panels-{m}");
                foreach (var key in new[] { "organize", "edit", "fillsign", "forms", "request", "certificates", "compare", "accessibility", "translate", "protect", "export", "scan", "files", "home" })
                {
                    window.SetCurrentDocument(session.ToDocument());
                    window.GoTo(key, force: true);
                    await Task.Delay(400);
                    await Capture(window, $"{n++:00}-{key}-pdf-{m}");
                }
                window.Sessions.Remove(session);
                window.SetCurrentDocument(null);
                session.Dispose();
            }
            catch (Exception ex)
            {
                _failures++;
                File.WriteAllText(Path.Combine(OutputFolder!, $"pdf-{m}.error.txt"), ex.ToString());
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
