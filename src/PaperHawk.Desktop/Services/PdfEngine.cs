using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Models;
using Docnet.Core.Readers;

namespace PaperHawk.Services;

/// <summary>One character on a page and its box, in page units (DIPs at 100%, 96 per inch, top-left origin, as the
/// page is shown, rotation included).</summary>
public readonly record struct PdfChar(char C, Rect Box);

/// <summary>Thrown when a PDF needs a password to open (or the one given is wrong).</summary>
public sealed class PdfPasswordException(string message) : Exception(message);

/// <summary>
/// Reads a PDF with pdfium (through Docnet.Core): page sizes, page pictures and page text. Pages are drawn on demand
/// at the size asked for. pdfium isn't thread-safe, so every call takes one lock; drawing can still run on a
/// background thread so the window stays responsive.
/// </summary>
public sealed class PdfFile : IDisposable
{
    /// <summary>Page units per PDF point: a page 612 points wide is 816 units wide at 100%.</summary>
    public const double UnitsPerPoint = 96.0 / 72.0;

    private static readonly object Gate = new();

    private readonly byte[] _bytes;
    private readonly Dictionary<double, IDocReader> _readers = [];
    private readonly Dictionary<int, PdfChar[]> _chars = [];
    private bool _disposed;

    /// <summary>Page sizes in page units, as shown (a page with /Rotate 90 is wider than tall).</summary>
    public Size[] PageSizes { get; }
    public int PageCount => PageSizes.Length;

    /// <summary>Text found by Windows OCR for pages that have no text of their own (see Scan &amp; OCR).</summary>
    public Dictionary<int, PdfChar[]> OcrText { get; } = [];

    private PdfFile(byte[] bytes, Size[] sizes)
    {
        _bytes = bytes;
        PageSizes = sizes;
    }

    /// <summary>pdfium reads straight from the bytes for as long as a document is open, so they must never move in
    /// memory. Copies them into the pinned object heap (the garbage collector never moves those arrays).</summary>
    private static byte[] Pinned(byte[] bytes)
    {
        var pinned = GC.AllocateUninitializedArray<byte>(bytes.Length, pinned: true);
        Buffer.BlockCopy(bytes, 0, pinned, 0, bytes.Length);
        return pinned;
    }

    /// <summary>Opens a PDF from its bytes. <paramref name="bytes"/> must not need a password (see <see cref="Unlock"/>).</summary>
    public static PdfFile Load(byte[] bytes)
    {
        bytes = Pinned(bytes);
        lock (Gate)
        {
            IDocReader reader;
            try { reader = DocLib.Instance.GetDocReader(bytes, new PageDimensions(1.0)); }
            catch (Exception ex) when (IsPasswordError(ex)) { throw new PdfPasswordException("This PDF needs a password to open."); }
            var sizes = new Size[reader.GetPageCount()];
            for (int i = 0; i < sizes.Length; i++)
            {
                using var page = reader.GetPageReader(i);
                sizes[i] = new Size(page.GetPageWidth() * UnitsPerPoint, page.GetPageHeight() * UnitsPerPoint);
            }
            var file = new PdfFile(bytes, sizes);
            file._readers[1.0] = reader;
            return file;
        }
    }

    /// <summary>True when the PDF can't be opened without a password.</summary>
    public static bool NeedsPassword(byte[] bytes)
    {
        bytes = Pinned(bytes);
        lock (Gate)
        {
            try
            {
                using var reader = DocLib.Instance.GetDocReader(bytes, new PageDimensions(1.0));
                return false;
            }
            catch (Exception ex) when (IsPasswordError(ex)) { return true; }
        }
    }

    /// <summary>Returns a copy of the PDF with its password protection removed. Throws <see cref="PdfPasswordException"/>
    /// when the password is wrong. An empty password removes permission-only protection.</summary>
    public static byte[] Unlock(byte[] bytes, string password)
    {
        bytes = Pinned(bytes);
        lock (Gate)
        {
            try
            {
                // Checks the password first: pdfium reports a wrong one as a load error.
                using (DocLib.Instance.GetDocReader(bytes, password, new PageDimensions(1.0))) { }
                return DocLib.Instance.Unlock(bytes, password);
            }
            catch (Exception ex) when (IsPasswordError(ex)) { throw new PdfPasswordException("That password isn't right."); }
        }
    }

    private static bool IsPasswordError(Exception ex) => ex.Message.Contains("assword", StringComparison.OrdinalIgnoreCase);

    private IDocReader Reader(double scale)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PdfFile));
        if (_readers.TryGetValue(scale, out var r)) return r;
        r = DocLib.Instance.GetDocReader(_bytes, new PageDimensions(scale));
        _readers[scale] = r;
        return r;
    }

    /// <summary>Picks a drawing scale (pixels per point) that stays sharp at <paramref name="zoom"/> without drawing
    /// far more pixels than needed. Scales are bucketed so pages can be reused between nearby zoom levels.</summary>
    public static double ScaleForZoom(double zoom, double dpiScale = 1)
    {
        double wanted = zoom * UnitsPerPoint * dpiScale;
        foreach (var s in new[] { 0.5, 1.0, 1.5, 2.0, 3.0, 4.0, 6.0 })
            if (s >= wanted * 0.95) return s;
        return 6.0;
    }

    /// <summary>Draws a page. <paramref name="scale"/> is pixels per PDF point. With <paramref name="onWhite"/> the page
    /// is put on a white background (for saving and printing); otherwise empty areas stay transparent.</summary>
    public BitmapSource Render(int index, double scale, bool onWhite = false)
    {
        byte[] pixels;
        int w, h;
        lock (Gate)
        {
            using var page = Reader(scale).GetPageReader(index);
            w = page.GetPageWidth();
            h = page.GetPageHeight();
            pixels = page.GetImage(RenderFlags.RenderAnnotations);
        }
        if (onWhite) OnWhite(pixels);
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Raw BGRA pixels of a page on white (for OCR and picture exports).</summary>
    public (byte[] Pixels, int Width, int Height) RenderPixels(int index, double scale)
    {
        lock (Gate)
        {
            using var page = Reader(scale).GetPageReader(index);
            int w = page.GetPageWidth(), h = page.GetPageHeight();
            var pixels = page.GetImage(RenderFlags.RenderAnnotations);
            OnWhite(pixels);
            return (pixels, w, h);
        }
    }

    /// <summary>Blends BGRA pixels with straight alpha onto white, in place.</summary>
    public static void OnWhite(byte[] p)
    {
        for (int i = 0; i < p.Length; i += 4)
        {
            int a = p[i + 3];
            if (a == 255) continue;
            int inv = 255 - a;
            p[i] = (byte)((p[i] * a + 255 * inv) / 255);
            p[i + 1] = (byte)((p[i + 1] * a + 255 * inv) / 255);
            p[i + 2] = (byte)((p[i + 2] * a + 255 * inv) / 255);
            p[i + 3] = 255;
        }
    }

    /// <summary>The page's characters with their boxes, in reading order. Pages without text (scans) return the text
    /// found by OCR, if any.</summary>
    public PdfChar[] Characters(int index)
    {
        lock (Gate)
        {
            if (!_chars.TryGetValue(index, out var chars))
            {
                using var page = Reader(1.0).GetPageReader(index);
                var list = new List<PdfChar>();
                foreach (var c in page.GetCharacters())
                {
                    var b = c.Box;
                    var rect = new Rect(
                        Math.Min(b.Left, b.Right) * UnitsPerPoint, Math.Min(b.Top, b.Bottom) * UnitsPerPoint,
                        Math.Abs(b.Right - b.Left) * UnitsPerPoint, Math.Abs(b.Bottom - b.Top) * UnitsPerPoint);
                    list.Add(new PdfChar(c.Char, rect));
                }
                chars = [.. list];
                _chars[index] = chars;
            }
            if (chars.Count(c => !char.IsWhiteSpace(c.C)) == 0 && OcrText.TryGetValue(index, out var ocr)) return ocr;
            return chars;
        }
    }

    /// <summary>True when the page has text of its own (not a scan).</summary>
    public bool HasText(int index)
    {
        lock (Gate)
        {
            Characters(index);
            return _chars[index].Any(c => !char.IsWhiteSpace(c.C));
        }
    }

    /// <summary>Plain text of a page (OCR text for scans that have been recognized).</summary>
    public string Text(int index) => CharsToText(Characters(index));

    /// <summary>Joins characters into text, adding line breaks and spaces where the boxes suggest them.</summary>
    public static string CharsToText(IReadOnlyList<PdfChar> chars)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (i > 0 && c.C is not ('\r' or '\n') && chars[i - 1].C is not ('\r' or '\n' or ' '))
            {
                var prev = chars[i - 1].Box;
                if (c.Box.Height > 0 && prev.Height > 0)
                {
                    if (c.Box.Top > prev.Bottom - prev.Height * 0.2) sb.Append('\n');
                    else if (c.Box.Left - prev.Right > Math.Max(prev.Height, c.Box.Height) * 0.25 && c.C != ' ') sb.Append(' ');
                }
            }
            if (c.C == '\r') continue;
            sb.Append(c.C);
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var r in _readers.Values) r.Dispose();
            _readers.Clear();
        }
    }
}
