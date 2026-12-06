using System.IO;
using Microsoft.Win32;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Opening, saving and picking files, with PaperHawk's dialogs for passwords, errors and unsaved changes.</summary>
public static class FileActions
{
    public const string PdfFilter = "PDF files (*.pdf)|*.pdf";
    public const string ImageFilter = "Pictures (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff";
    public const string PdfAndImageFilter = "PDFs and pictures|*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|PDF files (*.pdf)|*.pdf|" + ImageFilter;
    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"];

    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static string[] PickFiles(string filter, bool multiple, string title = "Open")
    {
        var d = new OpenFileDialog { Filter = filter, Multiselect = multiple, Title = title };
        return d.ShowDialog() == true ? d.FileNames : [];
    }

    public static string? PickSavePath(string suggestedName, string filter = PdfFilter, string title = "Save as", string? folder = null)
    {
        var d = new SaveFileDialog { Filter = filter, FileName = suggestedName, Title = title, AddExtension = true, OverwritePrompt = true };
        if (folder != null && Directory.Exists(folder)) d.InitialDirectory = folder;
        return d.ShowDialog() == true ? d.FileName : null;
    }

    public static string? PickFolder(string title = "Choose a folder")
    {
        var d = new OpenFolderDialog { Title = title };
        return d.ShowDialog() == true ? d.FolderName : null;
    }

    /// <summary>Asks for a PDF and opens it in the viewer.</summary>
    public static void OpenWithDialog()
    {
        var files = PickFiles(PdfFilter, multiple: true, "Open a PDF");
        foreach (var f in files) OpenPath(f);
    }

    /// <summary>Opens a PDF (asking for its password if it has one) and shows it in the viewer. Pictures are offered as a
    /// new PDF instead. Returns the session, or null when it couldn't be opened.</summary>
    public static PdfSession? OpenPath(string path, bool show = true)
    {
        var window = MainWindow.Instance;
        var existing = window?.Sessions.FirstOrDefault(s => string.Equals(s.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if (show) window!.OpenDocument(existing.ToDocument());
            return existing;
        }
        if (IsImage(path))
        {
            try
            {
                var session = PdfSession.FromBytes(PdfOps.FromImages([File.ReadAllBytes(path)]), Path.GetFileNameWithoutExtension(path));
                if (show) window?.AddSession(session, show: true);
                return session;
            }
            catch (Exception ex) { HawkDialog.Error("Couldn't open that picture", ex.Message); return null; }
        }
        try
        {
            string name = Path.GetFileName(path);
            var session = PdfSession.Open(path, error => HawkDialog.Password("This PDF is protected", $"Enter the password to open {name}.", error));
            if (session == null) return null;
            if (show) window?.AddSession(session, show: true);
            return session;
        }
        catch (FileNotFoundException)
        {
            HawkDialog.Error("File not found", $"{path} isn't there anymore. It may have been moved or deleted.");
            App.Settings.RecentFiles.RemoveAll(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            App.Settings.Save();
        }
        catch (Exception ex)
        {
            HawkDialog.Error("Couldn't open this PDF", $"{Path.GetFileName(path)}: {ex.Message}");
        }
        return null;
    }

    /// <summary>Saves (asking where for a new PDF). Returns false when cancelled or failed.</summary>
    public static bool Save(PdfSession session)
    {
        if (session.FilePath == null) return SaveAs(session);
        return SaveTo(session, session.FilePath);
    }

    public static bool SaveAs(PdfSession session)
    {
        var path = PickSavePath(session.FileName, folder: session.FilePath != null ? Path.GetDirectoryName(session.FilePath) : null);
        return path != null && SaveTo(session, path);
    }

    private static bool SaveTo(PdfSession session, string path)
    {
        try
        {
            session.Save(path);
            App.Settings.Remember(path, MainWindow.Instance?.CurrentPageOf(session) ?? 1);
            Toaster.Show($"Saved {Path.GetFileName(path)}.");
            return true;
        }
        catch (Exception ex)
        {
            HawkDialog.Error("Couldn't save", $"{ex.Message}\n\nIf the file is open in another app, close it there and try again, or use Save as.");
            return false;
        }
    }

    /// <summary>Before closing a document with unsaved changes: Save, Don't save or Cancel. Returns false to cancel.</summary>
    public static bool ConfirmClose(PdfSession session)
    {
        if (!session.IsDirty) return true;
        int choice = HawkDialog.Choose($"Save changes to {session.FileName}?", "Your changes will be lost if you don't save them.",
            ["Cancel", "Don't save", "Save"], defaultIndex: 2, cancelIndex: 0, Ic.Save);
        return choice switch
        {
            2 => Save(session),
            1 => true,
            _ => false,
        };
    }

    /// <summary>Writes bytes to a new file the user picks. Returns the path or null.</summary>
    public static string? SaveBytes(byte[] bytes, string suggestedName, string filter = PdfFilter)
    {
        var path = PickSavePath(suggestedName, filter);
        if (path == null) return null;
        try { File.WriteAllBytes(path, bytes); return path; }
        catch (Exception ex) { HawkDialog.Error("Couldn't save", ex.Message); return null; }
    }

    /// <summary>
    /// Tools need a real PDF. For a sample document this offers to make a PDF copy of it (pictures of its pages) and
    /// opens that. Returns the session to work on, or null.
    /// </summary>
    public static PdfSession? EnsureEditable(PdfDocument doc, string toolName)
    {
        if (doc.Session != null) return doc.Session;
        bool ok = HawkDialog.Confirm($"Make a PDF copy to use {toolName}?",
            $"\"{doc.Title}\" is a built-in sample, not a PDF file. PaperHawk can turn it into a real PDF (its pages become pictures) so you can try {toolName} on it. Or open one of your own PDFs.",
            "Make a PDF copy", "Cancel", Ic.CreatePdf);
        if (!ok) return null;
        try
        {
            var session = PdfSession.FromBytes(Printing.SampleToPdf(doc), Path.GetFileNameWithoutExtension(doc.FileName) + " (copy)");
            MainWindow.Instance?.AddSession(session, show: false);
            return session;
        }
        catch (Exception ex)
        {
            HawkDialog.Error("Couldn't make the copy", ex.Message);
            return null;
        }
    }

    /// <summary>Runs a change on a session and reports failures in a dialog. Returns true when it worked.</summary>
    public static bool Apply(PdfSession session, Func<byte[], byte[]> change, string what)
    {
        try
        {
            session.Apply(change, what);
            return true;
        }
        catch (Exception ex)
        {
            HawkDialog.Error($"Couldn't {char.ToLowerInvariant(what[0])}{what[1..]}", ex.Message);
            return false;
        }
    }
}
