using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using WinOcr = global::Windows.Media.Ocr;
using WinImaging = global::Windows.Graphics.Imaging;
using WinLang = global::Windows.Globalization;

namespace PaperHawk.Services;

/// <summary>One recognized word and its box in page units.</summary>
public readonly record struct OcrWord(string Text, Rect Box);

/// <summary>
/// Text recognition (OCR) with the engine built into Windows 10/11, so no extra download is needed. The languages
/// available are the ones installed in Windows (Settings, Time &amp; language, Language).
/// </summary>
public static class Ocr
{
    /// <summary>Installed OCR languages as (tag, display name).</summary>
    public static IReadOnlyList<(string Tag, string Name)> Languages()
    {
        try { return WinOcr.OcrEngine.AvailableRecognizerLanguages.Select(l => (l.LanguageTag, l.DisplayName)).ToList(); }
        catch { return []; }
    }

    public static bool IsAvailable => Languages().Count > 0;

    private static WinOcr.OcrEngine? Engine(string? languageTag)
    {
        if (!string.IsNullOrEmpty(languageTag))
        {
            var lang = new WinLang.Language(languageTag);
            if (WinOcr.OcrEngine.IsLanguageSupported(lang)) return WinOcr.OcrEngine.TryCreateFromLanguage(lang);
        }
        return WinOcr.OcrEngine.TryCreateFromUserProfileLanguages()
            ?? WinOcr.OcrEngine.AvailableRecognizerLanguages.Select(WinOcr.OcrEngine.TryCreateFromLanguage).FirstOrDefault(e => e != null);
    }

    /// <summary>Recognizes the words on a page of <paramref name="file"/>.</summary>
    public static async Task<List<OcrWord>> RecognizePageAsync(PdfFile file, int page, string? languageTag = null)
    {
        var engine = Engine(languageTag) ?? throw new InvalidOperationException("Windows has no text recognition languages installed. Add one in Settings, Time & language, Language & region.");
        // Draw at about 200 DPI (OCR likes text 20 to 40 pixels tall), within the engine's size limit.
        var size = file.PageSizes[page];
        double scale = 200.0 / 72;
        double maxSide = Math.Max(size.Width, size.Height) / PdfFile.UnitsPerPoint * scale;
        if (maxSide > WinOcr.OcrEngine.MaxImageDimension) scale *= WinOcr.OcrEngine.MaxImageDimension / maxSide * 0.98;
        var (pixels, w, h) = await Task.Run(() => file.RenderPixels(page, scale));
        var bitmap = WinImaging.SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), WinImaging.BitmapPixelFormat.Bgra8, w, h, WinImaging.BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(bitmap);
        double toUnits = PdfFile.UnitsPerPoint / scale;
        var words = new List<OcrWord>();
        foreach (var line in result.Lines)
            foreach (var word in line.Words)
            {
                var r = word.BoundingRect;
                words.Add(new OcrWord(word.Text, new Rect(r.X * toUnits, r.Y * toUnits, r.Width * toUnits, r.Height * toUnits)));
            }
        return words;
    }

    /// <summary>Turns recognized words into characters so Find, selection and copy work on scans.</summary>
    public static PdfChar[] ToChars(IReadOnlyList<OcrWord> words)
    {
        var chars = new List<PdfChar>();
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (i > 0)
            {
                var prev = words[i - 1].Box;
                bool newLine = w.Box.Top > prev.Bottom - prev.Height * 0.3 || w.Box.Left < prev.Left;
                chars.Add(new PdfChar(newLine ? '\n' : ' ', new Rect(prev.Right, prev.Top, Math.Max(0, newLine ? 0 : w.Box.Left - prev.Right), prev.Height)));
            }
            double cw = w.Box.Width / Math.Max(1, w.Text.Length);
            for (int k = 0; k < w.Text.Length; k++)
                chars.Add(new PdfChar(w.Text[k], new Rect(w.Box.X + cw * k, w.Box.Y, cw, w.Box.Height)));
        }
        return [.. chars];
    }

    /// <summary>Words as invisible text to draw onto the page, which makes a scan searchable in every PDF app.</summary>
    public static IEnumerable<Overlay> ToOverlays(int page, IEnumerable<OcrWord> words)
        => words.Select(w => new Overlay { Page = page, Kind = OverlayKind.InvisibleText, Area = w.Box, Text = w.Text });
}
