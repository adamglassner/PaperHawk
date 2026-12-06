using System.Windows;
using System.Windows.Controls;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

/// <summary>The viewer when no PDF is open: open or drop a PDF, pick a recent one, or make a new one.</summary>
public sealed class StartView : UserControl
{
    public StartView()
    {
        var root = new StackPanel { MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 30, 0, 0) };
        var drop = new Border { CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(2), Padding = new Thickness(40, 44, 40, 40) };
        drop.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        drop.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        var inside = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var tile = new Border { Width = 76, Height = 76, CornerRadius = new CornerRadius(20), HorizontalAlignment = HorizontalAlignment.Center };
        tile.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        tile.Child = Ui.Icon(Ic.Pdf, 34, "Brush.Accent", true).Also(i => { i.HorizontalAlignment = HorizontalAlignment.Center; i.VerticalAlignment = VerticalAlignment.Center; });
        inside.Children.Add(tile);
        inside.Children.Add(new TextBlock { Text = "Open a PDF", Style = Ui.S("PageTitle"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 6) });
        inside.Children.Add(Ui.Wrap("Drop a PDF anywhere in this window, or choose one. PaperHawk opens it here to read, comment on, fill in, sign and edit.", muted: true, size: 14, lineHeight: 21).Also(t => { t.TextAlignment = TextAlignment.Center; t.MaxWidth = 460; }));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 0) };
        buttons.Children.Add(Ui.LabeledButton("Choose a PDF…", Ic.Files, FileActions.OpenWithDialog, "PrimaryButton").Also(b => b.Margin = new Thickness(0, 0, 8, 0)));
        buttons.Children.Add(Ui.LabeledButton("Create PDF", Ic.CreatePdf, () => MainWindow.Instance?.GoTo("create")).Also(b => b.Margin = new Thickness(0, 0, 8, 0)));
        buttons.Children.Add(Ui.LabeledButton("Scan", Ic.Scan, () => MainWindow.Instance?.GoTo("scan")));
        inside.Children.Add(buttons);
        drop.Child = inside;
        root.Children.Add(drop);

        var recent = App.Settings.RecentFiles.Where(r => r.Exists).Take(6).ToList();
        if (recent.Count > 0)
        {
            root.Children.Add(new TextBlock { Text = "RECENT", Style = Ui.S("SectionLabel"), Margin = new Thickness(4, 26, 0, 8) });
            var list = new StackPanel();
            foreach (var r in recent)
            {
                var path = r.Path;
                var row = new DockPanel();
                row.Children.Add(Ui.Text(When.Ago(r.Opened), muted: true, size: 12).Also(t => { t.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(t, Dock.Right); }));
                row.Children.Add(Ui.Icon(Ic.Pdf, 20, "Brush.Accent", true).Also(i => { i.Margin = new Thickness(0, 0, 12, 0); DockPanel.SetDock(i, Dock.Left); }));
                var texts = new StackPanel();
                texts.Children.Add(Ui.Text(System.IO.Path.GetFileName(path), size: 13.5, weight: FontWeights.SemiBold).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
                texts.Children.Add(Ui.Text(System.IO.Path.GetDirectoryName(path) ?? "", muted: true, size: 11.5).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
                row.Children.Add(texts);
                var b = new Button { Style = Ui.S("RowButton"), Content = row, MinHeight = 50, Padding = new Thickness(10, 4, 10, 4), ToolTip = path };
                b.Click += (_, _) => FileActions.OpenPath(path);
                list.Children.Add(b);
            }
            root.Children.Add(Ui.Card(list, new Thickness(6)));
        }
        Content = root;
    }
}
