using System.Windows;

namespace PaperHawk.Services;

/// <summary>A word on a page and where it is (page units as shown).</summary>
public sealed record CompareWord(int Page, string Text, Rect Box);

public enum ChangeKind { Inserted, Deleted, Replaced }

/// <summary>One difference between two versions: words taken out of the old one and/or put into the new one.</summary>
public sealed record CompareChange(ChangeKind Kind, IReadOnlyList<CompareWord> Old, IReadOnlyList<CompareWord> New)
{
    public string OldText => string.Join(" ", Old.Select(w => w.Text));
    public string NewText => string.Join(" ", New.Select(w => w.Text));
    public int OldPage => Old.Count > 0 ? Old[0].Page : -1;
    public int NewPage => New.Count > 0 ? New[0].Page : -1;
}

public sealed record CompareResult(IReadOnlyList<CompareChange> Changes, int OldPages, int NewPages, int OldWords, int NewWords)
{
    public int Inserted => Changes.Count(c => c.Kind == ChangeKind.Inserted);
    public int Deleted => Changes.Count(c => c.Kind == ChangeKind.Deleted);
    public int Replaced => Changes.Count(c => c.Kind == ChangeKind.Replaced);
    public bool Same => Changes.Count == 0;
}

/// <summary>
/// Compares two PDFs: the text word by word (lines first, then the words inside changed lines, both with Myers' diff),
/// and pages picture by picture for scans and drawings.
/// </summary>
public static class PdfCompare
{
    /// <summary>The document's words in reading order.</summary>
    public static List<CompareWord> Words(PdfFile file)
    {
        var words = new List<CompareWord>();
        for (int p = 0; p < file.PageCount; p++)
        {
            var chars = file.Characters(p);
            int i = 0;
            while (i < chars.Length)
            {
                while (i < chars.Length && char.IsWhiteSpace(chars[i].C)) i++;
                int start = i;
                while (i < chars.Length && !char.IsWhiteSpace(chars[i].C)) i++;
                if (i <= start) continue;
                var box = Rect.Empty;
                for (int k = start; k < i; k++) if (chars[k].Box.Width > 0) box.Union(chars[k].Box);
                words.Add(new CompareWord(p, new string(chars[start..i].Select(c => c.C).ToArray()), box));
            }
        }
        return words;
    }

    public static CompareResult Compare(PdfFile oldFile, PdfFile newFile)
    {
        var a = Words(oldFile);
        var b = Words(newFile);
        var changes = new List<CompareChange>();
        // Lines: words between big jumps down the page, compared as whole lines first (fast for long documents).
        var la = Lines(a);
        var lb = Lines(b);
        var lineOps = Diff(la.Select(l => l.Key).ToList(), lb.Select(l => l.Key).ToList());
        int ia = 0, ib = 0;
        int k = 0;
        while (k < lineOps.Count)
        {
            if (lineOps[k] == Op.Same) { ia++; ib++; k++; continue; }
            // A run of changed lines: compare the words inside them.
            int ra = 0, rb = 0;
            while (k < lineOps.Count && lineOps[k] != Op.Same)
            {
                if (lineOps[k] == Op.Delete) ra++; else rb++;
                k++;
            }
            var wa = la.Skip(ia).Take(ra).SelectMany(l => l.Words).ToList();
            var wb = lb.Skip(ib).Take(rb).SelectMany(l => l.Words).ToList();
            changes.AddRange(WordChanges(wa, wb));
            ia += ra; ib += rb;
        }
        return new CompareResult(changes, oldFile.PageCount, newFile.PageCount, a.Count, b.Count);
    }

    private static List<(string Key, List<CompareWord> Words)> Lines(List<CompareWord> words)
    {
        var lines = new List<(string, List<CompareWord>)>();
        var current = new List<CompareWord>();
        for (int i = 0; i < words.Count; i++)
        {
            if (current.Count > 0)
            {
                var prev = current[^1];
                bool newLine = words[i].Page != prev.Page || words[i].Box.Top > prev.Box.Bottom - prev.Box.Height * 0.3 || words[i].Box.Right < prev.Box.Left;
                if (newLine) { lines.Add((Key(current), current)); current = []; }
            }
            current.Add(words[i]);
        }
        if (current.Count > 0) lines.Add((Key(current), current));
        return lines;
    }

    private static string Key(List<CompareWord> line) => string.Join(" ", line.Select(w => w.Text));

    private static IEnumerable<CompareChange> WordChanges(List<CompareWord> a, List<CompareWord> b)
    {
        var ops = Diff(a.Select(w => w.Text).ToList(), b.Select(w => w.Text).ToList());
        int i = 0, j = 0, k = 0;
        while (k < ops.Count)
        {
            if (ops[k] == Op.Same) { i++; j++; k++; continue; }
            var del = new List<CompareWord>();
            var ins = new List<CompareWord>();
            while (k < ops.Count && ops[k] != Op.Same)
            {
                if (ops[k] == Op.Delete) del.Add(a[i++]); else ins.Add(b[j++]);
                k++;
            }
            var kind = del.Count > 0 && ins.Count > 0 ? ChangeKind.Replaced : del.Count > 0 ? ChangeKind.Deleted : ChangeKind.Inserted;
            yield return new CompareChange(kind, del, ins);
        }
    }

    public enum Op : byte { Same, Delete, Insert }

    /// <summary>Myers' O((N+M)D) difference: the shortest list of keeps, deletes and inserts turning a into b. Very large
    /// differences fall back to "delete everything, insert everything" for the rest.</summary>
    public static List<Op> Diff(IReadOnlyList<string> a, IReadOnlyList<string> b, int maxD = 4000)
    {
        int n = a.Count, m = b.Count;
        // Trim the common start and end (most edits are small).
        int pre = 0;
        while (pre < n && pre < m && a[pre] == b[pre]) pre++;
        int suf = 0;
        while (suf < n - pre && suf < m - pre && a[n - 1 - suf] == b[m - 1 - suf]) suf++;
        var result = new List<Op>(n + m);
        result.AddRange(Enumerable.Repeat(Op.Same, pre));
        var ca = a.Skip(pre).Take(n - pre - suf).ToList();
        var cb = b.Skip(pre).Take(m - pre - suf).ToList();
        result.AddRange(Core(ca, cb, maxD));
        result.AddRange(Enumerable.Repeat(Op.Same, suf));
        return result;
    }

    private static List<Op> Core(List<string> a, List<string> b, int maxD)
    {
        int n = a.Count, m = b.Count;
        if (n == 0) return Enumerable.Repeat(Op.Insert, m).ToList();
        if (m == 0) return Enumerable.Repeat(Op.Delete, n).ToList();
        int max = n + m;
        int offset = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        int found = -1;
        for (int d = 0; d <= Math.Min(max, maxD); d++)
        {
            trace.Add((int[])v.Clone());
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a[x] == b[y]) { x++; y++; }
                v[offset + k] = x;
                if (x >= n && y >= m) { found = d; break; }
            }
            if (found >= 0) break;
            // Keep memory in check for long, very different inputs.
            if ((long)trace.Count * v.Length > 60_000_000) break;
        }
        if (found < 0) return [.. Enumerable.Repeat(Op.Delete, n), .. Enumerable.Repeat(Op.Insert, m)];
        // Walk back through the saved states.
        var ops = new List<Op>();
        int cx = n, cy = m;
        for (int d = found; d > 0; d--)
        {
            var pv = trace[d];
            int k = cx - cy;
            int prevK = k == -d || (k != d && pv[offset + k - 1] < pv[offset + k + 1]) ? k + 1 : k - 1;
            int px = pv[offset + prevK];
            int py = px - prevK;
            while (cx > px && cy > py) { ops.Add(Op.Same); cx--; cy--; }
            if (cx == px) ops.Add(Op.Insert); else ops.Add(Op.Delete);
            cx = px; cy = py;
        }
        while (cx > 0 && cy > 0) { ops.Add(Op.Same); cx--; cy--; }
        ops.Reverse();
        return ops;
    }

    /// <summary>Areas (page units, on the new page) where two pages look different, in cells about 12 points square.</summary>
    public static List<Rect> VisualDifferences(PdfFile oldFile, int oldPage, PdfFile newFile, int newPage)
    {
        const double scale = 1.0;
        var (pa, wa, ha) = oldFile.RenderPixels(oldPage, scale);
        var (pb, wb, hb) = newFile.RenderPixels(newPage, scale);
        int w = Math.Min(wa, wb), h = Math.Min(ha, hb);
        const int cell = 12;
        var cells = new List<Rect>();
        for (int cy = 0; cy < h; cy += cell)
            for (int cx = 0; cx < w; cx += cell)
            {
                int diff = 0;
                for (int y = cy; y < Math.Min(h, cy + cell); y++)
                    for (int x = cx; x < Math.Min(w, cx + cell); x++)
                    {
                        int oa = (y * wa + x) * 4, ob = (y * wb + x) * 4;
                        int d = Math.Abs(pa[oa] - pb[ob]) + Math.Abs(pa[oa + 1] - pb[ob + 1]) + Math.Abs(pa[oa + 2] - pb[ob + 2]);
                        if (d > 90) diff++;
                    }
                if (diff >= 3) cells.Add(new Rect(cx * PdfFile.UnitsPerPoint / scale, cy * PdfFile.UnitsPerPoint / scale, cell * PdfFile.UnitsPerPoint / scale, cell * PdfFile.UnitsPerPoint / scale));
            }
        // Larger page: the extra part counts as different.
        if (wb > wa) cells.Add(new Rect(wa * PdfFile.UnitsPerPoint, 0, (wb - wa) * PdfFile.UnitsPerPoint, hb * PdfFile.UnitsPerPoint));
        if (hb > ha) cells.Add(new Rect(0, ha * PdfFile.UnitsPerPoint, wb * PdfFile.UnitsPerPoint, (hb - ha) * PdfFile.UnitsPerPoint));
        return MergeCells(cells);
    }

    private static List<Rect> MergeCells(List<Rect> cells)
    {
        var merged = new List<Rect>();
        foreach (var c in cells)
        {
            var r = c;
            bool grew = true;
            while (grew)
            {
                grew = false;
                for (int i = merged.Count - 1; i >= 0; i--)
                {
                    var m = merged[i];
                    var inflated = m;
                    inflated.Inflate(2, 2);
                    if (inflated.IntersectsWith(r)) { r.Union(m); merged.RemoveAt(i); grew = true; }
                }
            }
            merged.Add(r);
        }
        return merged;
    }

    /// <summary>The new version with every change marked: added text highlighted green, replaced text highlighted with a
    /// note of what it was, and deletions as notes where the text used to be.</summary>
    public static byte[] MarkedCopy(byte[] newBytes, CompareResult result, string author = "PaperHawk Compare")
    {
        var green = System.Windows.Media.Color.FromRgb(0x7C, 0xD9, 0x92);
        var red = System.Windows.Media.Color.FromRgb(0xE5, 0x48, 0x4D);
        var items = new List<NewAnnotation>();
        foreach (var c in result.Changes)
        {
            if (c.New.Count > 0)
                foreach (var page in c.New.GroupBy(w => w.Page))
                {
                    var rects = Views.ViewerView.MergeLines(page.Where(w => !w.Box.IsEmpty).Select(w => w.Box)).ToArray();
                    if (rects.Length == 0) continue;
                    string text = c.Kind == ChangeKind.Replaced ? $"Changed from: “{Short(c.OldText)}”" : "Added";
                    items.Add(new NewAnnotation { Page = page.Key, Kind = MarkupKind.Highlight, Rects = rects, Author = author, Text = text, Color = green });
                }
            else if (c.Old.Count > 0)
            {
                // Put the note where the deleted text was, on the same page number if the new version has it.
                var spot = c.Old[0].Box;
                int page = Math.Min(c.OldPage, Math.Max(0, result.NewPages - 1));
                items.Add(new NewAnnotation { Page = page, Kind = MarkupKind.Note, Rects = [new Rect(Math.Max(0, spot.X - 14), Math.Max(0, spot.Y - 4), 26, 26)], Author = author, Text = $"Deleted: “{Short(c.OldText)}”", Color = red });
            }
        }
        return items.Count == 0 ? newBytes : PdfOps.AddAnnotations(newBytes, items);
    }

    private static string Short(string s) => s.Length > 300 ? s[..297] + "…" : s;
}
