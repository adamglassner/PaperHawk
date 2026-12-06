using System.IO;
using System.Text.Json;

namespace PaperHawk.Services;

public static class AppTheme
{
    public const string System = "System";
    public const string Light = "Light";
    public const string Dark = "Dark";
}

/// <summary>Per-user preferences saved to %AppData%\PaperHawk\settings.json.</summary>
public sealed class AppSettings
{
    public string Theme { get; set; } = AppTheme.System;

    // Window position and size, restored on the next start.
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    // Reading
    /// <summary>"FitWidth", "FitPage" or "100".</summary>
    public string DefaultZoom { get; set; } = "FitWidth";
    /// <summary>"Single" or "TwoPage".</summary>
    public string DefaultLayout { get; set; } = "Single";
    public bool ReopenAtLastPage { get; set; } = true;
    public bool ShowThumbnails { get; set; } = true;

    /// <summary>Name put on comments.</summary>
    public string AuthorName { get; set; } = Environment.UserName;

    /// <summary>Fill &amp; Sign: saved signature and initials, and the text size.</summary>
    public SignatureData? Signature { get; set; }
    public SignatureData? Initials { get; set; }
    public double FillTextSize { get; set; } = 11;

    /// <summary>Your email address (for signature requests).</summary>
    public string Email { get; set; } = "";

    /// <summary>Certificate signatures: the digital ID to sign with, and identities you trust (thumbprints).</summary>
    public string? DigitalId { get; set; }
    public List<string> TrustedCertificates { get; set; } = [];
    public string SignReason { get; set; } = "I approve this document";
    public string SignLocation { get; set; } = "";

    /// <summary>Signature requests you've sent.</summary>
    public List<SignRequest> SignRequests { get; set; } = [];

    /// <summary>Translate: the service, its address (LibreTranslate) and key, and the last languages used.</summary>
    public string TranslateProvider { get; set; } = "MyMemory";
    public string TranslateUrl { get; set; } = "https://libretranslate.com";
    public string TranslateKey { get; set; } = "";
    public string TranslateRegion { get; set; } = "";
    public string TranslateTo { get; set; } = "es";

    /// <summary>Scan: scanner, source, color and resolution last used.</summary>
    public string? ScannerId { get; set; }
    public string ScanSource { get; set; } = "Auto";
    public string ScanColor { get; set; } = "Color";
    public int ScanDpi { get; set; } = 200;

    /// <summary>PDFs opened recently, newest first.</summary>
    public List<RecentFile> RecentFiles { get; set; } = [];

    public RecentFile? FindRecent(string? path) => path == null ? null : RecentFiles.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Remembers a file and the page it was left on.</summary>
    public void Remember(string path, int page)
    {
        var r = FindRecent(path);
        if (r == null) { r = new RecentFile { Path = path }; }
        RecentFiles.Remove(r);
        r.LastPage = page;
        r.Opened = DateTime.Now;
        RecentFiles.Insert(0, r);
        while (RecentFiles.Count > 20) RecentFiles.RemoveAt(RecentFiles.Count - 1);
        Save();
    }

    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PaperHawk");
    private static string FilePath => Path.Combine(Root, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // Corrupt or unreadable settings fall back to defaults.
        }
        return new AppSettings();
    }

    public void Save()
    {
        if (SelfTest.IsRunning || Screenshots.IsRunning) return; // automated runs never touch real settings
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Settings are a convenience; never crash over them.
        }
    }
}

public sealed class RecentFile
{
    public string Path { get; set; } = "";
    public int LastPage { get; set; } = 1;
    public DateTime Opened { get; set; }
    public bool Exists => File.Exists(Path);
}

/// <summary>A signature or initials: either typed (shown in a handwriting font) or drawn (lines in a 300 × 100 box).</summary>
public sealed class SignatureData
{
    public string? Typed { get; set; }
    public string Font { get; set; } = "Segoe Script";
    public List<double[][]>? Strokes { get; set; }
    public bool IsDrawn => Strokes is { Count: > 0 };
}
