using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;

namespace PaperHawk.Services;

/// <summary>
/// Translating PDFs with an online translation service you choose (MyMemory works without an account; LibreTranslate,
/// DeepL and Microsoft Translator use your own address or key). Each paragraph's text is replaced by its translation in
/// the same spot, size and color, so the layout stays the same.
/// </summary>
public static class Translator
{
    public static readonly (string Tag, string Name)[] Languages =
    [
        ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"), ("it", "Italian"), ("pt", "Portuguese"),
        ("nl", "Dutch"), ("pl", "Polish"), ("sv", "Swedish"), ("da", "Danish"), ("nb", "Norwegian"), ("fi", "Finnish"),
        ("cs", "Czech"), ("ro", "Romanian"), ("hu", "Hungarian"), ("el", "Greek"), ("tr", "Turkish"), ("ru", "Russian"),
        ("uk", "Ukrainian"), ("ar", "Arabic"), ("he", "Hebrew"), ("hi", "Hindi"), ("ja", "Japanese"), ("ko", "Korean"),
        ("zh", "Chinese (Simplified)"), ("vi", "Vietnamese"), ("id", "Indonesian"), ("th", "Thai"),
    ];

    public static readonly (string Id, string Name, string Note)[] Providers =
    [
        ("MyMemory", "MyMemory", "Free, no account. Limited to about 5,000 words a day (more if you enter your email)."),
        ("LibreTranslate", "LibreTranslate", "Open source. Use your own server, or a public one with an API key."),
        ("DeepL", "DeepL", "High quality. Needs a DeepL API key (the free plan works)."),
        ("Microsoft", "Microsoft Translator", "Needs an Azure Translator key and its region."),
    ];

    /// <summary>For the self-test: translates without the internet (upper-cases the text).</summary>
    public static Func<IReadOnlyList<string>, string, string, Task<List<string>>>? TestHook { get; set; }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Translates texts (in order) from <paramref name="from"/> ("" for automatic) to <paramref name="to"/>.</summary>
    public static async Task<List<string>> TranslateAsync(IReadOnlyList<string> texts, string from, string to, CancellationToken cancel = default)
    {
        if (TestHook != null) return await TestHook(texts, from, to);
        var s = App.Settings;
        var result = new List<string>(texts.Count);
        switch (s.TranslateProvider)
        {
            case "DeepL":
                // Up to 50 texts per request.
                for (int i = 0; i < texts.Count; i += 50)
                    result.AddRange(await DeepL(texts.Skip(i).Take(50).ToList(), from, to, s.TranslateKey, cancel));
                break;
            case "Microsoft":
                for (int i = 0; i < texts.Count; i += 50)
                    result.AddRange(await Microsoft(texts.Skip(i).Take(50).ToList(), from, to, s.TranslateKey, s.TranslateRegion, cancel));
                break;
            case "LibreTranslate":
                foreach (var t in texts) result.Add(await Libre(t, from, to, s.TranslateUrl, s.TranslateKey, cancel));
                break;
            default:
                foreach (var t in texts) result.Add(await MyMemory(t, from, to, s.Email, cancel));
                break;
        }
        return result;
    }

    private static async Task<List<string>> DeepL(List<string> texts, string from, string to, string key, CancellationToken cancel)
    {
        if (key.Trim().Length == 0) throw new InvalidOperationException("Enter your DeepL API key first.");
        string host = key.Trim().EndsWith(":fx", StringComparison.Ordinal) ? "https://api-free.deepl.com" : "https://api.deepl.com";
        var body = new JsonObject
        {
            ["text"] = new JsonArray(texts.Select(t => (JsonNode)t).ToArray()),
            ["target_lang"] = to.ToUpperInvariant() == "PT" ? "PT-BR" : to.ToUpperInvariant() == "ZH" ? "ZH-HANS" : to.ToUpperInvariant(),
        };
        if (from.Length > 0) body["source_lang"] = from.ToUpperInvariant();
        using var req = new HttpRequestMessage(HttpMethod.Post, host + "/v2/translate") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", key.Trim());
        var json = await Send(req, cancel);
        return json["translations"]!.AsArray().Select(t => t!["text"]!.GetValue<string>()).ToList();
    }

    private static async Task<List<string>> Microsoft(List<string> texts, string from, string to, string key, string region, CancellationToken cancel)
    {
        if (key.Trim().Length == 0) throw new InvalidOperationException("Enter your Microsoft Translator key first.");
        string url = $"https://api.cognitive.microsofttranslator.com/translate?api-version=3.0&to={Uri.EscapeDataString(to == "zh" ? "zh-Hans" : to)}" + (from.Length > 0 ? $"&from={Uri.EscapeDataString(from)}" : "");
        var body = new JsonArray(texts.Select(t => (JsonNode)new JsonObject { ["Text"] = t }).ToArray());
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Add("Ocp-Apim-Subscription-Key", key.Trim());
        if (region.Trim().Length > 0) req.Headers.Add("Ocp-Apim-Subscription-Region", region.Trim());
        var json = await Send(req, cancel);
        return json.AsArray().Select(r => r!["translations"]![0]!["text"]!.GetValue<string>()).ToList();
    }

    private static async Task<string> Libre(string text, string from, string to, string url, string key, CancellationToken cancel)
    {
        if (text.Trim().Length == 0) return text;
        var body = new JsonObject { ["q"] = text, ["source"] = from.Length > 0 ? from : "auto", ["target"] = to, ["format"] = "text" };
        if (key.Trim().Length > 0) body["api_key"] = key.Trim();
        using var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/translate") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        var json = await Send(req, cancel);
        return json["translatedText"]?.GetValue<string>() ?? text;
    }

    private static async Task<string> MyMemory(string text, string from, string to, string email, CancellationToken cancel)
    {
        if (text.Trim().Length == 0) return text;
        // MyMemory takes up to 500 bytes at a time: split long paragraphs at sentence ends.
        var parts = SplitForLimit(text, 450);
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            string pair = $"{(from.Length > 0 ? from : "autodetect")}|{to}";
            string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(part)}&langpair={Uri.EscapeDataString(pair)}" + (email.Contains('@') ? $"&de={Uri.EscapeDataString(email)}" : "");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var json = await Send(req, cancel);
            int status = json["responseStatus"]?.GetValueKind() == JsonValueKind.Number ? json["responseStatus"]!.GetValue<int>() : 200;
            string translated = json["responseData"]?["translatedText"]?.GetValue<string>() ?? part;
            if (status != 200) throw new InvalidOperationException("MyMemory: " + translated);
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(System.Net.WebUtility.HtmlDecode(translated));
        }
        return sb.ToString();
    }

    private static List<string> SplitForLimit(string text, int maxBytes)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var sentence in System.Text.RegularExpressions.Regex.Split(text, @"(?<=[.!?;])\s+"))
        {
            if (current.Length > 0 && Encoding.UTF8.GetByteCount(current + " " + sentence) > maxBytes) { parts.Add(current.ToString()); current.Clear(); }
            if (Encoding.UTF8.GetByteCount(sentence) > maxBytes)
            {
                foreach (var word in sentence.Split(' '))
                {
                    if (current.Length > 0 && Encoding.UTF8.GetByteCount(current + " " + word) > maxBytes) { parts.Add(current.ToString()); current.Clear(); }
                    if (current.Length > 0) current.Append(' ');
                    current.Append(word);
                }
                continue;
            }
            if (current.Length > 0) current.Append(' ');
            current.Append(sentence);
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts;
    }

    private static async Task<JsonNode> Send(HttpRequestMessage req, CancellationToken cancel)
    {
        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req, cancel); }
        catch (HttpRequestException ex) { throw new InvalidOperationException("Couldn't reach the translation service. Check your internet connection. " + ex.Message); }
        var text = await resp.Content.ReadAsStringAsync(cancel);
        if (!resp.IsSuccessStatusCode)
        {
            string reason = (int)resp.StatusCode switch
            {
                401 or 403 => "The key was refused. Check it in Translate's settings.",
                429 or 456 => "The translation service's limit was reached. Try again later or use another service.",
                _ => $"The translation service said {(int)resp.StatusCode} {resp.ReasonPhrase}.",
            };
            throw new InvalidOperationException(reason);
        }
        try { return JsonNode.Parse(text) ?? throw new JsonException(); }
        catch (JsonException) { throw new InvalidOperationException("The translation service sent an answer PaperHawk couldn't read."); }
    }

    /// <summary>
    /// Translates every paragraph of the chosen pages and puts the translation in its place: same position, color and
    /// look, the size reduced (to 65% at most) when the translation is longer than the original.
    /// </summary>
    public static async Task<byte[]> TranslatePdfAsync(byte[] bytes, int pageCount, ISet<int>? pages, string from, string to, IProgress<string>? progress, CancellationToken cancel = default)
    {
        var paragraphs = new List<PdfParagraph>();
        for (int p = 0; p < pageCount; p++)
            if (pages == null || pages.Contains(p))
                paragraphs.AddRange(PdfFile.Paragraphs(bytes, p).Where(x => x.Text.Any(char.IsLetter)));
        if (paragraphs.Count == 0) throw new InvalidOperationException("There's no text to translate on those pages. Scanned pages need their text recognized first (Scan & OCR).");
        var translated = new List<string>();
        const int batch = 20;
        for (int i = 0; i < paragraphs.Count; i += batch)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report($"Translating paragraph {i + 1} of {paragraphs.Count}…");
            translated.AddRange(await TranslateAsync(paragraphs.Skip(i).Take(batch).Select(p => p.EditText).ToList(), from, to, cancel));
        }
        progress?.Report("Putting the translation on the pages…");
        var edits = new List<TextEdit>();
        for (int i = 0; i < paragraphs.Count; i++)
        {
            var p = paragraphs[i];
            var text = translated[i];
            if (text.Trim().Length == 0 || text == p.EditText) continue;
            string family = PdfFile.MatchFamily(p.Font);
            // Shrink until the translation fits in about the same height.
            double size = p.Size;
            int originalLines = Math.Max(1, p.Lines.Count);
            while (size > p.Size * 0.65)
            {
                var lines = PdfFile.Wrap(text, new TextStyle(family, size, p.Bold, p.Italic, p.Color), p.Width);
                if (lines.Count * size <= originalLines * p.Size * 1.1) break;
                size -= Math.Max(0.25, p.Size * 0.05);
            }
            edits.Add(new TextEdit(p, text, new TextStyle(family, Math.Round(size, 2), p.Bold, p.Italic, p.Color)));
        }
        return edits.Count == 0 ? bytes : await Task.Run(() => PdfFile.EditText(bytes, edits), cancel);
    }
}
