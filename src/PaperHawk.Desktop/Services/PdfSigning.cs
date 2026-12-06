using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfDoc = PdfSharp.Pdf.PdfDocument;

namespace PaperHawk.Services;

/// <summary>What to sign with and how the signature looks.</summary>
public sealed class SignOptions
{
    public required X509Certificate2 Certificate { get; init; }
    /// <summary>An unsigned signature field to sign; null to add a new signature on <see cref="Page"/>.</summary>
    public string? FieldName { get; init; }
    public int Page { get; init; }
    /// <summary>Where the new signature goes (page units as shown). Empty: an invisible signature.</summary>
    public Rect Area { get; init; } = Rect.Empty;
    public string Reason { get; init; } = "";
    public string Location { get; init; } = "";
    public string ContactInfo { get; init; } = "";
}

/// <summary>A certificate signature found in a PDF, and whether it checks out.</summary>
public sealed record SignatureCheck(string FieldName, int Page, Rect Area, string Signer, string Reason, string Location, DateTime? When,
    bool Intact, bool CoversDocument, bool ChangedAfter, bool Trusted, string Problem, X509Certificate2? Certificate, string SubFilter)
{
    /// <summary>Valid: the signed part is unchanged and nothing but more signatures was added after it.</summary>
    public bool Valid => Intact && !ChangedAfter;
    public string Summary => !Intact ? "Signature is broken: the document was changed in a way that invalidates it."
        : ChangedAfter ? "Signed, but the document was changed after this signature."
        : Trusted ? "Valid signature from a trusted identity."
        : "Valid signature. The signer's identity isn't verified (their certificate isn't one Windows or you trust).";
}

/// <summary>
/// Certificate (digital ID) signatures: signing (PKCS#7 detached, SHA-256) as an incremental update that leaves every
/// earlier byte, and so every earlier signature, untouched; and checking the signatures in a PDF.
/// </summary>
public static class PdfSigning
{
    private const int ContentsBytes = 16384;
    private const string ByteRangePlaceholder = "[0 0000000000 0000000000 0000000000]";

    /// <summary>True when the PDF has at least one certificate signature.</summary>
    public static bool HasSignatures(byte[] bytes) => IndexOf(bytes, Encoding.ASCII.GetBytes("/ByteRange"), 0) >= 0 && IndexOf(bytes, Encoding.ASCII.GetBytes("/Sig"), 0) >= 0;

    // ===== Signing =====

    public static byte[] Sign(byte[] bytes, SignOptions o)
    {
        if (!o.Certificate.HasPrivateKey) throw new InvalidOperationException("This digital ID has no private key on this PC, so it can't sign.");
        var trailer = Trailer.Read(bytes);
        var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
        var writer = new IncrementalWriter(trailer);
        var catalog = doc.Internals.Catalog;

        int fontNum = writer.Allocate();
        writer.Add(fontNum, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        int sigNum = writer.Allocate();
        string name = DisplayName(o.Certificate);

        // The field and widget the signature goes into.
        PdfDictionary? field = null, widget = null;
        int pageIndex = o.Page;
        if (o.FieldName != null)
        {
            (field, widget, pageIndex) = FindSignatureField(doc, o.FieldName);
            if (field.Elements.ContainsKey("/V")) throw new InvalidOperationException("That signature field is already signed.");
        }
        var page = doc.Pages[pageIndex];
        int rotate = ((page.Rotate % 360) + 360) % 360;

        // Appearance.
        double[] rect = [0, 0, 0, 0];
        if (widget != null)
        {
            var r = widget.Elements.GetArray("/Rect");
            if (r != null && r.Elements.Count >= 4) rect = [r.Elements.GetReal(0), r.Elements.GetReal(1), r.Elements.GetReal(2), r.Elements.GetReal(3)];
        }
        else if (!o.Area.IsEmpty)
            rect = PdfOps.ShownToPdfRect(page, o.Area);
        double w = Math.Abs(rect[2] - rect[0]), h = Math.Abs(rect[3] - rect[1]);
        if (rotate % 180 != 0) (w, h) = (h, w);
        int apNum = 0;
        if (w > 1 && h > 1)
        {
            apNum = writer.Allocate();
            string content = Appearance(w, h, name, DateTime.Now, o.Reason);
            double[] m = rotate switch { 90 => [0, 1, -1, 0, 0, 0], 180 => [-1, 0, 0, -1, 0, 0], 270 => [0, -1, 1, 0, 0, 0], _ => [1, 0, 0, 1, 0, 0] };
            writer.AddStream(apNum, $"/Type /XObject /Subtype /Form /BBox [0 0 {PdfOps.N(w)} {PdfOps.N(h)}] /Matrix [{string.Join(" ", m.Select(PdfOps.N))}] /Resources << /Font << /Helv {fontNum} 0 R >> >>", Encoding.Latin1.GetBytes(content));
        }

        // The signature value: placeholders for the byte range and the signature itself.
        var sig = new StringBuilder();
        sig.Append("<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached ");
        sig.Append("/ByteRange ").Append(ByteRangePlaceholder).Append(' ');
        sig.Append("/Contents <").Append('0', ContentsBytes * 2).Append("> ");
        sig.Append("/M ").Append(Hex(PdfDateText(DateTime.Now))).Append(' ');
        sig.Append("/Name ").Append(Hex(name)).Append(' ');
        if (o.Reason.Length > 0) sig.Append("/Reason ").Append(Hex(o.Reason)).Append(' ');
        if (o.Location.Length > 0) sig.Append("/Location ").Append(Hex(o.Location)).Append(' ');
        if (o.ContactInfo.Length > 0) sig.Append("/ContactInfo ").Append(Hex(o.ContactInfo)).Append(' ');
        sig.Append(">>");
        writer.Add(sigNum, sig.ToString());

        string ap = apNum > 0 ? $"/AP << /N {apNum} 0 R >>" : "";
        if (field != null)
        {
            // Sign the existing field: rewrite it (and its widget) with the value and the new look.
            var extra = new Dictionary<string, string> { ["/V"] = $"{sigNum} 0 R" };
            if (ReferenceEquals(field, widget))
            {
                if (apNum > 0) extra["/AP"] = $"<< /N {apNum} 0 R >>";
                writer.Rewrite(field, extra, ["/PH_Made"]);
            }
            else
            {
                writer.Rewrite(field, extra);
                if (widget != null && apNum > 0) writer.Rewrite(widget, new Dictionary<string, string> { ["/AP"] = $"<< /N {apNum} 0 R >>" });
            }
            WriteAcroForm(writer, catalog, newField: null);
        }
        else
        {
            int widgetNum = writer.Allocate();
            string fieldName = UniqueSignatureName(doc);
            var pageRef = page.Reference ?? throw new InvalidOperationException("That page can't be signed.");
            writer.Add(widgetNum, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T {Hex(fieldName)} /V {sigNum} 0 R /F 132 /Rect [{string.Join(" ", rect.Select(PdfOps.N))}] /P {pageRef.ObjectNumber} {pageRef.GenerationNumber} R {ap} >>");
            // Add the widget to the page's annotations.
            var annotsItem = page.Elements["/Annots"];
            if (annotsItem is PdfReference annotsRef && annotsRef.Value is PdfArray annotsArray)
                writer.RewriteArray(annotsArray, annotsRef, $"{widgetNum} 0 R");
            else
                writer.Rewrite(page, new Dictionary<string, string> { ["/Annots"] = AppendToArray(annotsItem as PdfArray, $"{widgetNum} 0 R") });
            WriteAcroForm(writer, catalog, $"{widgetNum} 0 R");
        }

        // Write the update, then fill in the byte range and the signature.
        var (output, sigOffset) = writer.Build(bytes, sigNum);
        int contentsAt = IndexOf(output, Encoding.ASCII.GetBytes("/Contents <"), sigOffset) + "/Contents ".Length;
        int contentsEnd = contentsAt + ContentsBytes * 2 + 2;
        int rangeAt = IndexOf(output, Encoding.ASCII.GetBytes(ByteRangePlaceholder), sigOffset);
        if (contentsAt < sigOffset || rangeAt < 0) throw new InvalidOperationException("Couldn't place the signature.");
        string range = $"[0 {contentsAt} {contentsEnd} {output.Length - contentsEnd}]".PadRight(ByteRangePlaceholder.Length);
        Encoding.ASCII.GetBytes(range).CopyTo(output, rangeAt);

        var signedData = new byte[contentsAt + (output.Length - contentsEnd)];
        Buffer.BlockCopy(output, 0, signedData, 0, contentsAt);
        Buffer.BlockCopy(output, contentsEnd, signedData, contentsAt, output.Length - contentsEnd);
        var cms = new SignedCms(new ContentInfo(signedData), detached: true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, o.Certificate)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), // SHA-256
            IncludeOption = X509IncludeOption.WholeChain,
        };
        signer.SignedAttributes.Add(new Pkcs9SigningTime(DateTime.UtcNow));
        cms.ComputeSignature(signer, silent: false);
        var der = cms.Encode();
        if (der.Length > ContentsBytes) throw new InvalidOperationException("The signature is too large for PaperHawk to embed.");
        var hex = Encoding.ASCII.GetBytes(Convert.ToHexString(der));
        hex.CopyTo(output, contentsAt + 1);
        return output;
    }

    private static void WriteAcroForm(IncrementalWriter writer, PdfDictionary catalog, string? newField)
    {
        var acroItem = catalog.Elements["/AcroForm"];
        if (acroItem is PdfReference acroRef && acroRef.Value is PdfDictionary acro)
        {
            var extra = new Dictionary<string, string> { ["/SigFlags"] = "3" };
            if (newField != null)
            {
                var fieldsItem = acro.Elements["/Fields"];
                if (fieldsItem is PdfReference fr && fr.Value is PdfArray fa) writer.RewriteArray(fa, fr, newField);
                else extra["/Fields"] = AppendToArray(fieldsItem as PdfArray, newField);
            }
            writer.Rewrite(acro, extra);
        }
        else
        {
            // No form yet (or one stored inside the catalog): write a new form object and point the catalog at it.
            int acroNum = writer.Allocate();
            var old = acroItem as PdfDictionary;
            var sb = new StringBuilder("<<");
            if (old != null)
                foreach (var key in old.Elements.Keys)
                    if (key is not "/Fields" and not "/SigFlags") { sb.Append(' ').Append(IncrementalWriter.Name(key)).Append(' '); IncrementalWriter.Write(sb, old.Elements[key], 1); }
            var fields = old?.Elements["/Fields"] as PdfArray;
            sb.Append(" /Fields ").Append(newField != null ? AppendToArray(fields, newField) : fields != null ? IncrementalWriter.Serialize(fields) : "[]");
            sb.Append(" /SigFlags 3 >>");
            writer.Add(acroNum, sb.ToString());
            writer.Rewrite(catalog, new Dictionary<string, string> { ["/AcroForm"] = $"{acroNum} 0 R" });
        }
    }

    private static string AppendToArray(PdfArray? array, string item)
    {
        var sb = new StringBuilder("[");
        if (array != null) foreach (var e in array.Elements) { IncrementalWriter.Write(sb, e, 1); sb.Append(' '); }
        return sb.Append(item).Append(']').ToString();
    }

    private static (PdfDictionary Field, PdfDictionary Widget, int Page) FindSignatureField(PdfDoc doc, string fullName)
    {
        PdfDictionary? field = null, widget = null;
        var acro = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm");
        void Walk(PdfItem item, string parent, int depth)
        {
            if (field != null || depth > 20) return;
            var d = item is PdfReference r ? r.Value as PdfDictionary : item as PdfDictionary;
            if (d == null) return;
            string t = PdfOps.GS(d, "/T");
            string name = t.Length == 0 ? parent : parent.Length > 0 ? parent + "." + t : t;
            var kids = d.Elements.GetArray("/Kids");
            if (kids != null && kids.Elements.Any(k => (k is PdfReference kr ? kr.Value : k) is PdfDictionary kd && kd.Elements.ContainsKey("/T")))
            {
                foreach (var k in kids.Elements) Walk(k, name, depth + 1);
                return;
            }
            if (name != fullName) return;
            field = d;
            widget = kids != null && kids.Elements.Count > 0 ? (kids.Elements[0] is PdfReference wr ? wr.Value as PdfDictionary : kids.Elements[0] as PdfDictionary) : d;
        }
        if (acro?.Elements.GetArray("/Fields") is { } fields) foreach (var f in fields.Elements) Walk(f, "", 0);
        if (field == null || widget == null) throw new InvalidOperationException($"There's no signature field called “{fullName}”.");
        if (field.Reference == null || widget.Reference == null) throw new InvalidOperationException("PaperHawk can't sign this kind of signature field.");
        int page = 0;
        for (int i = 0; i < doc.PageCount; i++)
        {
            var annots = doc.Pages[i].Elements.GetArray("/Annots");
            if (annots != null && annots.Elements.Any(a => a is PdfReference ar && ReferenceEquals(ar.Value, widget))) { page = i; break; }
        }
        return (field, widget, page);
    }

    private static string UniqueSignatureName(PdfDoc doc)
    {
        var names = new HashSet<string>();
        var fields = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetArray("/Fields");
        if (fields != null) foreach (var f in fields.Elements) if ((f is PdfReference r ? r.Value : f) is PdfDictionary d) names.Add(PdfOps.GS(d, "/T"));
        for (int i = 1; ; i++) if (!names.Contains($"Signature{i}")) return $"Signature{i}";
    }

    /// <summary>The signer's name from a certificate ("CN=Ada Lovelace, O=…" → "Ada Lovelace").</summary>
    public static string DisplayName(X509Certificate2 cert)
    {
        var cn = cert.GetNameInfo(X509NameType.SimpleName, false);
        return string.IsNullOrWhiteSpace(cn) ? cert.Subject : cn;
    }

    private static string Appearance(double w, double h, string name, DateTime when, string reason)
    {
        var sb = new StringBuilder("q\n");
        sb.Append($"0.97 0.97 0.99 rg 0 0 {PdfOps.N(w)} {PdfOps.N(h)} re f\n");
        sb.Append($"0.36 0.5 0.85 RG 0.6 w 0.3 0.3 {PdfOps.N(w - 0.6)} {PdfOps.N(h - 0.6)} re S\n");
        var details = new List<string> { "Digitally signed by " + name, "Date: " + when.ToString("MMM d, yyyy h:mm tt", CultureInfo.InvariantCulture) };
        if (reason.Length > 0) details.Add("Reason: " + reason);
        bool twoColumns = w > h * 2.2;
        double leftW = twoColumns ? w * 0.48 : w - 8;
        double big = Math.Min(h * (twoColumns ? 0.42 : 0.3), 22);
        while (big > 6 && PdfFile.Measure(name, "Arial", big, false, false) > leftW - 6) big -= 0.5;
        if (twoColumns)
        {
            sb.Append($"BT 0.1 0.2 0.5 rg /Helv {PdfOps.N(big)} Tf 5 {PdfOps.N((h - big * 0.72) / 2)} Td {PdfOps.PdfLiteral(name)} Tj ET\n");
            double small = Math.Min(h / (details.Count * 1.35 + 0.6), 9);
            double colW = w - leftW - 6;
            foreach (var d in details) while (small > 4 && PdfFile.Measure(d, "Arial", small, false, false) > colW) small -= 0.25;
            double y = h - (h - details.Count * small * 1.3) / 2 - small;
            foreach (var d in details)
            {
                sb.Append($"BT 0.2 0.2 0.25 rg /Helv {PdfOps.N(small)} Tf {PdfOps.N(leftW + 2)} {PdfOps.N(y)} Td {PdfOps.PdfLiteral(d)} Tj ET\n");
                y -= small * 1.3;
            }
        }
        else
        {
            double small = Math.Min(h / ((details.Count + 2) * 1.35), 8.5);
            foreach (var d in details) while (small > 4 && PdfFile.Measure(d, "Arial", small, false, false) > w - 8) small -= 0.25;
            double y = h - 4 - big * 0.8;
            sb.Append($"BT 0.1 0.2 0.5 rg /Helv {PdfOps.N(big)} Tf 4 {PdfOps.N(y)} Td {PdfOps.PdfLiteral(name)} Tj ET\n");
            y -= big * 0.45 + small * 1.2;
            foreach (var d in details)
            {
                sb.Append($"BT 0.2 0.2 0.25 rg /Helv {PdfOps.N(small)} Tf 4 {PdfOps.N(y)} Td {PdfOps.PdfLiteral(d)} Tj ET\n");
                y -= small * 1.3;
            }
        }
        sb.Append("Q\n");
        return sb.ToString();
    }

    private static string PdfDateText(DateTime d)
    {
        var u = d.ToUniversalTime();
        return "D:" + u.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "Z";
    }

    /// <summary>A PDF hex string: plain bytes for ASCII, UTF-16BE with a byte order mark otherwise.</summary>
    internal static string Hex(string s)
    {
        byte[] b = s.All(c => c < 128) ? Encoding.ASCII.GetBytes(s) : [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(s)];
        return "<" + Convert.ToHexString(b) + ">";
    }

    internal static int IndexOf(byte[] data, byte[] pattern, int from)
    {
        for (int i = Math.Max(0, from); i <= data.Length - pattern.Length; i++)
        {
            int k = 0;
            while (k < pattern.Length && data[i + k] == pattern[k]) k++;
            if (k == pattern.Length) return i;
        }
        return -1;
    }

    private static int LastIndexOf(byte[] data, byte[] pattern)
    {
        for (int i = data.Length - pattern.Length; i >= 0; i--)
        {
            int k = 0;
            while (k < pattern.Length && data[i + k] == pattern[k]) k++;
            if (k == pattern.Length) return i;
        }
        return -1;
    }

    // ===== Checking =====

    public static List<SignatureCheck> Verify(byte[] bytes, IReadOnlyCollection<string>? trustedThumbprints = null)
    {
        try { return VerifyCore(bytes, trustedThumbprints); }
        catch (Exception) { return []; } // a damaged file: nothing PaperHawk can check
    }

    private static List<SignatureCheck> VerifyCore(byte[] bytes, IReadOnlyCollection<string>? trustedThumbprints)
    {
        var result = new List<SignatureCheck>();
        if (!HasSignatures(bytes)) return result;
        PdfDoc doc;
        try { doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import); }
        catch { return result; }
        var found = new List<(string Name, PdfDictionary Field, PdfDictionary Widget, PdfDictionary Sig)>();
        var acro = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm");
        void Walk(PdfItem item, string parent, int depth)
        {
            if (depth > 20) return;
            var d = item is PdfReference r ? r.Value as PdfDictionary : item as PdfDictionary;
            if (d == null) return;
            string t = PdfOps.GS(d, "/T");
            string name = t.Length == 0 ? parent : parent.Length > 0 ? parent + "." + t : t;
            var kids = d.Elements.GetArray("/Kids");
            if (kids != null && kids.Elements.Any(k => (k is PdfReference kr ? kr.Value : k) is PdfDictionary kd && kd.Elements.ContainsKey("/T")))
            {
                foreach (var k in kids.Elements) Walk(k, name, depth + 1);
                return;
            }
            if (PdfOps.GS(d, "/FT") != "/Sig") return;
            var v = d.Elements["/V"];
            var sig = v is PdfReference vr ? vr.Value as PdfDictionary : v as PdfDictionary;
            if (sig == null) return;
            var widget = kids != null && kids.Elements.Count > 0 ? ((kids.Elements[0] is PdfReference wr ? wr.Value : kids.Elements[0]) as PdfDictionary ?? d) : d;
            found.Add((name, d, widget, sig));
        }
        if (acro?.Elements.GetArray("/Fields") is { } fields) foreach (var f in fields.Elements) Walk(f, "", 0);

        var ranges = new List<int[]>();
        foreach (var (_, _, _, sig) in found)
        {
            var br = sig.Elements.GetArray("/ByteRange");
            ranges.Add(br != null && br.Elements.Count == 4 ? Enumerable.Range(0, 4).Select(i => br.Elements.GetInteger(i)).ToArray() : [0, 0, 0, 0]);
        }
        var revisionEnds = RevisionEnds(bytes);

        for (int k = 0; k < found.Count; k++)
        {
            var (name, field, widget, sig) = found[k];
            var br = ranges[k];
            int page = 0;
            Rect area = Rect.Empty;
            for (int i = 0; i < doc.PageCount; i++)
            {
                var annots = doc.Pages[i].Elements.GetArray("/Annots");
                if (annots != null && annots.Elements.Any(a => ReferenceEquals(a is PdfReference ar ? ar.Value : a, widget))) { page = i; area = PdfOps.WidgetAreaShown(doc.Pages[i], widget); break; }
            }
            string subFilter = PdfOps.GS(sig, "/SubFilter").TrimStart('/');
            string signer = PdfOps.GS(sig, "/Name"), reason = PdfOps.GS(sig, "/Reason"), location = PdfOps.GS(sig, "/Location");
            DateTime? when = PdfOps.ParseDate(PdfOps.GS(sig, "/M"));
            bool intact = false, trusted = false, covers = false, changedAfter = true;
            string problem = "";
            X509Certificate2? cert = null;
            try
            {
                if (br[0] != 0 || br[1] <= 0 || br[2] <= br[1] || br[2] + br[3] > bytes.Length) throw new CryptographicException("The signature's byte range is damaged.");
                int end = br[2] + br[3];
                covers = end == bytes.Length;
                // Later changes are fine when every later revision ends where another signature ends (signed again).
                var otherEnds = ranges.Where((r, i) => i != k).Select(r => r[2] + r[3]).ToHashSet();
                changedAfter = !covers && revisionEnds.Where(e => e > end + 2).Any(e => !otherEnds.Any(o => Math.Abs(o - e) <= 2));
                if (!covers && !changedAfter && !otherEnds.Any(o => o >= bytes.Length - 2)) changedAfter = true;
                var hex = Encoding.ASCII.GetString(bytes, br[1], br[2] - br[1]).Trim('<', '>', ' ', '\r', '\n');
                var der = Convert.FromHexString(hex.Length % 2 == 0 ? hex : hex + "0");
                der = der[..Math.Min(der.Length, DerLength(der))];
                var signedData = new byte[br[1] + br[3]];
                Buffer.BlockCopy(bytes, 0, signedData, 0, br[1]);
                Buffer.BlockCopy(bytes, br[2], signedData, br[1], br[3]);
                var cms = new SignedCms(new ContentInfo(signedData), detached: true);
                cms.Decode(der);
                var info = cms.SignerInfos[0];
                cert = info.Certificate;
                try { info.CheckSignature(verifySignatureOnly: true); intact = true; }
                catch (CryptographicException) { problem = "The signed content was changed."; }
                foreach (var attr in info.SignedAttributes)
                    if (attr.Oid.Value == "1.2.840.113549.1.9.5" && attr.Values.Count > 0)
                        when = new Pkcs9SigningTime(attr.Values[0].RawData).SigningTime.ToLocalTime();
                if (cert != null)
                {
                    if (signer.Length == 0) signer = DisplayName(cert);
                    trusted = trustedThumbprints?.Contains(cert.Thumbprint, StringComparer.OrdinalIgnoreCase) == true;
                    if (!trusted)
                    {
                        using var chain = new X509Chain();
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        chain.ChainPolicy.ExtraStore.AddRange(cms.Certificates);
                        trusted = chain.Build(cert);
                    }
                }
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
            {
                problem = ex.Message;
            }
            result.Add(new SignatureCheck(name, page, area, signer.Length > 0 ? signer : "Unknown", reason, location, when, intact, covers, changedAfter, trusted, problem, cert, subFilter));
        }
        return result;
    }

    /// <summary>Byte offsets just after each "%%EOF" (where each revision of the file ends).</summary>
    private static List<int> RevisionEnds(byte[] bytes)
    {
        var ends = new List<int>();
        var eof = Encoding.ASCII.GetBytes("%%EOF");
        int at = 0;
        while ((at = IndexOf(bytes, eof, at)) >= 0)
        {
            int end = at + eof.Length;
            while (end < bytes.Length && bytes[end] is (byte)'\r' or (byte)'\n') end++;
            ends.Add(end);
            at += eof.Length;
        }
        return ends;
    }

    private static int DerLength(byte[] b)
    {
        if (b.Length < 2 || b[0] != 0x30) return b.Length;
        int l = b[1];
        if (l < 0x80) return 2 + l;
        int n = l & 0x7F;
        if (n == 0 || n > 4 || b.Length < 2 + n) return b.Length;
        int len = 0;
        for (int i = 0; i < n; i++) len = (len << 8) | b[2 + i];
        return 2 + n + len;
    }

    // ===== Writing an incremental update =====

    /// <summary>The last trailer of a PDF: where its cross-reference is, its size, root, info and ID.</summary>
    private sealed record Trailer(int StartXref, bool IsStream, int Size, string Root, string? Info, string? FirstId)
    {
        public static Trailer Read(byte[] bytes)
        {
            int sx = LastIndexOf(bytes, Encoding.ASCII.GetBytes("startxref"));
            if (sx < 0) throw new InvalidOperationException("This PDF's structure is damaged, so it can't be signed. Save it with PaperHawk first, then sign.");
            var tail = Encoding.Latin1.GetString(bytes, sx, Math.Min(64, bytes.Length - sx));
            var m = Regex.Match(tail, @"startxref\s+(\d+)");
            if (!m.Success) throw new InvalidOperationException("This PDF's structure is damaged, so it can't be signed.");
            int xref = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (xref <= 0 || xref >= bytes.Length) throw new InvalidOperationException("This PDF's structure is damaged, so it can't be signed.");
            var head = Encoding.Latin1.GetString(bytes, xref, Math.Min(32, bytes.Length - xref));
            bool isStream = !head.TrimStart().StartsWith("xref", StringComparison.Ordinal);
            string dict;
            if (isStream)
            {
                int stream = IndexOf(bytes, Encoding.ASCII.GetBytes("stream"), xref);
                dict = Encoding.Latin1.GetString(bytes, xref, Math.Max(0, stream - xref));
            }
            else
            {
                int t = IndexOf(bytes, Encoding.ASCII.GetBytes("trailer"), xref);
                if (t < 0) throw new InvalidOperationException("This PDF's structure is damaged, so it can't be signed.");
                dict = Encoding.Latin1.GetString(bytes, t, sx - t);
            }
            var size = Regex.Match(dict, @"/Size\s+(\d+)");
            var root = Regex.Match(dict, @"/Root\s+(\d+\s+\d+\s+R)");
            if (!size.Success || !root.Success) throw new InvalidOperationException("This PDF's structure is damaged, so it can't be signed.");
            var info = Regex.Match(dict, @"/Info\s+(\d+\s+\d+\s+R)");
            var id = Regex.Match(dict, @"/ID\s*\[\s*<([0-9A-Fa-f]*)>");
            return new Trailer(xref, isStream, int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture), root.Groups[1].Value,
                info.Success ? info.Groups[1].Value : null, id.Success ? id.Groups[1].Value : null);
        }
    }

    /// <summary>Collects new and rewritten objects and appends them to a PDF with a cross-reference section that points
    /// back at the previous one.</summary>
    private sealed class IncrementalWriter(Trailer trailer)
    {
        private readonly SortedDictionary<int, (int Gen, byte[] Body)> _objects = [];
        private int _next = trailer.Size;

        public int Allocate() => _next++;

        public void Add(int num, string body, int gen = 0) => _objects[num] = (gen, Encoding.Latin1.GetBytes($"{num} {gen} obj\n{body}\nendobj\n"));

        public void AddStream(int num, string dictBody, byte[] data)
        {
            var head = Encoding.Latin1.GetBytes($"{num} 0 obj\n<< {dictBody} /Length {data.Length} >>\nstream\n");
            var tail = Encoding.Latin1.GetBytes("\nendstream\nendobj\n");
            _objects[num] = (0, head.Concat(data).Concat(tail).ToArray());
        }

        /// <summary>Writes an existing dictionary object again with some entries replaced, added or removed.</summary>
        public void Rewrite(PdfDictionary d, IReadOnlyDictionary<string, string> replace, IEnumerable<string>? remove = null)
        {
            var r = d.Reference ?? throw new InvalidOperationException("PaperHawk can't sign this PDF (a part it needs to change isn't a separate object).");
            var skip = new HashSet<string>(remove ?? []);
            var sb = new StringBuilder("<<");
            foreach (var key in d.Elements.Keys)
            {
                if (replace.ContainsKey(key) || skip.Contains(key)) continue;
                sb.Append(' ').Append(Name(key)).Append(' ');
                Write(sb, d.Elements[key], 1);
            }
            foreach (var (k, v) in replace) sb.Append(' ').Append(k).Append(' ').Append(v);
            sb.Append(" >>");
            Add(r.ObjectNumber, sb.ToString(), r.GenerationNumber);
        }

        public void RewriteArray(PdfArray a, PdfReference r, string append)
        {
            var sb = new StringBuilder("[");
            foreach (var e in a.Elements) { Write(sb, e, 1); sb.Append(' '); }
            sb.Append(append).Append(']');
            Add(r.ObjectNumber, sb.ToString(), r.GenerationNumber);
        }

        public static string Serialize(PdfItem item)
        {
            var sb = new StringBuilder();
            Write(sb, item, 1);
            return sb.ToString();
        }

        public static void Write(StringBuilder sb, PdfItem? item, int depth)
        {
            if (depth > 60) { sb.Append("null"); return; }
            switch (item)
            {
                case null:
                case PdfNull:
                case PdfNullObject:
                    sb.Append("null"); break;
                case PdfReference r:
                    sb.Append(r.ObjectNumber).Append(' ').Append(r.GenerationNumber).Append(" R"); break;
                case PdfObject o when depth > 0 && o.Reference != null:
                    sb.Append(o.Reference.ObjectNumber).Append(' ').Append(o.Reference.GenerationNumber).Append(" R"); break;
                case PdfDictionary d:
                    if (d.Stream != null) throw new InvalidOperationException("PaperHawk can't sign this PDF (unexpected stream).");
                    sb.Append("<<");
                    foreach (var key in d.Elements.Keys) { sb.Append(' ').Append(Name(key)).Append(' '); Write(sb, d.Elements[key], depth + 1); }
                    sb.Append(" >>");
                    break;
                case PdfArray a:
                    sb.Append('[');
                    bool first = true;
                    foreach (var e in a.Elements) { if (!first) sb.Append(' '); Write(sb, e, depth + 1); first = false; }
                    sb.Append(']');
                    break;
                case PdfName n: sb.Append(Name(n.Value)); break;
                case PdfNameObject no: sb.Append(Name(no.Value)); break;
                case PdfString s: sb.Append(StringItem(s.Value)); break;
                case PdfStringObject so: sb.Append(StringItem(so.Value)); break;
                case PdfInteger i: sb.Append(i.Value.ToString(CultureInfo.InvariantCulture)); break;
                case PdfLongInteger li: sb.Append(li.Value.ToString(CultureInfo.InvariantCulture)); break;
                case PdfUInteger ui: sb.Append(ui.Value.ToString(CultureInfo.InvariantCulture)); break;
                case PdfReal re: sb.Append(PdfOps.N(re.Value)); break;
                case PdfBoolean b: sb.Append(b.Value ? "true" : "false"); break;
                case PdfIntegerObject io: sb.Append(io.Value.ToString(CultureInfo.InvariantCulture)); break;
                case PdfRealObject ro: sb.Append(PdfOps.N(ro.Value)); break;
                case PdfBooleanObject bo: sb.Append(bo.Value ? "true" : "false"); break;
                case PdfRectangle rect: sb.Append($"[{PdfOps.N(rect.X1)} {PdfOps.N(rect.Y1)} {PdfOps.N(rect.X2)} {PdfOps.N(rect.Y2)}]"); break;
                default: sb.Append(item.ToString()); break;
            }
        }

        private static string StringItem(string value)
        {
            byte[] b = value.All(c => c < 256) ? Encoding.Latin1.GetBytes(value) : [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(value)];
            return "<" + Convert.ToHexString(b) + ">";
        }

        public static string Name(string name)
        {
            var sb = new StringBuilder("/");
            foreach (char c in name.TrimStart('/'))
            {
                if (c > 32 && c < 127 && "()<>[]{}/%#".IndexOf(c) < 0) sb.Append(c);
                else foreach (var b in Encoding.UTF8.GetBytes(c.ToString())) sb.Append('#').Append(b.ToString("X2"));
            }
            return sb.ToString();
        }

        /// <summary>The whole new file, and where object <paramref name="find"/> starts in it.</summary>
        public (byte[] Bytes, int Offset) Build(byte[] original, int find)
        {
            var ms = new MemoryStream();
            ms.Write(original);
            if (original.Length > 0 && original[^1] != '\n') ms.WriteByte((byte)'\n');
            var offsets = new SortedDictionary<int, (int Gen, long Offset)>();
            foreach (var (num, (gen, body)) in _objects)
            {
                offsets[num] = (gen, ms.Position);
                ms.Write(body);
            }
            string id0 = trailer.FirstId is { Length: > 0 } id ? id : Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            string ids = $"[<{id0}> <{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}>]";
            string info = trailer.Info != null ? $" /Info {trailer.Info}" : "";
            if (!trailer.IsStream)
            {
                long xrefAt = ms.Position;
                var sb = new StringBuilder("xref\n");
                foreach (var run in Runs(offsets.Keys))
                {
                    sb.Append(run.First).Append(' ').Append(run.Count).Append('\n');
                    for (int n = run.First; n < run.First + run.Count; n++)
                        sb.Append(offsets[n].Offset.ToString("D10", CultureInfo.InvariantCulture)).Append(' ').Append(offsets[n].Gen.ToString("D5", CultureInfo.InvariantCulture)).Append(" n\r\n");
                }
                int size = Math.Max(_next, offsets.Keys.Max() + 1);
                sb.Append($"trailer\n<< /Size {size} /Root {trailer.Root}{info} /ID {ids} /Prev {trailer.StartXref} >>\nstartxref\n{xrefAt}\n%%EOF\n");
                ms.Write(Encoding.ASCII.GetBytes(sb.ToString()));
            }
            else
            {
                // The file uses cross-reference streams, so the update does too.
                int xrefNum = _next++;
                long xrefAt = ms.Position;
                offsets[xrefNum] = (0, xrefAt);
                var data = new MemoryStream();
                var index = new StringBuilder();
                foreach (var run in Runs(offsets.Keys))
                {
                    index.Append(run.First).Append(' ').Append(run.Count).Append(' ');
                    for (int n = run.First; n < run.First + run.Count; n++)
                    {
                        long off = offsets[n].Offset;
                        int gen = offsets[n].Gen;
                        data.Write([1, (byte)(off >> 24), (byte)(off >> 16), (byte)(off >> 8), (byte)off, (byte)(gen >> 8), (byte)gen]);
                    }
                }
                var body = data.ToArray();
                var head = $"{xrefNum} 0 obj\n<< /Type /XRef /Size {xrefNum + 1} /W [1 4 2] /Index [{index.ToString().Trim()}] /Root {trailer.Root}{info} /ID {ids} /Prev {trailer.StartXref} /Length {body.Length} >>\nstream\n";
                ms.Write(Encoding.ASCII.GetBytes(head));
                ms.Write(body);
                ms.Write(Encoding.ASCII.GetBytes($"\nendstream\nendobj\nstartxref\n{xrefAt}\n%%EOF\n"));
            }
            return (ms.ToArray(), (int)offsets[find].Offset);
        }

        private static IEnumerable<(int First, int Count)> Runs(IEnumerable<int> numbers)
        {
            int first = -1, count = 0;
            foreach (int n in numbers.OrderBy(x => x))
            {
                if (first >= 0 && n == first + count) { count++; continue; }
                if (first >= 0) yield return (first, count);
                first = n; count = 1;
            }
            if (first >= 0) yield return (first, count);
        }
    }
}
