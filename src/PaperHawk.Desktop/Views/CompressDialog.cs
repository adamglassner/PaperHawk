using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>Compress PDF: a lossless rewrite, or pages turned into pictures for the smallest file.</summary>
public static class CompressDialog
{
    public static readonly string[] Levels = ["Smaller (keeps text sharp and selectable)", "Much smaller (pages become pictures, 150 DPI)", "Smallest (pages become pictures, 100 DPI)"];

    public static void Show(PdfDocument doc)
    {
        var session = doc.Session ?? FileActions.EnsureEditable(doc, "Compress PDF");
        if (session == null) return;
        if (doc.Session == null) MainWindow.Instance?.OpenDocument(session.ToDocument());
        var body = new StackPanel { Width = 420 };
        var level = HawkDialog.Choices(Levels, 0);
        level.Orientation = Orientation.Vertical;
        body.Children.Add(HawkDialog.Field($"Now {ToolKit.Size(session.Bytes.Length)}", level, "Turning pages into pictures works best for scans. Text on those pages can't be selected or searched afterwards (Scan & OCR can add it back)."));
        if (!HawkDialog.Form("Compress PDF", null, body, "Compress", Ic.Compress)) return;
        Compress(session, level.SelectedIndex);
    }

    /// <summary>Compresses at a level (see <see cref="Levels"/>). Returns the new size, or -1 if it failed.</summary>
    public static long Compress(PdfSession session, int level)
    {
        long before = session.Bytes.Length;
        bool ok = FileActions.Apply(session, b => level switch
        {
            0 => PdfOps.Compress(b),
            1 => Smaller(b, PdfOps.Rasterize(b, null, 150, 70)),
            _ => Smaller(b, PdfOps.Rasterize(b, null, 100, 60)),
        }, "Compress");
        if (!ok) return -1;
        long after = session.Bytes.Length;
        Toaster.Show(after < before
            ? $"Compressed from {ToolKit.Size(before)} to {ToolKit.Size(after)} ({100 - after * 100 / Math.Max(1, before)}% smaller). Save to keep it."
            : "This PDF is already as small as that setting can make it.");
        return after;
    }

    private static byte[] Smaller(byte[] original, byte[] candidate) => candidate.Length < original.Length ? candidate : original;
}
