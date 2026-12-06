using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PaperHawk.Models;

namespace PaperHawk.Views;

/// <summary>A page in the viewer: the sheet of paper, its picture (drawn by pdfium when it scrolls into view) and the
/// layers on top of it.</summary>
public sealed class RenderedPage
{
    public required PdfPage Page { get; init; }
    public required Border Paper { get; init; }
    /// <summary>The page picture, filled in when the page comes into view.</summary>
    public required Image Picture { get; init; }
    /// <summary>The pixels-per-point the picture was drawn at (0: not drawn yet).</summary>
    public double PictureScale { get; set; }
    /// <summary>Layer on top of the page, in page units: search hits, selection, comment hit areas, placement previews.</summary>
    public required Canvas Overlay { get; init; }
    /// <summary>Top layer for things you type into: form fields and the text editor. Only its children take clicks.</summary>
    public required Canvas Forms { get; init; }
}

/// <summary>Builds the sheet for a page at 100% (816 × 1056 for US Letter). Pages are always white, in light and dark
/// mode alike, the way PDF readers show them. The viewer scales the result for zoom and rotation.</summary>
public static class PageRenderer
{
    /// <param name="interactive">False for thumbnails: no clicks.</param>
    public static RenderedPage Render(PdfPage page, bool interactive)
    {
        var paper = new Border { Width = page.Width, Height = page.Height, Background = Brushes.White, ClipToBounds = true, SnapsToDevicePixels = true, IsHitTestVisible = interactive };
        var picture = new Image { Width = page.Width, Height = page.Height, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        var overlay = new Canvas { Width = page.Width, Height = page.Height, IsHitTestVisible = interactive, Background = Brushes.Transparent };
        var forms = new Canvas { Width = page.Width, Height = page.Height, IsHitTestVisible = interactive };
        var grid = new Grid();
        grid.Children.Add(picture);
        grid.Children.Add(overlay);
        grid.Children.Add(forms);
        paper.Child = grid;
        System.Windows.Automation.AutomationProperties.SetName(paper, $"Page {page.Number}");
        return new RenderedPage { Page = page, Paper = paper, Picture = picture, Overlay = overlay, Forms = forms };
    }
}
