using System.Runtime.InteropServices;

namespace PaperHawk.Services;

/// <summary>One structure element made by autotagging: its type (P, H1, H2, Figure) and its marked content IDs.</summary>
public sealed record AutoTag(string Type, List<int> Mcids, string Alt = "");

public sealed partial class PdfFile
{
    private const int ObjPath = 2;

    /// <summary>
    /// First half of autotagging: marks every paragraph's text objects and every picture on each page with a marked
    /// content ID, and drawings as artifacts. Returns the new PDF and, for each page, the structure elements to add
    /// (see <see cref="PdfOps.AddStructure"/>). Headings are paragraphs clearly bigger than the body text.
    /// </summary>
    public static (byte[] Bytes, List<(int Page, List<AutoTag> Tags)> Pages) MarkContent(byte[] bytes)
    {
        lock (Gate)
        {
            var (doc, data) = OpenDoc(bytes, null);
            var result = new List<(int, List<AutoTag>)>();
            try
            {
                int count = Native.FPDF_GetPageCount(doc);
                // Body size: the most common paragraph size across the document (by amount of text).
                var sizes = new List<(double Size, int Weight)>();
                var perPage = new List<List<PdfParagraph>>();
                for (int i = 0; i < count; i++)
                {
                    var paras = ReadParagraphs(doc, i);
                    perPage.Add(paras);
                    sizes.AddRange(paras.Select(p => (Math.Round(p.Size), Math.Max(1, p.Text.Length))));
                }
                double body = sizes.Count == 0 ? 11 : sizes.GroupBy(s => s.Size).OrderByDescending(g => g.Sum(x => x.Weight)).First().Key;

                for (int i = 0; i < count; i++)
                {
                    var page = Native.FPDF_LoadPage(doc, i);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        var tags = new List<AutoTag>();
                        int mcid = 0;
                        var used = new HashSet<int>();
                        // Text, paragraph by paragraph, top to bottom.
                        foreach (var p in perPage[i])
                        {
                            string type = p.Size >= body * 1.6 ? "H1" : p.Size >= body * 1.25 || (p.Bold && p.Size >= body * 1.1 && p.Text.Length < 120) ? "H2" : "P";
                            var ids = new List<int>();
                            foreach (int index in p.Objects)
                            {
                                var obj = Native.FPDFPage_GetObject(page, index);
                                if (obj == IntPtr.Zero || !used.Add(index) || Native.FPDFPageObj_CountMarks(obj) > 0) continue;
                                var mark = Native.FPDFPageObj_AddMark(obj, type);
                                if (mark == IntPtr.Zero || Native.FPDFPageObjMark_SetIntParam(doc, obj, mark, "MCID", mcid) == 0) continue;
                                ids.Add(mcid++);
                            }
                            if (ids.Count > 0) tags.Add(new AutoTag(type, ids));
                        }
                        // Pictures become figures (they need alt text); drawings and everything else become artifacts.
                        int n = Native.FPDFPage_CountObjects(page);
                        var figures = new List<(double Top, AutoTag Tag)>();
                        for (int k = 0; k < n; k++)
                        {
                            if (used.Contains(k)) continue;
                            var obj = Native.FPDFPage_GetObject(page, k);
                            if (obj == IntPtr.Zero || Native.FPDFPageObj_CountMarks(obj) > 0) continue;
                            int type = Native.FPDFPageObj_GetType(obj);
                            if (type == ObjImage && Native.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t) != 0 && r - l > 16 && t - b > 16)
                            {
                                var mark = Native.FPDFPageObj_AddMark(obj, "Figure");
                                if (mark != IntPtr.Zero && Native.FPDFPageObjMark_SetIntParam(doc, obj, mark, "MCID", mcid) != 0)
                                    figures.Add((-t, new AutoTag("Figure", [mcid++])));
                            }
                            else if (type != ObjText)
                            {
                                Native.FPDFPageObj_AddMark(obj, "Artifact");
                            }
                        }
                        tags.AddRange(figures.OrderBy(f => f.Top).Select(f => f.Tag));
                        if (Native.FPDFPage_GenerateContent(page) == 0) throw new InvalidOperationException($"Couldn't tag page {i + 1}.");
                        result.Add((i, tags));
                    }
                    finally { Native.FPDF_ClosePage(page); }
                }
                return (SaveCopy(doc, Native.FPDF_NO_INCREMENTAL), result);
            }
            finally { CloseDoc(doc, data); }
        }
    }

    private static partial class Native
    {
        [DllImport(Dll)] public static extern int FPDFPageObj_CountMarks(IntPtr obj);
        [DllImport(Dll, CharSet = CharSet.Ansi, BestFitMapping = false)] public static extern IntPtr FPDFPageObj_AddMark(IntPtr obj, string name);
        [DllImport(Dll, CharSet = CharSet.Ansi, BestFitMapping = false)] public static extern int FPDFPageObjMark_SetIntParam(IntPtr doc, IntPtr obj, IntPtr mark, string key, int value);
    }
}
