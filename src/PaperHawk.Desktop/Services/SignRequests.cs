using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PaperHawk.Services;

/// <summary>Someone asked to fill in or sign a document.</summary>
public sealed class RequestSigner
{
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public bool Signed { get; set; }
    public DateTime? SignedAt { get; set; }
    public DateTime? SentAt { get; set; }
}

/// <summary>A signature request you sent: the prepared PDF (kept in PaperHawk's folder), who signs it, in order, and
/// how far it's got.</summary>
public sealed class SignRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Message { get; set; } = "";
    public string FromName { get; set; } = "";
    public string FromEmail { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public List<RequestSigner> Signers { get; set; } = [];
    /// <summary>The latest copy (prepared, then each signed copy that comes back).</summary>
    public string LatestPath { get; set; } = "";
    public bool Completed => Signers.Count > 0 && Signers.All(s => s.Signed);
    public RequestSigner? Next => Signers.FirstOrDefault(s => !s.Signed);
    public string Status => Completed ? "Completed" : Next is { } n ? (n.SentAt != null ? $"Waiting for {n.Name}" : $"Ready to send to {n.Name}") : "Draft";
}

/// <summary>
/// Requesting signatures without a server: PaperHawk adds a signature field (and any other fields) for each signer,
/// emails the PDF to the first signer with your email app, and keeps track as signed copies come back. Signers sign
/// with PaperHawk (typed, drawn or certificate signatures) or any PDF app that signs signature fields.
/// </summary>
public static class SignRequests
{
    public const string RequestKey = "PH_RequestId";
    public const string FromKey = "PH_RequestFrom";
    public const string FromEmailKey = "PH_RequestFromEmail";
    public const string MessageKey = "PH_RequestMessage";

    public static string Folder => Path.Combine(AppSettings.Root, "Requests");

    /// <summary>Adds the fields and the request details to the PDF and saves it in PaperHawk's folder.</summary>
    public static byte[] Prepare(byte[] bytes, SignRequest request, IReadOnlyList<NewField> fields)
    {
        var withFields = PdfOps.AddFields(bytes, fields);
        var result = PdfOps.SetCustomInfo(withFields, new Dictionary<string, string>
        {
            [RequestKey] = request.Id,
            [FromKey] = request.FromName,
            [FromEmailKey] = request.FromEmail,
            [MessageKey] = request.Message,
        });
        if (!SelfTest.IsRunning)
        {
            Directory.CreateDirectory(Folder);
            request.LatestPath = Path.Combine(Folder, $"{Safe(Path.GetFileNameWithoutExtension(request.FileName))} - for signature ({request.Id}).pdf");
            File.WriteAllBytes(request.LatestPath, result);
        }
        return result;
    }

    private static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    /// <summary>Who has signed, from the PDF's fields: a signer has signed once every signature field for them is signed.</summary>
    public static Dictionary<string, bool> SignedStatus(IReadOnlyList<FormField> fields)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in fields.Where(f => f.SignerEmail.Length > 0 || f.Signer.Length > 0).GroupBy(f => f.SignerEmail.Length > 0 ? f.SignerEmail : f.Signer, StringComparer.OrdinalIgnoreCase))
        {
            var sigs = g.Where(f => f.Kind == FieldKind.Signature).ToList();
            result[g.Key] = sigs.Count > 0 && sigs.All(f => f.Signed);
        }
        return result;
    }

    /// <summary>When a PDF from one of your requests is opened: updates who has signed. Returns the request (or null when
    /// the PDF isn't one of yours) and whether anything changed.</summary>
    public static (SignRequest? Request, bool Changed) Update(byte[] bytes, string? path)
    {
        string id = PdfOps.ReadCustomInfo(bytes, RequestKey);
        if (id.Length == 0) return (null, false);
        var request = App.Settings.SignRequests.FirstOrDefault(r => r.Id == id);
        if (request == null) return (null, false);
        List<FormField> fields;
        try { fields = PdfOps.ReadFields(bytes); } catch { return (request, false); }
        var status = SignedStatus(fields);
        bool changed = false;
        foreach (var s in request.Signers)
        {
            bool signed = status.TryGetValue(s.Email, out var a) && a || status.TryGetValue(s.Name, out var b) && b;
            if (signed && !s.Signed) { s.Signed = true; s.SignedAt = DateTime.Now; changed = true; }
        }
        if (changed && path != null)
        {
            // Keep the newest signed copy in PaperHawk's folder so the next signer gets it.
            try
            {
                Directory.CreateDirectory(Folder);
                var copy = Path.Combine(Folder, $"{Safe(Path.GetFileNameWithoutExtension(request.FileName))} - {(request.Completed ? "signed" : "in progress")} ({request.Id}).pdf");
                if (!string.Equals(Path.GetFullPath(copy), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) File.WriteAllBytes(copy, bytes);
                request.LatestPath = copy;
            }
            catch (IOException) { request.LatestPath = path; }
        }
        if (changed) App.Settings.Save();
        return (request, changed);
    }

    /// <summary>Who asked for signatures on this PDF (empty when it isn't a request).</summary>
    public static (string Name, string Email, string Message) RequestedBy(byte[] bytes)
        => (PdfOps.ReadCustomInfo(bytes, FromKey), PdfOps.ReadCustomInfo(bytes, FromEmailKey), PdfOps.ReadCustomInfo(bytes, MessageKey));

    /// <summary>Opens a new email to the next signer with the latest copy attached.</summary>
    public static async Task<bool> SendToNextAsync(SignRequest request)
    {
        var next = request.Next ?? throw new InvalidOperationException("Everyone has signed already.");
        string subject = $"Please sign: {request.Title}";
        string body = $"Hi {next.Name.Split(' ')[0]},\r\n\r\n"
            + (request.Message.Length > 0 ? request.Message.Trim() + "\r\n\r\n" : "")
            + "The attached PDF has signature fields marked \"Sign here\" for you. Open it in PaperHawk (or another PDF app), sign, save, and email the signed PDF back to me.\r\n\r\n"
            + $"Thank you,\r\n{request.FromName}";
        bool sent = await Mail.ComposeAsync([(next.Name, next.Email)], subject, body, [request.LatestPath]);
        if (sent) { next.SentAt = DateTime.Now; App.Settings.Save(); }
        return sent;
    }

    /// <summary>Opens a new email back to whoever asked for signatures, with the signed PDF attached.</summary>
    public static Task<bool> ReturnSignedAsync(string toName, string toEmail, string title, string path, string fromName)
        => Mail.ComposeAsync([(toName, toEmail)], $"Signed: {title}", $"Hi {toName.Split(' ')[0]},\r\n\r\nHere's the signed PDF.\r\n\r\n{fromName}", [path]);

    public static string Serialize(SignRequest r) => JsonSerializer.Serialize(r);
}

/// <summary>New emails in your email app (Outlook, Thunderbird and other apps that support Simple MAPI), with
/// attachments. Falls back to a mailto: link and showing the file when no such app is set up.</summary>
public static class Mail
{
    /// <summary>For the self-test: called instead of opening an email app.</summary>
    public static Func<IReadOnlyList<(string Name, string Email)>, string, string, IReadOnlyList<string>, bool>? TestHook { get; set; }

    public static Task<bool> ComposeAsync(IReadOnlyList<(string Name, string Email)> to, string subject, string body, IReadOnlyList<string> attachments)
    {
        if (TestHook != null) return Task.FromResult(TestHook(to, subject, body, attachments));
        var done = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            try { done.SetResult(SendMapi(to, subject, body, attachments)); }
            catch (Exception) { done.SetResult(false); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task.ContinueWith(t =>
        {
            if (t.Result) return true;
            Fallback(to, subject, body, attachments);
            return true;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static void Fallback(IReadOnlyList<(string Name, string Email)> to, string subject, string body, IReadOnlyList<string> attachments)
    {
        string list = string.Join(";", to.Select(t => t.Email));
        string url = $"mailto:{Uri.EscapeDataString(list).Replace("%40", "@").Replace("%3B", ";")}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body + "\r\n\r\n(Attach: " + string.Join(", ", attachments.Select(Path.GetFileName)) + ")")}";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no email app at all */ }
        if (attachments.Count > 0 && File.Exists(attachments[0]))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{attachments[0]}\"") { UseShellExecute = true }); } catch { }
        }
        Views.HawkDialog.Info("Attach the PDF to your email",
            $"PaperHawk couldn't attach the file automatically, so it opened a new email and the folder with the PDF. Drag {Path.GetFileName(attachments.FirstOrDefault() ?? "the PDF")} into the email, then send it.",
            Models.Ic.Mail);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class MapiMessageW
    {
        public int Reserved;
        public string? Subject;
        public string? NoteText;
        public string? MessageType;
        public string? DateReceived;
        public string? ConversationId;
        public int Flags;
        public IntPtr Originator;
        public int RecipCount;
        public IntPtr Recips;
        public int FileCount;
        public IntPtr Files;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MapiRecipDescW
    {
        public int Reserved;
        public int RecipClass;
        public string Name;
        public string Address;
        public int EntryIdSize;
        public IntPtr EntryId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MapiFileDescW
    {
        public int Reserved;
        public int Flags;
        public int Position;
        public string PathName;
        public string FileName;
        public IntPtr FileType;
    }

    [DllImport("mapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "MAPISendMailW")]
    private static extern int MAPISendMailW(IntPtr session, IntPtr uiParam, MapiMessageW message, int flags, int reserved);

    private static bool SendMapi(IReadOnlyList<(string Name, string Email)> to, string subject, string body, IReadOnlyList<string> attachments)
    {
        int recipSize = Marshal.SizeOf<MapiRecipDescW>(), fileSize = Marshal.SizeOf<MapiFileDescW>();
        var recips = Marshal.AllocHGlobal(recipSize * Math.Max(1, to.Count));
        var files = Marshal.AllocHGlobal(fileSize * Math.Max(1, attachments.Count));
        try
        {
            for (int i = 0; i < to.Count; i++)
                Marshal.StructureToPtr(new MapiRecipDescW { RecipClass = 1, Name = to[i].Name.Length > 0 ? to[i].Name : to[i].Email, Address = "SMTP:" + to[i].Email }, recips + i * recipSize, false);
            for (int i = 0; i < attachments.Count; i++)
                Marshal.StructureToPtr(new MapiFileDescW { Position = -1, PathName = attachments[i], FileName = Path.GetFileName(attachments[i]) }, files + i * fileSize, false);
            var msg = new MapiMessageW { Subject = subject, NoteText = body, RecipCount = to.Count, Recips = recips, FileCount = attachments.Count, Files = files };
            const int MapiLogonUi = 0x1, MapiDialog = 0x8;
            int rc = MAPISendMailW(IntPtr.Zero, IntPtr.Zero, msg, MapiLogonUi | MapiDialog, 0);
            return rc is 0 or 1; // 1: you closed the email without sending (that's fine, it opened)
        }
        catch (Exception) { return false; }
        finally
        {
            for (int i = 0; i < to.Count; i++) Marshal.DestroyStructure<MapiRecipDescW>(recips + i * recipSize);
            for (int i = 0; i < attachments.Count; i++) Marshal.DestroyStructure<MapiFileDescW>(files + i * fileSize);
            Marshal.FreeHGlobal(recips);
            Marshal.FreeHGlobal(files);
        }
    }
}
