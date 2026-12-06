using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PaperHawk.Services;

/// <summary>One character on a page and its box, in page units (DIPs at 100%, 96 per inch, top-left origin, as the
/// page is shown, rotation included).</summary>
public readonly record struct PdfChar(char C, Rect Box);

/// <summary>Thrown when a PDF needs a password to open (or the one given is wrong).</summary>
public sealed class PdfPasswordException(string message) : Exception(message);

/// <summary>
/// Reads a PDF with pdfium: page sizes, page pictures and page text. Calls pdfium's C API directly (pdfium.dll comes
/// with the Docnet.Core package). pdfium isn't thread-safe, so every call takes one lock; drawing can still run on a
/// background thread so the window stays responsive.
/// </summary>
public sealed partial class PdfFile : IDisposable
{
    /// <summary>Page units per PDF point: a page 612 points wide is 816 units wide at 100%.</summary>
    public const double UnitsPerPoint = 96.0 / 72.0;

    private static readonly object Gate = new();
    private static bool _initialized;

    private readonly IntPtr _data;
    private IntPtr _doc;
    private readonly Dictionary<int, PdfChar[]> _chars = [];
    private readonly HashSet<int> _flattened = [];

    /// <summary>Page sizes in page units, as shown (a page with /Rotate 90 is wider than tall).</summary>
    public Size[] PageSizes { get; }
    public int PageCount => PageSizes.Length;

    /// <summary>Text found by Windows OCR for pages that have no text of their own (see Scan &amp; OCR).</summary>
    public Dictionary<int, PdfChar[]> OcrText { get; } = [];

    private PdfFile(IntPtr data, IntPtr doc, Size[] sizes)
    {
        _data = data;
        _doc = doc;
        PageSizes = sizes;
    }

    private static void Init()
    {
        if (_initialized) return;
        Native.FPDF_InitLibrary();
        _initialized = true;
    }

    /// <summary>Opens a document from a copy of the bytes in unmanaged memory (pdfium reads from it while it's open).</summary>
    private static (IntPtr Doc, IntPtr Data) OpenDoc(byte[] bytes, string? password)
    {
        Init();
        var data = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
        Marshal.Copy(bytes, 0, data, bytes.Length);
        var doc = Native.FPDF_LoadMemDocument(data, bytes.Length, password);
        if (doc == IntPtr.Zero)
        {
            uint error = Native.FPDF_GetLastError();
            Marshal.FreeHGlobal(data);
            throw error switch
            {
                4 => new PdfPasswordException(password == null ? "This PDF needs a password to open." : "That password isn't right."),
                2 => new InvalidOperationException("PaperHawk couldn't find the file."),
                3 => new InvalidOperationException("This file isn't a PDF, or it's damaged."),
                5 => new InvalidOperationException("This PDF uses a kind of security PaperHawk can't open yet."),
                _ => new InvalidOperationException($"This PDF couldn't be opened (pdfium error {error})."),
            };
        }
        return (doc, data);
    }

    private static void CloseDoc(IntPtr doc, IntPtr data)
    {
        if (doc != IntPtr.Zero) Native.FPDF_CloseDocument(doc);
        if (data != IntPtr.Zero) Marshal.FreeHGlobal(data);
    }

    /// <summary>Opens a PDF from its bytes. <paramref name="bytes"/> must not need a password (see <see cref="Unlock"/>).</summary>
    public static PdfFile Load(byte[] bytes)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            try
            {
                int count = Native.FPDF_GetPageCount(doc);
                var sizes = new Size[Math.Max(0, count)];
                for (int i = 0; i < sizes.Length; i++)
                {
                    var page = Native.FPDF_LoadPage(doc, i);
                    if (page == IntPtr.Zero) { sizes[i] = new Size(816, 1056); continue; }
                    // Width and height after the page's rotation, in points.
                    sizes[i] = new Size(Native.FPDF_GetPageWidthF(page) * UnitsPerPoint, Native.FPDF_GetPageHeightF(page) * UnitsPerPoint);
                    Native.FPDF_ClosePage(page);
                }
                return new PdfFile(data, doc, sizes);
            }
            catch
            {
                CloseDoc(doc, data);
                throw;
            }
        }
    }

    /// <summary>True when the PDF can't be opened without a password.</summary>
    public static bool NeedsPassword(byte[] bytes)
    {
        lock (Gate)
        {
            try
            {
                var (doc, data) = OpenDoc(bytes, null);
                CloseDoc(doc, data);
                return false;
            }
            catch (PdfPasswordException) { return true; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Returns a copy of the PDF with its password protection removed. Throws <see cref="PdfPasswordException"/>
    /// when the password is wrong. An empty password removes permission-only protection.</summary>
    public static byte[] Unlock(byte[] bytes, string password)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, password);
            try { return SaveCopy(doc, Native.FPDF_REMOVE_SECURITY); }
            finally { CloseDoc(doc, data); }
        }
    }

    private static byte[] SaveCopy(IntPtr doc, uint flags)
    {
        var output = new System.IO.MemoryStream();
        Native.WriteBlockCallback write = (_, buffer, size) =>
        {
            var chunk = new byte[size];
            Marshal.Copy(buffer, chunk, 0, (int)size);
            output.Write(chunk, 0, chunk.Length);
            return 1;
        };
        var writer = Marshal.AllocHGlobal(Marshal.SizeOf<Native.FileWrite>());
        try
        {
            Marshal.StructureToPtr(new Native.FileWrite { Version = 1, WriteBlock = Marshal.GetFunctionPointerForDelegate(write) }, writer, false);
            if (Native.FPDF_SaveAsCopy(doc, writer, flags) == 0) throw new InvalidOperationException("pdfium couldn't write the PDF.");
            return output.ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(writer);
            GC.KeepAlive(write);
        }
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

    private void CheckOpen()
    {
        if (_doc == IntPtr.Zero) throw new ObjectDisposedException(nameof(PdfFile));
    }

    /// <summary>BGRA pixels of a page on white, with comments drawn, at <paramref name="scale"/> pixels per point.</summary>
    public (byte[] Pixels, int Width, int Height) RenderPixels(int index, double scale)
    {
        lock (Gate)
        {
            CheckOpen();
            var size = PageSizes[index];
            int w = Math.Max(1, (int)Math.Round(size.Width / UnitsPerPoint * scale));
            int h = Math.Max(1, (int)Math.Round(size.Height / UnitsPerPoint * scale));
            var page = Native.FPDF_LoadPage(_doc, index);
            if (page == IntPtr.Zero) throw new InvalidOperationException($"Page {index + 1} couldn't be read.");
            // pdfium only draws form fields (and signatures) with a form environment; flattening this in-memory copy
            // of the page puts their appearance into the page so it's drawn.
            if (_flattened.Add(index) && HasWidgets(page))
            {
                Native.FPDFPage_Flatten(page, 0);
                Native.FPDF_ClosePage(page);
                page = Native.FPDF_LoadPage(_doc, index);
                if (page == IntPtr.Zero) throw new InvalidOperationException($"Page {index + 1} couldn't be read.");
            }
            var bitmap = Native.FPDFBitmap_Create(w, h, 1);
            if (bitmap == IntPtr.Zero) { Native.FPDF_ClosePage(page); throw new OutOfMemoryException($"Not enough memory to draw page {index + 1} this large."); }
            try
            {
                Native.FPDFBitmap_FillRect(bitmap, 0, 0, w, h, 0xFFFFFFFF);
                Native.FPDF_RenderPageBitmap(bitmap, page, 0, 0, w, h, 0, Native.FPDF_ANNOT);
                int stride = Native.FPDFBitmap_GetStride(bitmap);
                var buffer = Native.FPDFBitmap_GetBuffer(bitmap);
                var pixels = new byte[w * h * 4];
                for (int y = 0; y < h; y++) Marshal.Copy(buffer + y * stride, pixels, y * w * 4, w * 4);
                return (pixels, w, h);
            }
            finally
            {
                Native.FPDFBitmap_Destroy(bitmap);
                Native.FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Draws a page on white as a frozen picture (safe to hand to the UI thread).</summary>
    public BitmapSource Render(int index, double scale, bool onWhite = true)
    {
        var (pixels, w, h) = RenderPixels(index, scale);
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>The page's characters with their boxes, in reading order. Pages without text (scans) return the text
    /// found by OCR, if any.</summary>
    public PdfChar[] Characters(int index)
    {
        lock (Gate)
        {
            if (!_chars.TryGetValue(index, out var chars))
            {
                CheckOpen();
                chars = ReadChars(index);
                _chars[index] = chars;
            }
            if (!chars.Any(c => !char.IsWhiteSpace(c.C)) && OcrText.TryGetValue(index, out var ocr)) return ocr;
            return chars;
        }
    }

    private PdfChar[] ReadChars(int index)
    {
        var page = Native.FPDF_LoadPage(_doc, index);
        if (page == IntPtr.Zero) return [];
        var text = Native.FPDFText_LoadPage(page);
        try
        {
            if (text == IntPtr.Zero) return [];
            int count = Native.FPDFText_CountChars(text);
            var list = new List<PdfChar>(Math.Max(0, count));
            var size = PageSizes[index];
            // Map page space to shown space (rotation included) at 1/16 point precision.
            const int Precision = 16;
            int sx = (int)Math.Round(size.Width / UnitsPerPoint * Precision), sy = (int)Math.Round(size.Height / UnitsPerPoint * Precision);
            double k = UnitsPerPoint / Precision;
            for (int i = 0; i < count; i++)
            {
                uint code = Native.FPDFText_GetUnicode(text, i);
                char c = code is > 0 and < 0x10000 ? (char)code : ' ';
                var box = new Rect(0, 0, 0, 0);
                if (Native.FPDFText_GetCharBox(text, i, out double left, out double right, out double bottom, out double top) != 0 && right > left)
                {
                    Native.FPDF_PageToDevice(page, 0, 0, sx, sy, 0, left, top, out int x1, out int y1);
                    Native.FPDF_PageToDevice(page, 0, 0, sx, sy, 0, right, bottom, out int x2, out int y2);
                    box = new Rect(new Point(x1 * k, y1 * k), new Point(x2 * k, y2 * k));
                }
                list.Add(new PdfChar(c, box));
            }
            // Give generated spaces and line breaks (no box of their own) the position just after the character before them.
            for (int i = 1; i < list.Count; i++)
                if (list[i].Box.Width == 0 && list[i].Box.Height == 0 && list[i - 1].Box.Height > 0)
                {
                    var p = list[i - 1].Box;
                    list[i] = list[i] with { Box = new Rect(p.Right, p.Top, 0, p.Height) };
                }
            return [.. list];
        }
        finally
        {
            if (text != IntPtr.Zero) Native.FPDFText_ClosePage(text);
            Native.FPDF_ClosePage(page);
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

    /// <summary>Joins characters into text. pdfium already puts spaces and line breaks between words and lines;
    /// a line break is added only where text jumps to a new line without one.</summary>
    public static string CharsToText(IReadOnlyList<PdfChar> chars)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c.C == '\r') continue;
            if (i > 0 && c.C != '\n' && chars[i - 1].C is not ('\n' or '\r' or ' ') && c.Box.Height > 0 && chars[i - 1].Box.Height > 0)
            {
                var prev = chars[i - 1].Box;
                double dy = (c.Box.Top + c.Box.Height / 2) - (prev.Top + prev.Height / 2);
                if (dy > Math.Max(c.Box.Height, prev.Height) * 0.9 || (c.Box.Right < prev.Left - Math.Max(c.Box.Height, prev.Height) * 3 && Math.Abs(dy) < prev.Height)) sb.Append('\n');
            }
            sb.Append(c.C);
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_doc == IntPtr.Zero) return;
            CloseDoc(_doc, _data);
            _doc = IntPtr.Zero;
        }
        GC.SuppressFinalize(this);
    }

    ~PdfFile()
    {
        // Documents nobody closed are closed here, under the same lock as every other pdfium call.
        try { Dispose(); } catch { /* nothing more to do */ }
    }

    /// <summary>pdfium's C API (fpdfview.h, fpdf_text.h, fpdf_save.h).</summary>
    private static partial class Native
    {
        private const string Dll = "pdfium";
        public const int FPDF_ANNOT = 0x01;
        public const uint FPDF_REMOVE_SECURITY = 3;

        [StructLayout(LayoutKind.Sequential)]
        public struct FileWrite
        {
            public int Version;
            public IntPtr WriteBlock;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int WriteBlockCallback(IntPtr fileWrite, IntPtr data, uint size);

        [DllImport(Dll)] public static extern void FPDF_InitLibrary();
        [DllImport(Dll, CharSet = CharSet.Ansi, BestFitMapping = false)] public static extern IntPtr FPDF_LoadMemDocument(IntPtr data, int size, string? password);
        [DllImport(Dll)] public static extern uint FPDF_GetLastError();
        [DllImport(Dll)] public static extern void FPDF_CloseDocument(IntPtr doc);
        [DllImport(Dll)] public static extern int FPDF_GetPageCount(IntPtr doc);
        [DllImport(Dll)] public static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
        [DllImport(Dll)] public static extern void FPDF_ClosePage(IntPtr page);
        [DllImport(Dll)] public static extern float FPDF_GetPageWidthF(IntPtr page);
        [DllImport(Dll)] public static extern float FPDF_GetPageHeightF(IntPtr page);
        [DllImport(Dll)] public static extern IntPtr FPDFBitmap_Create(int width, int height, int alpha);
        [DllImport(Dll)] public static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
        [DllImport(Dll)] public static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);
        [DllImport(Dll)] public static extern int FPDFBitmap_GetStride(IntPtr bitmap);
        [DllImport(Dll)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
        [DllImport(Dll)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
        [DllImport(Dll)] public static extern int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, out int deviceX, out int deviceY);
        [DllImport(Dll)] public static extern IntPtr FPDFText_LoadPage(IntPtr page);
        [DllImport(Dll)] public static extern void FPDFText_ClosePage(IntPtr textPage);
        [DllImport(Dll)] public static extern int FPDFText_CountChars(IntPtr textPage);
        [DllImport(Dll)] public static extern uint FPDFText_GetUnicode(IntPtr textPage, int index);
        [DllImport(Dll)] public static extern int FPDFText_GetCharBox(IntPtr textPage, int index, out double left, out double right, out double bottom, out double top);
        [DllImport(Dll)] public static extern int FPDF_SaveAsCopy(IntPtr doc, IntPtr fileWrite, uint flags);
    }
}
