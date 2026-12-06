using System.IO;
using PaperHawk.Models;

namespace PaperHawk.Services;

/// <summary>
/// One open PDF: its current bytes, the pdfium reader for them, undo/redo and saving. Every change runs a
/// <see cref="PdfOps"/> function on the bytes; the old bytes go on the undo stack. Password-protected files are
/// unlocked when opened and protected again when saved (unless the protection was removed).
/// </summary>
public sealed class PdfSession : IDisposable
{
    private const int MaxUndo = 30;
    private readonly Stack<(byte[] Bytes, string What)> _undo = new();
    private readonly Stack<(byte[] Bytes, string What)> _redo = new();

    /// <summary>The file on disk, or null for a new PDF that hasn't been saved yet.</summary>
    public string? FilePath { get; private set; }
    /// <summary>Name for new PDFs (used for the title and as the suggested file name).</summary>
    public string UntitledName { get; private set; } = "Untitled.pdf";
    public byte[] Bytes { get; private set; }
    public PdfFile File { get; private set; }
    /// <summary>Password to protect the file with when it's saved (null: no password).</summary>
    public string? Password { get; set; }
    public PdfPermissions Permissions { get; set; } = new();
    public bool IsDirty { get; private set; }
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? UndoText => _undo.Count > 0 ? _undo.Peek().What : null;
    public string? RedoText => _redo.Count > 0 ? _redo.Peek().What : null;
    public string FileName => FilePath != null ? Path.GetFileName(FilePath) : UntitledName;

    /// <summary>Raised after every change, undo, redo and save.</summary>
    public event EventHandler? Changed;

    private PdfSession(byte[] bytes, string? path, string? password)
    {
        Bytes = bytes;
        File = PdfFile.Load(bytes);
        FilePath = path;
        Password = password;
    }

    /// <summary>Opens a file. <paramref name="askPassword"/> is called (repeatedly, with the previous error) when the file
    /// needs a password; return null to cancel. Returns null when cancelled.</summary>
    public static PdfSession? Open(string path, Func<string?, string?>? askPassword)
    {
        var bytes = System.IO.File.ReadAllBytes(path);
        if (!PdfOps.IsPdf(bytes) && !LooksLikePdf(bytes)) throw new InvalidDataException("This file isn't a PDF.");
        string? password = null;
        if (PdfFile.NeedsPassword(bytes))
        {
            string? error = null;
            while (true)
            {
                password = askPassword?.Invoke(error);
                if (password == null) return null;
                try { bytes = PdfFile.Unlock(bytes, password); break; }
                catch (PdfPasswordException ex) { error = ex.Message; }
            }
        }
        return new PdfSession(bytes, path, password);
    }

    /// <summary>A new, unsaved PDF (from Create PDF, Combine files, Extract pages…).</summary>
    public static PdfSession FromBytes(byte[] bytes, string untitledName)
        => new(bytes, null, null) { UntitledName = untitledName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? untitledName : untitledName + ".pdf", IsDirty = true };

    private static bool LooksLikePdf(byte[] bytes)
    {
        // Some PDFs have junk before the header; readers accept "%PDF" anywhere in the first kilobyte.
        int n = Math.Min(bytes.Length - 4, 1024);
        for (int i = 0; i < n; i++)
            if (bytes[i] == '%' && bytes[i + 1] == 'P' && bytes[i + 2] == 'D' && bytes[i + 3] == 'F') return true;
        return false;
    }

    /// <summary>Changes the PDF. <paramref name="what"/> describes it for Undo ("Rotate page 2").</summary>
    public void Apply(Func<byte[], byte[]> change, string what)
    {
        byte[] next;
        try { next = change(Bytes); }
        catch (Exception) when (TryUnlockForEditing())
        {
            // Some files carry owner-password restrictions that stop editing; pdfium removes those, then we retry.
            next = change(Bytes);
        }
        var file = PdfFile.Load(next);
        _undo.Push((Bytes, what));
        while (_undo.Count > MaxUndo) TrimOldest(_undo);
        _redo.Clear();
        Swap(next, file);
    }

    private bool _unlockedForEditing;

    private bool TryUnlockForEditing()
    {
        if (_unlockedForEditing) return false;
        _unlockedForEditing = true;
        try
        {
            var unlocked = PdfFile.Unlock(Bytes, Password ?? "");
            if (unlocked.Length == 0) return false;
            var file = PdfFile.Load(unlocked);
            File.Dispose();
            Bytes = unlocked;
            File = file;
            return true;
        }
        catch { return false; }
    }

    private static void TrimOldest(Stack<(byte[], string)> stack)
    {
        var items = stack.ToArray(); // newest first
        stack.Clear();
        for (int i = items.Length - 2; i >= 0; i--) stack.Push(items[i]);
    }

    private void Swap(byte[] bytes, PdfFile file, bool dirty = true)
    {
        var ocr = File.PageCount == file.PageCount ? File.OcrText : null;
        File.Dispose();
        Bytes = bytes;
        File = file;
        if (ocr != null) foreach (var (k, v) in ocr) File.OcrText[k] = v;
        IsDirty = dirty;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Undo()
    {
        if (_undo.Count == 0) return;
        var (bytes, what) = _undo.Pop();
        _redo.Push((Bytes, what));
        Swap(bytes, PdfFile.Load(bytes));
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        var (bytes, what) = _redo.Pop();
        _undo.Push((Bytes, what));
        Swap(bytes, PdfFile.Load(bytes));
    }

    /// <summary>The bytes as they'll be written (protected again if the file has a password).</summary>
    /// <remarks>Signed PDFs are saved as they are: protecting them again would rewrite the file and break the signatures.</remarks>
    public byte[] BytesForSaving() => string.IsNullOrEmpty(Password) || PdfSigning.HasSignatures(Bytes) ? Bytes : PdfOps.Protect(Bytes, Password, null, Permissions);

    /// <summary>Saves to <paramref name="path"/> (or the current file). Writes to a temporary file first so a failed save
    /// never damages the original.</summary>
    public void Save(string? path = null)
    {
        path ??= FilePath ?? throw new InvalidOperationException("Choose where to save this PDF.");
        var data = BytesForSaving();
        var temp = path + ".paperhawk-saving";
        System.IO.File.WriteAllBytes(temp, data);
        System.IO.File.Move(temp, path, overwrite: true);
        FilePath = path;
        IsDirty = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Marks the document as changed without changing the bytes (new password, removed password).</summary>
    public void MarkDirty()
    {
        IsDirty = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => File.Dispose();

    // ===== Turning a session into the document the viewer shows =====

    /// <summary>Builds the viewer's document: pages with their sizes, comments, bookmarks and document information.</summary>
    public PdfDocument ToDocument()
    {
        var file = File;
        PdfInfo info;
        List<PdfAnnotationInfo> annots;
        List<(string Title, int Page, int Level)> outline;
        try { info = PdfOps.ReadInfo(Bytes); } catch { info = new PdfInfo("", "", "", "", "", "", null, null, "1.7"); }
        try { annots = PdfOps.ReadAnnotations(Bytes); } catch { annots = []; }
        try { outline = PdfOps.ReadOutline(Bytes); } catch { outline = []; }
        List<FormField> fields;
        try { fields = PdfOps.ReadFields(Bytes); } catch { fields = []; }
        bool signed = false;
        try { signed = PdfSigning.HasSignatures(Bytes); } catch { }
        string requestedBy = "", requestedByEmail = "";
        try { (requestedBy, requestedByEmail, _) = SignRequests.RequestedBy(Bytes); } catch { }

        var pages = new PdfPage[file.PageCount];
        for (int i = 0; i < pages.Length; i++)
        {
            var list = new List<Annotation>();
            foreach (var a in annots.Where(a => a.Page == i))
            {
                var kind = a.Subtype switch
                {
                    "Highlight" => AnnotationKind.Highlight,
                    "Underline" or "Squiggly" => AnnotationKind.Underline,
                    "StrikeOut" => AnnotationKind.StrikeOut,
                    "Text" or "FreeText" => AnnotationKind.Note,
                    "Ink" => AnnotationKind.Ink,
                    "Line" or "Polygon" or "PolyLine" when a.Intent.EndsWith("Dimension", StringComparison.Ordinal) => AnnotationKind.Measure,
                    "Square" or "Circle" or "Line" or "Polygon" or "PolyLine" => AnnotationKind.Shape,
                    _ => AnnotationKind.Other,
                };
                string quote = "";
                if (kind is AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.StrikeOut && !a.Area.IsEmpty)
                {
                    try
                    {
                        // From the first to the last character under the comment, spaces included.
                        var chars = file.Characters(i);
                        bool Under(PdfChar c) => c.Box.Width > 0 && a.Area.Contains(new System.Windows.Point(c.Box.X + c.Box.Width / 2, c.Box.Y + c.Box.Height / 2));
                        int first = Array.FindIndex(chars, Under), last = Array.FindLastIndex(chars, Under);
                        if (first >= 0) quote = PdfFile.CharsToText(chars[first..(last + 1)]).Trim();
                    }
                    catch { /* text is a nicety */ }
                }
                list.Add(new Annotation
                {
                    Kind = kind,
                    Author = a.Author.Length > 0 ? a.Author : "Unknown",
                    Text = a.Contents,
                    Date = a.Date ?? DateTime.MinValue,
                    Area = a.Area,
                    Index = a.Index,
                    Quote = quote,
                });
            }
            pages[i] = new PdfPage { Number = i + 1, Width = file.PageSizes[i].Width, Height = file.PageSizes[i].Height, Annotations = list };
        }

        var fi = FilePath != null ? new FileInfo(FilePath) : null;
        string title = info.Title.Trim().Length > 0 ? info.Title.Trim() : Path.GetFileNameWithoutExtension(FileName);
        bool scan = pages.Length > 0 && Enumerable.Range(0, Math.Min(3, pages.Length)).All(i => { try { return !file.HasText(i); } catch { return false; } });
        var recent = App.Settings.FindRecent(FilePath);
        return new PdfDocument
        {
            FileName = FileName,
            Title = title,
            Kind = scan ? "Scan" : "PDF",
            Author = info.Author.Length > 0 ? info.Author : "",
            Subject = info.Subject,
            Keywords = info.Keywords,
            Folder = FilePath != null ? Path.GetDirectoryName(FilePath) ?? "" : "Not saved yet",
            SizeKb = Bytes.Length / 1024.0,
            Created = info.Created ?? fi?.CreationTime ?? DateTime.Now,
            Modified = info.Modified ?? fi?.LastWriteTime ?? DateTime.Now,
            LastOpened = DateTime.Now,
            LastPage = Math.Clamp(recent?.LastPage ?? 1, 1, Math.Max(1, pages.Length)),
            IsScan = scan,
            PdfVersion = info.Version,
            Producer = string.Join(", ", new[] { info.Creator, info.Producer }.Where(s => s.Length > 0).Distinct()) is { Length: > 0 } p ? p : "Unknown",
            Security = Password != null ? "Password to open" : signed ? "Signed with a certificate" : "No security",
            Fields = fields,
            HasSignatures = signed,
            RequestedBy = requestedBy,
            RequestedByEmail = requestedByEmail,
            Pages = pages,
            Outline = outline.Where(o => o.Page >= 0).Select(o => new OutlineItem(o.Title, o.Page + 1, Math.Min(o.Level, 4))).ToArray(),
            Session = this,
        }.Link();
    }
}
