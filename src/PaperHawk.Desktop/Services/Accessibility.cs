using System.Globalization;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfDoc = PdfSharp.Pdf.PdfDocument;

namespace PaperHawk.Services;

public enum CheckState { Passed, Failed, Manual }

/// <summary>One accessibility check: what it looks for, how it went and what fixes it.</summary>
public sealed record AccessCheck(string Id, string Title, string Detail, CheckState State, string? Fix = null);

/// <summary>What the accessibility check needs to know about a PDF's structure.</summary>
public sealed record AccessInfo(string Title, string Language, bool DisplayTitle, bool Marked, bool HasStructure, int PagesWithAnnotsNoTabs,
    int Fields, int FieldsWithoutTooltip, int Bookmarks, int Figures, int FiguresWithoutAlt, int Pages);

/// <summary>
/// The accessibility check (modeled on Acrobat's): document title, language, tags, alternate text, real text,
/// form field descriptions, tab order and bookmarks, with fixes for each, including autotagging.
/// </summary>
public static class Accessibility
{
    public static readonly (string Tag, string Name)[] Languages =
    [
        ("en-US", "English (United States)"), ("en-GB", "English (United Kingdom)"), ("es-ES", "Spanish"), ("fr-FR", "French"),
        ("de-DE", "German"), ("it-IT", "Italian"), ("pt-BR", "Portuguese (Brazil)"), ("nl-NL", "Dutch"), ("pl-PL", "Polish"),
        ("ja-JP", "Japanese"), ("zh-CN", "Chinese (Simplified)"), ("ko-KR", "Korean"), ("ar-SA", "Arabic"), ("ru-RU", "Russian"),
    ];

    public static List<AccessCheck> Run(byte[] bytes, PdfFile file)
    {
        var info = PdfOps.ReadAccessInfo(bytes);
        var list = new List<AccessCheck>();
        list.Add(info.Title.Trim().Length > 0
            ? new("title", "Document title", $"The title is “{info.Title}”.", CheckState.Passed)
            : new("title", "Document title", "The PDF has no title, so screen readers announce its file name instead.", CheckState.Failed, "Add a title"));
        list.Add(info.DisplayTitle
            ? new("showtitle", "Title shown in the window", "PDF apps show the title, not the file name.", CheckState.Passed)
            : new("showtitle", "Title shown in the window", "PDF apps show the file name in their title bar instead of the document title.", CheckState.Failed, "Show the title"));
        list.Add(info.Language.Length > 0
            ? new("language", "Document language", $"The language is set ({info.Language}), so screen readers pronounce it correctly.", CheckState.Passed)
            : new("language", "Document language", "No language is set, so screen readers may read it with the wrong pronunciation.", CheckState.Failed, "Set the language"));
        list.Add(info.Marked && info.HasStructure
            ? new("tags", "Tagged PDF", "The PDF is tagged: headings, paragraphs and pictures are marked for screen readers.", CheckState.Passed)
            : new("tags", "Tagged PDF", "The PDF isn't tagged, so screen readers can't tell headings, paragraphs and pictures apart or follow the reading order.", CheckState.Failed, "Add tags"));
        int scanned = Enumerable.Range(0, file.PageCount).Count(i => { try { return !file.HasText(i); } catch { return false; } });
        list.Add(scanned == 0
            ? new("text", "Real text (not pictures of text)", "Every page has text that screen readers can read.", CheckState.Passed)
            : new("text", "Real text (not pictures of text)", $"{Plural(scanned, "page is a picture", "pages are pictures")} of text (scanned), which screen readers can't read.", CheckState.Failed, "Recognize the text"));
        if (info.HasStructure)
            list.Add(info.FiguresWithoutAlt == 0
                ? new("alt", "Alternate text for pictures", info.Figures == 0 ? "No pictures are tagged." : $"All {Plural(info.Figures, "picture has", "pictures have")} a description.", CheckState.Passed)
                : new("alt", "Alternate text for pictures", $"{Plural(info.FiguresWithoutAlt, "picture has", "pictures have")} no description for screen readers.", CheckState.Failed, "Describe pictures"));
        else
            list.Add(new("alt", "Alternate text for pictures", "Tag the PDF first; then each picture can get a description.", CheckState.Manual));
        if (info.Fields > 0)
            list.Add(info.FieldsWithoutTooltip == 0
                ? new("fields", "Form field descriptions", "Every form field has a description (tooltip).", CheckState.Passed)
                : new("fields", "Form field descriptions", $"{Plural(info.FieldsWithoutTooltip, "form field has", "form fields have")} no description, so screen readers only read its internal name.", CheckState.Failed, "Add descriptions"));
        list.Add(info.PagesWithAnnotsNoTabs == 0
            ? new("taborder", "Tab order", "Tabbing through links, fields and comments follows the document's structure.", CheckState.Passed)
            : new("taborder", "Tab order", $"On {Plural(info.PagesWithAnnotsNoTabs, "page", "pages")}, the Tab key may jump around links and fields out of order.", CheckState.Failed, "Fix the tab order"));
        if (info.Pages > 20)
            list.Add(info.Bookmarks > 0
                ? new("bookmarks", "Bookmarks", $"{Plural(info.Bookmarks, "bookmark helps", "bookmarks help")} people find their way through this long document.", CheckState.Passed)
                : new("bookmarks", "Bookmarks", "Documents over 20 pages should have bookmarks so people can move around them.", CheckState.Failed, "Add bookmarks from headings"));
        list.Add(new("contrast", "Color contrast", "Check that text stands out clearly from its background (a contrast of at least 4.5 to 1).", CheckState.Manual));
        list.Add(new("order", "Reading order", "Check the order in the Accessibility tags panel matches how the page should be read, especially with columns.", CheckState.Manual));
        return list;
    }

    private static string Plural(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    /// <summary>Autotags a PDF: marks its content and adds the structure tree, with the language set.</summary>
    public static byte[] AutoTag(byte[] bytes, string language)
    {
        var (marked, pages) = PdfFile.MarkContent(bytes);
        return PdfOps.AddStructure(marked, pages, language);
    }

    /// <summary>Bookmarks from headings: big or bold short paragraphs.</summary>
    public static List<(string Title, int Page, int Level)> HeadingsFor(byte[] bytes, int pageCount)
    {
        var all = new List<(PdfParagraph P, int Page)>();
        for (int i = 0; i < pageCount; i++) foreach (var p in PdfFile.Paragraphs(bytes, i)) all.Add((p, i));
        if (all.Count == 0) return [];
        double body = all.GroupBy(x => Math.Round(x.P.Size)).OrderByDescending(g => g.Sum(x => x.P.Text.Length)).First().Key;
        var result = new List<(string, int, int)>();
        foreach (var (p, page) in all)
        {
            var text = p.Text.Trim();
            if (text.Length < 2 || text.Length > 120) continue;
            if (p.Size >= body * 1.6) result.Add((text, page, 0));
            else if (p.Size >= body * 1.25) result.Add((text, page, 1));
        }
        return result;
    }
}

public static partial class PdfOps
{
    public static AccessInfo ReadAccessInfo(byte[] bytes)
    {
        var doc = Open(bytes, PdfDocumentOpenMode.Import);
        var catalog = doc.Internals.Catalog;
        string lang = GS(catalog, "/Lang");
        bool displayTitle = catalog.Elements.GetDictionary("/ViewerPreferences") is { } vp && vp.Elements.ContainsKey("/DisplayDocTitle") && vp.Elements.GetBoolean("/DisplayDocTitle");
        bool marked = catalog.Elements.GetDictionary("/MarkInfo") is { } mi && mi.Elements.ContainsKey("/Marked") && mi.Elements.GetBoolean("/Marked");
        var root = catalog.Elements.GetDictionary("/StructTreeRoot");
        int noTabs = 0;
        foreach (var page in doc.Pages)
        {
            var annots = page.Elements.GetArray("/Annots");
            if (annots != null && annots.Elements.Count > 0 && GS(page, "/Tabs") != "/S") noTabs++;
        }
        int fields = 0, noTip = 0;
        WalkFields(doc, (name, field, _, _) => { fields++; if (GS(field, "/TU").Trim().Length == 0) noTip++; });
        int bookmarks = 0;
        try { bookmarks = ReadOutline(bytes).Count; } catch { }
        int figures = 0, noAlt = 0;
        if (root != null)
            foreach (var e in StructElements(root))
                if (GS(e, "/S") == "/Figure") { figures++; if (GS(e, "/Alt").Trim().Length == 0 && GS(e, "/ActualText").Trim().Length == 0) noAlt++; }
        return new AccessInfo(doc.Info.Title ?? "", lang, displayTitle, marked, root != null, noTabs, fields, noTip, bookmarks, figures, noAlt, doc.PageCount);
    }

    /// <summary>Every structure element, depth first (in reading order).</summary>
    private static IEnumerable<PdfDictionary> StructElements(PdfDictionary root)
    {
        var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<PdfItem>();
        void PushKids(PdfDictionary d)
        {
            var k = d.Elements["/K"];
            if (k is PdfArray arr) for (int i = arr.Elements.Count - 1; i >= 0; i--) stack.Push(arr.Elements[i]);
            else if (k != null) stack.Push(k);
        }
        PushKids(root);
        int guard = 0;
        while (stack.Count > 0 && guard++ < 200_000)
        {
            var item = stack.Pop();
            var d = Resolve(item);
            if (d == null || !seen.Add(d)) continue;
            if (GS(d, "/Type") is "/MCR" or "/OBJR") continue;
            yield return d;
            PushKids(d);
        }
    }

    /// <summary>Second half of autotagging: the structure tree for the marked content, the parent tree that links
    /// content back to it, "marked" and the language.</summary>
    public static byte[] AddStructure(byte[] bytes, List<(int Page, List<AutoTag> Tags)> pages, string language)
    {
        var doc = Open(bytes);
        var catalog = doc.Internals.Catalog;
        var root = new PdfDictionary(doc);
        root.Elements.SetName("/Type", "/StructTreeRoot");
        doc.Internals.AddObject(root);
        var document = new PdfDictionary(doc);
        document.Elements.SetName("/Type", "/StructElem");
        document.Elements.SetName("/S", "/Document");
        document.Elements["/P"] = root.Reference;
        doc.Internals.AddObject(document);
        var kids = new PdfArray(doc);
        var nums = new PdfArray(doc);
        int key = 0;
        foreach (var (pageIndex, tags) in pages.OrderBy(p => p.Page))
        {
            if (tags.Count == 0) continue;
            var page = doc.Pages[pageIndex];
            int max = tags.SelectMany(t => t.Mcids).DefaultIfEmpty(-1).Max();
            var parents = new PdfItem[max + 1];
            foreach (var t in tags)
            {
                var e = new PdfDictionary(doc);
                e.Elements.SetName("/Type", "/StructElem");
                e.Elements.SetName("/S", "/" + t.Type);
                e.Elements["/P"] = document.Reference;
                e.Elements["/Pg"] = page.Reference;
                if (t.Mcids.Count == 1) e.Elements.SetInteger("/K", t.Mcids[0]);
                else
                {
                    var k = new PdfArray(doc);
                    foreach (var id in t.Mcids) k.Elements.Add(new PdfInteger(id));
                    e.Elements["/K"] = k;
                }
                if (t.Alt.Length > 0) e.Elements["/Alt"] = Str(t.Alt);
                doc.Internals.AddObject(e);
                kids.Elements.Add(e.Reference!);
                foreach (var id in t.Mcids) parents[id] = e.Reference!;
            }
            var arr = new PdfArray(doc);
            foreach (var p in parents) arr.Elements.Add(p ?? PdfNull.Value);
            doc.Internals.AddObject(arr);
            page.Elements.SetInteger("/StructParents", key);
            nums.Elements.Add(new PdfInteger(key));
            nums.Elements.Add(arr.Reference!);
            key++;
            if (page.Elements.GetArray("/Annots") is { Elements.Count: > 0 }) page.Elements.SetName("/Tabs", "/S");
        }
        document.Elements["/K"] = kids;
        root.Elements["/K"] = document.Reference;
        var tree = new PdfDictionary(doc);
        tree.Elements["/Nums"] = nums;
        root.Elements["/ParentTree"] = tree;
        root.Elements.SetInteger("/ParentTreeNextKey", key);
        catalog.Elements["/StructTreeRoot"] = root.Reference;
        var markInfo = new PdfDictionary(doc);
        markInfo.Elements.SetBoolean("/Marked", true);
        catalog.Elements["/MarkInfo"] = markInfo;
        if (GS(catalog, "/Lang").Length == 0 && language.Length > 0) catalog.Elements["/Lang"] = Str(language);
        return Save(doc);
    }

    public static byte[] SetLanguage(byte[] bytes, string language)
    {
        var doc = Open(bytes);
        doc.Internals.Catalog.Elements["/Lang"] = Str(language);
        return Save(doc);
    }

    public static byte[] SetDisplayTitle(byte[] bytes, bool on = true)
    {
        var doc = Open(bytes);
        var catalog = doc.Internals.Catalog;
        var vp = catalog.Elements.GetDictionary("/ViewerPreferences");
        if (vp == null) { vp = new PdfDictionary(doc); catalog.Elements["/ViewerPreferences"] = vp; }
        vp.Elements.SetBoolean("/DisplayDocTitle", on);
        return Save(doc);
    }

    /// <summary>Makes Tab follow the document structure on every page with links, fields or comments.</summary>
    public static byte[] SetTabOrder(byte[] bytes)
    {
        var doc = Open(bytes);
        foreach (var page in doc.Pages)
            if (page.Elements.GetArray("/Annots") is { Elements.Count: > 0 }) page.Elements.SetName("/Tabs", "/S");
        return Save(doc);
    }

    /// <summary>Pictures tagged as figures, in reading order, with their descriptions.</summary>
    public static List<(int Index, int Page, string Alt)> ReadFigures(byte[] bytes)
    {
        var doc = Open(bytes, PdfDocumentOpenMode.Import);
        var root = doc.Internals.Catalog.Elements.GetDictionary("/StructTreeRoot");
        var list = new List<(int, int, string)>();
        if (root == null) return list;
        int i = 0;
        foreach (var e in StructElements(root))
        {
            if (GS(e, "/S") != "/Figure") continue;
            int page = -1;
            if (e.Elements["/Pg"] is PdfReference pr) for (int p = 0; p < doc.PageCount; p++) if (ReferenceEquals(doc.Pages[p], pr.Value)) { page = p; break; }
            list.Add((i++, page, GS(e, "/Alt")));
        }
        return list;
    }

    public static byte[] SetFigureAlt(byte[] bytes, IReadOnlyDictionary<int, string> alts)
    {
        var doc = Open(bytes);
        var root = doc.Internals.Catalog.Elements.GetDictionary("/StructTreeRoot") ?? throw new InvalidOperationException("Tag the PDF first.");
        int i = 0;
        foreach (var e in StructElements(root).ToList())
        {
            if (GS(e, "/S") != "/Figure") continue;
            if (alts.TryGetValue(i, out var alt)) e.Elements["/Alt"] = Str(alt.Trim());
            i++;
        }
        return Save(doc);
    }

    /// <summary>Replaces the bookmarks with the given ones (0-based pages, level 0 or 1).</summary>
    public static byte[] SetBookmarks(byte[] bytes, IReadOnlyList<(string Title, int Page, int Level)> items)
    {
        var doc = Open(bytes);
        doc.Outlines.Clear();
        PdfOutline? parent = null;
        foreach (var (title, page, level) in items)
        {
            if (page < 0 || page >= doc.PageCount) continue;
            if (level == 0 || parent == null) parent = doc.Outlines.Add(title, doc.Pages[page]);
            else parent.Outlines.Add(title, doc.Pages[page]);
        }
        return Save(doc);
    }

    /// <summary>A readable description from a field name ("first_name" → "First name").</summary>
    public static string Humanize(string name)
    {
        var last = name.Split('.').Last().Replace('_', ' ').Replace('-', ' ');
        last = System.Text.RegularExpressions.Regex.Replace(last, "(?<=[a-z])(?=[A-Z])", " ").Trim();
        if (last.Length == 0) return "Field";
        return char.ToUpper(last[0], CultureInfo.CurrentCulture) + last[1..].ToLower(CultureInfo.CurrentCulture);
    }
}
