using System.Windows;

namespace PaperHawk.Services;

public sealed partial class PdfFile
{
    /// <summary>Thin horizontal lines and small squares drawn on a page (page units as shown): where form fields
    /// usually go.</summary>
    public static (List<Rect> Lines, List<Rect> Boxes) Shapes(byte[] bytes, int pageIndex)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            var lines = new List<Rect>();
            var boxes = new List<Rect>();
            try
            {
                var page = Native.FPDF_LoadPage(doc, pageIndex);
                if (page == IntPtr.Zero) return (lines, boxes);
                try
                {
                    int n = Native.FPDFPage_CountObjects(page);
                    for (int i = 0; i < n; i++)
                    {
                        var obj = Native.FPDFPage_GetObject(page, i);
                        if (obj == IntPtr.Zero || Native.FPDFPageObj_GetType(obj) != ObjPath) continue;
                        if (Native.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t) == 0) continue;
                        var shown = Shown(page, l, b, r, t);
                        double w = shown.Width / UnitsPerPoint, h = shown.Height / UnitsPerPoint;
                        if (h < 2.5 && w > 40) lines.Add(shown);
                        else if (w >= 7 && w <= 22 && h >= 7 && h <= 22 && Math.Abs(w - h) < 3) boxes.Add(shown);
                    }
                }
                finally { Native.FPDF_ClosePage(page); }
            }
            finally { CloseDoc(doc, data); }
            return (lines, boxes);
        }
    }
}

/// <summary>Finds where form fields belong on pages: blank lines (drawn or typed as underscores) become text fields,
/// small squares become check boxes, and lines labeled "Signature" become signature fields. Each field is named from
/// its label.</summary>
public static class FormDetect
{
    public static List<NewField> Detect(byte[] bytes, PdfFile file, IReadOnlyCollection<FormField> existing)
    {
        var result = new List<NewField>();
        var names = existing.Select(f => f.Name).ToList();
        for (int p = 0; p < file.PageCount; p++)
        {
            var chars = file.Characters(p);
            var words = Words(chars);
            var taken = existing.Where(f => f.Page == p).Select(f => f.Area).ToList();
            var (lines, boxes) = PdfFile.Shapes(bytes, p);
            // Underscore runs typed as text.
            foreach (var run in UnderscoreRuns(chars)) lines.Add(new Rect(run.Left, run.Bottom - 1, run.Width, 1));

            foreach (var line in lines.OrderBy(l => l.Top).ThenBy(l => l.Left))
            {
                double height = 18 * PdfFile.UnitsPerPoint;
                var area = new Rect(line.Left, line.Top - height, line.Width, height);
                if (Overlaps(area, taken) || words.Any(w => Inside(w.Box, area) && !w.Text.All(c => c == '_'))) continue;
                string label = LabelLeft(words, area) ?? LabelBelow(words, line) ?? "Text";
                var kind = label.Contains("sign", StringComparison.OrdinalIgnoreCase) ? FieldKind.Signature : FieldKind.Text;
                if (kind == FieldKind.Signature) area = new Rect(area.X, area.Y - height * 0.6, area.Width, height * 1.6);
                string name = PdfOps.UniqueName(names, Clean(label));
                names.Add(name);
                taken.Add(area);
                result.Add(new NewField { Kind = kind, Name = name, Page = p, Area = area, Tooltip = Clean(label) });
            }
            foreach (var box in boxes.OrderBy(b => b.Top).ThenBy(b => b.Left))
            {
                if (Overlaps(box, taken)) continue;
                string label = LabelRight(words, box) ?? LabelLeft(words, box) ?? "Check box";
                string name = PdfOps.UniqueName(names, Clean(label));
                names.Add(name);
                taken.Add(box);
                result.Add(new NewField { Kind = FieldKind.CheckBox, Name = name, Page = p, Area = box, Tooltip = Clean(label) });
            }
        }
        return result;
    }

    private sealed record Word(string Text, Rect Box);

    private static List<Word> Words(PdfChar[] chars)
    {
        var words = new List<Word>();
        int i = 0;
        while (i < chars.Length)
        {
            while (i < chars.Length && char.IsWhiteSpace(chars[i].C)) i++;
            int s = i;
            while (i < chars.Length && !char.IsWhiteSpace(chars[i].C)) i++;
            if (i <= s) continue;
            var box = Rect.Empty;
            for (int k = s; k < i; k++) if (chars[k].Box.Width > 0) box.Union(chars[k].Box);
            if (!box.IsEmpty) words.Add(new Word(new string(chars[s..i].Select(c => c.C).ToArray()), box));
        }
        return words;
    }

    private static List<Rect> UnderscoreRuns(PdfChar[] chars)
    {
        var runs = new List<Rect>();
        int i = 0;
        while (i < chars.Length)
        {
            if (chars[i].C != '_') { i++; continue; }
            int s = i;
            while (i < chars.Length && chars[i].C == '_') i++;
            if (i - s < 4) continue;
            var box = Rect.Empty;
            for (int k = s; k < i; k++) if (chars[k].Box.Width > 0) box.Union(chars[k].Box);
            if (!box.IsEmpty) runs.Add(box);
        }
        return runs;
    }

    private static bool Inside(Rect word, Rect area)
    {
        var i = Rect.Intersect(word, area);
        return !i.IsEmpty && i.Width * i.Height > word.Width * word.Height * 0.4;
    }

    private static bool Overlaps(Rect r, List<Rect> taken) => taken.Any(t => { var i = Rect.Intersect(t, r); return !i.IsEmpty && i.Width * i.Height > Math.Min(t.Width * t.Height, r.Width * r.Height) * 0.3; });

    /// <summary>Up to four words just left of the field on the same line ("Phone number:").</summary>
    private static string? LabelLeft(List<Word> words, Rect field)
    {
        double mid = field.Bottom - field.Height * 0.35;
        var near = words.Where(w => w.Box.Right <= field.Left + 4 && field.Left - w.Box.Right < 220 && mid > w.Box.Top - 6 && mid < w.Box.Bottom + 8 && !w.Text.All(c => c == '_'))
            .OrderByDescending(w => w.Box.Right).Take(4).Reverse().ToList();
        if (near.Count == 0) return null;
        // Only the words after the last gap wider than a few spaces.
        var keep = new List<Word> { near[^1] };
        for (int i = near.Count - 2; i >= 0; i--)
        {
            if (keep[0].Box.Left - near[i].Box.Right > near[i].Box.Height * 1.5) break;
            keep.Insert(0, near[i]);
        }
        return string.Join(" ", keep.Select(w => w.Text));
    }

    private static string? LabelBelow(List<Word> words, Rect line)
    {
        var below = words.Where(w => w.Box.Top >= line.Bottom - 2 && w.Box.Top - line.Bottom < 24 && w.Box.Left < line.Right && w.Box.Right > line.Left)
            .OrderBy(w => w.Box.Top).ThenBy(w => w.Box.Left).Take(3).ToList();
        return below.Count == 0 ? null : string.Join(" ", below.Select(w => w.Text));
    }

    private static string? LabelRight(List<Word> words, Rect box)
    {
        double mid = box.Top + box.Height / 2;
        var right = words.Where(w => w.Box.Left >= box.Right - 2 && w.Box.Left - box.Right < 200 && mid > w.Box.Top - 4 && mid < w.Box.Bottom + 4)
            .OrderBy(w => w.Box.Left).Take(3).ToList();
        if (right.Count == 0 || right[0].Box.Left - box.Right > 40) return null;
        var keep = new List<Word> { right[0] };
        for (int i = 1; i < right.Count; i++)
        {
            if (right[i].Box.Left - keep[^1].Box.Right > right[i].Box.Height * 1.2) break;
            keep.Add(right[i]);
        }
        return string.Join(" ", keep.Select(w => w.Text));
    }

    private static string Clean(string label)
    {
        var s = label.Trim().TrimEnd(':', '.', '*', '_', ' ').Replace('_', ' ').Trim();
        return s.Length == 0 ? "Field" : s.Length > 40 ? s[..40].Trim() : s;
    }
}
