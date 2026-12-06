using System.IO;
using System.Windows.Media.Imaging;
using WinDevices = global::Windows.Devices.Enumeration;
using WinScan = global::Windows.Devices.Scanners;
using WinStorage = global::Windows.Storage;

namespace PaperHawk.Services;

/// <summary>A scanner Windows knows about.</summary>
public sealed record ScannerInfo(string Id, string Name, bool HasFlatbed, bool HasFeeder);

/// <summary>Scanning paper with the scanners built into Windows (WIA, through Windows.Devices.Scanners), or with the
/// classic Windows scan dialog for scanners that only work there.</summary>
public static class Scanner
{
    public static async Task<List<ScannerInfo>> FindAsync()
    {
        var list = new List<ScannerInfo>();
        try
        {
            var devices = await WinDevices.DeviceInformation.FindAllAsync(WinDevices.DeviceClass.ImageScanner);
            foreach (var d in devices)
            {
                bool flatbed = false, feeder = false;
                try
                {
                    var s = await WinScan.ImageScanner.FromIdAsync(d.Id);
                    if (s != null)
                    {
                        flatbed = s.IsScanSourceSupported(WinScan.ImageScannerScanSource.Flatbed);
                        feeder = s.IsScanSourceSupported(WinScan.ImageScannerScanSource.Feeder);
                    }
                }
                catch { /* still list it */ }
                list.Add(new ScannerInfo(d.Id, d.Name, flatbed, feeder));
            }
        }
        catch (Exception) { /* no scanner support on this PC */ }
        return list;
    }

    /// <summary>Scans pages and returns them as pictures with their size in points.</summary>
    /// <param name="source">"Auto", "Flatbed" or "Feeder".</param>
    /// <param name="color">"Color", "Gray" or "BlackWhite".</param>
    public static async Task<List<(byte[] Image, double Width, double Height)>> ScanAsync(string scannerId, string source, string color, int dpi, IProgress<string>? progress = null)
    {
        var scanner = await WinScan.ImageScanner.FromIdAsync(scannerId) ?? throw new InvalidOperationException("That scanner isn't available. Check that it's on and connected.");
        var src = source switch
        {
            "Flatbed" when scanner.IsScanSourceSupported(WinScan.ImageScannerScanSource.Flatbed) => WinScan.ImageScannerScanSource.Flatbed,
            "Feeder" when scanner.IsScanSourceSupported(WinScan.ImageScannerScanSource.Feeder) => WinScan.ImageScannerScanSource.Feeder,
            _ => scanner.IsScanSourceSupported(WinScan.ImageScannerScanSource.AutoConfigured) ? WinScan.ImageScannerScanSource.AutoConfigured
                : scanner.IsScanSourceSupported(WinScan.ImageScannerScanSource.Flatbed) ? WinScan.ImageScannerScanSource.Flatbed : WinScan.ImageScannerScanSource.Feeder,
        };
        var mode = color switch { "Gray" => WinScan.ImageScannerColorMode.Grayscale, "BlackWhite" => WinScan.ImageScannerColorMode.Monochrome, _ => WinScan.ImageScannerColorMode.Color };
        void Configure(WinScan.IImageScannerFormatConfiguration f) { if (f.IsFormatSupported(WinScan.ImageScannerFormat.Png)) f.Format = WinScan.ImageScannerFormat.Png; else if (f.IsFormatSupported(WinScan.ImageScannerFormat.Jpeg)) f.Format = WinScan.ImageScannerFormat.Jpeg; }
        if (src == WinScan.ImageScannerScanSource.Flatbed && scanner.FlatbedConfiguration is { } fb)
        {
            Configure(fb);
            if (fb.IsColorModeSupported(mode)) fb.ColorMode = mode;
            fb.DesiredResolution = new WinScan.ImageScannerResolution { DpiX = dpi, DpiY = dpi };
        }
        else if (src == WinScan.ImageScannerScanSource.Feeder && scanner.FeederConfiguration is { } fd)
        {
            Configure(fd);
            if (fd.IsColorModeSupported(mode)) fd.ColorMode = mode;
            fd.DesiredResolution = new WinScan.ImageScannerResolution { DpiX = dpi, DpiY = dpi };
            fd.MaxNumberOfPages = 0; // every page in the feeder
            if (fd.CanScanDuplex) fd.Duplex = false;
        }
        var folderPath = Path.Combine(Path.GetTempPath(), "PaperHawkScan-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folderPath);
        try
        {
            var folder = await WinStorage.StorageFolder.GetFolderFromPathAsync(folderPath);
            progress?.Report("Scanning…");
            var result = await scanner.ScanFilesToFolderAsync(src, folder);
            var pages = new List<(byte[], double, double)>();
            foreach (var file in result.ScannedFiles)
            {
                var bytes = await File.ReadAllBytesAsync(file.Path);
                pages.Add(Measure(bytes, dpi));
            }
            if (pages.Count == 0) throw new InvalidOperationException("The scanner didn't send any pages. Check that there's paper in it.");
            return pages;
        }
        finally
        {
            try { Directory.Delete(folderPath, true); } catch { /* temp files are fine */ }
        }
    }

    /// <summary>The classic Windows scan dialog (works with scanners that only have WIA drivers). Returns the picture or
    /// null when cancelled.</summary>
    public static (byte[] Image, double Width, double Height)? ScanWithDialog(int dpi)
    {
        var type = Type.GetTypeFromProgID("WIA.CommonDialog") ?? throw new InvalidOperationException("Windows' scan dialog isn't available on this PC.");
        dynamic dialog = Activator.CreateInstance(type)!;
        dynamic? image;
        try
        {
            // 1 = scanner; the PNG format GUID; always select device; use common UI.
            image = dialog.ShowAcquireImage(1, 0, 0, "{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}", false, true, false);
        }
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80210064) { return null; } // cancelled
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80210015) { throw new InvalidOperationException("No scanner is connected."); }
        if (image == null) return null;
        var path = Path.Combine(Path.GetTempPath(), "PaperHawkScan-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        try
        {
            image.SaveFile(path);
            return Measure(File.ReadAllBytes(path), dpi);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    /// <summary>A scanned picture's size in points, from its resolution (falling back to <paramref name="dpi"/>).</summary>
    private static (byte[], double, double) Measure(byte[] bytes, int dpi)
    {
        var frame = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        double dx = frame.DpiX > 20 ? frame.DpiX : dpi, dy = frame.DpiY > 20 ? frame.DpiY : dpi;
        return (bytes, frame.PixelWidth / dx * 72, frame.PixelHeight / dy * 72);
    }
}
