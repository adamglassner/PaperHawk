namespace PaperHawk.Models;

public enum AnnotationKind { Highlight, Note, Underline, StrikeOut, Ink, Shape, Measure, Other }

/// <summary>A comment on a page: one of the file's annotations (highlight, note, drawing, measurement…).</summary>
public sealed class Annotation
{
    public required AnnotationKind Kind { get; init; }
    public required string Author { get; init; }
    public string Text { get; init; } = "";
    /// <summary>Where it is on the page, in page units.</summary>
    public System.Windows.Rect Area { get; init; } = System.Windows.Rect.Empty;
    /// <summary>Its position in the page's annotation list (for editing and deleting).</summary>
    public int Index { get; init; } = -1;
    /// <summary>The text under a highlight, underline or strike-through.</summary>
    public string Quote { get; init; } = "";
    public string KindLabel => Kind switch
    {
        AnnotationKind.Highlight => "Highlight",
        AnnotationKind.Note => "Sticky note",
        AnnotationKind.Underline => "Underline",
        AnnotationKind.StrikeOut => "Strike-through",
        AnnotationKind.Ink => "Drawing",
        AnnotationKind.Shape => "Shape",
        AnnotationKind.Measure => "Measurement",
        _ => "Comment",
    };
    public DateTime Date { get; init; }
    public PdfPage Page { get; internal set; } = null!;
}

public sealed class PdfPage
{
    public required int Number { get; init; }
    public List<Annotation> Annotations { get; init; } = [];
    /// <summary>The page's size in page units (DIPs at 100%, 96 per inch), as shown.</summary>
    public required double Width { get; init; }
    public required double Height { get; init; }
    public PdfDocument Document { get; internal set; } = null!;
}

/// <summary>A bookmark in the document outline.</summary>
public sealed record OutlineItem(string Title, int Page, int Level = 0);

public sealed class PdfDocument
{
    public required string FileName { get; init; }
    public required string Title { get; init; }
    public required string Kind { get; init; }
    public required string Author { get; init; }
    public string Subject { get; init; } = "";
    public string Folder { get; init; } = "Documents";
    /// <summary>Color for the document's icon in lists.</summary>
    public string Color { get; init; } = "#C42F3D";
    public required double SizeKb { get; init; }
    public required DateTime Created { get; init; }
    public required DateTime Modified { get; init; }
    public DateTime LastOpened { get; init; }
    /// <summary>Page the reader stopped on last time (1-based).</summary>
    public int LastPage { get; init; } = 1;
    public bool IsScan { get; init; }
    /// <summary>The PDF's form fields (empty when it has none).</summary>
    public IReadOnlyList<PaperHawk.Services.FormField> Fields { get; init; } = [];
    public bool IsForm => Fields.Any(f => f.Kind != PaperHawk.Services.FieldKind.Signature && f.Kind != PaperHawk.Services.FieldKind.Button);
    public bool NeedsSignature => Fields.Any(f => f.NeedsSigning);
    /// <summary>True when the PDF has certificate signatures.</summary>
    public bool HasSignatures { get; init; }
    /// <summary>Who asked for signatures on this PDF (PaperHawk signature requests), or "".</summary>
    public string RequestedBy { get; init; } = "";
    public string RequestedByEmail { get; init; } = "";
    public string PdfVersion { get; init; } = "1.7";
    public string Producer { get; init; } = "";
    public string Security { get; init; } = "No security";
    public required PdfPage[] Pages { get; init; }
    public OutlineItem[] Outline { get; init; } = [];
    /// <summary>The open file (bytes, renderer, undo, saving).</summary>
    public required PaperHawk.Services.PdfSession Session { get; init; }
    /// <summary>Keywords from the document information.</summary>
    public string Keywords { get; init; } = "";

    public IEnumerable<Annotation> Annotations => Pages.SelectMany(p => p.Annotations);
    public int CommentCount => Annotations.Count();
    public string SizeText => SizeKb >= 1024 ? $"{SizeKb / 1024:0.0} MB" : $"{SizeKb:0} KB";
    public string PageCountText => Pages.Length == 1 ? "1 page" : $"{Pages.Length} pages";
    public string PageSizeText
    {
        get
        {
            double w = Pages[0].Width / 96, h = Pages[0].Height / 96;
            string name = (Math.Round(Math.Min(w, h), 1), Math.Round(Math.Max(w, h), 1)) switch
            {
                (8.5, 11.0) => " (Letter)",
                (8.5, 14.0) => " (Legal)",
                (8.3, 11.7) => " (A4)",
                (5.8, 8.3) => " (A5)",
                (11.0, 17.0) => " (Tabloid)",
                _ => "",
            };
            return $"{w:0.##} × {h:0.##} in{name}";
        }
    }

    /// <summary>Hooks every page and annotation back to its owner.</summary>
    public PdfDocument Link()
    {
        foreach (var p in Pages)
        {
            p.Document = this;
            foreach (var a in p.Annotations) a.Page = p;
        }
        return this;
    }
}

/// <summary>Short, friendly dates in 12-hour time.</summary>
public static class When
{
    public static string Ago(DateTime d)
    {
        var span = DateTime.Now - d;
        if (span.TotalMinutes < 1) return "Just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min ago";
        if (d.Date == DateTime.Today) return "Today, " + d.ToString("h:mm tt");
        if (d.Date == DateTime.Today.AddDays(-1)) return "Yesterday, " + d.ToString("h:mm tt");
        if (span.TotalDays < 7) return d.ToString("dddd, h:mm tt");
        return d.Year == DateTime.Today.Year ? d.ToString("MMM d") : d.ToString("MMM d, yyyy");
    }

    public static string Full(DateTime d) => d.ToString("MMMM d, yyyy, h:mm tt");
}
