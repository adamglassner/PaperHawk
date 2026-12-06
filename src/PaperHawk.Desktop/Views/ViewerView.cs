using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using PaperHawk.Models;
using PaperHawk.Services;

namespace PaperHawk.Views;

public enum ZoomMode { Custom, FitWidth, FitPage }
public enum PageLayout { Single, TwoPage }
public enum LeftPanel { None, Thumbnails, Bookmarks, Search }
public enum RightPanel { None, Comments, Properties }

public enum ViewerTool
{
    Select, Hand,
    // Comments (real PDF annotations)
    Note, Highlight, Underline, StrikeOut, Draw, Box,
    // Fill & Sign (drawn onto the page)
    Text, Date, Check, Cross, Signature, Initials,
    // Edit
    TextBox, Image,
    // Protect
    Redact,
}

/// <summary>One match of Find: its page, where it is and a bit of text around it.</summary>
public sealed record SearchHit(int Page, Rect[] Rects, int Block, string Before, string Match, string After);

/// <summary>
/// The PDF viewer, laid out like Acrobat: a toolbar on top, a rail with thumbnails, bookmarks and search on the left,
/// the pages in the middle with floating page and zoom controls, and comments or document properties on the right.
/// Real PDFs are drawn by pdfium as they scroll into view; sample documents are drawn from their blocks.
/// </summary>
public sealed class ViewerView : UserControl
{
    public static readonly double[] ZoomSteps = [0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0, 4.0];
    private const double PageGap = 18, PadX = 28, PadTop = 22, PadBottom = 96;
    private static readonly Color DrawColor = Color.FromRgb(0xE5, 0x48, 0x4D);
    private static readonly Color HighlightColor = Color.FromRgb(0xFF, 0xD6, 0x33);

    public PdfDocument Document { get; private set; }
    public int CurrentPage { get; private set; } = 1;
    public double Zoom { get; private set; } = 1;
    public ZoomMode ZoomMode { get; private set; } = ZoomMode.FitWidth;
    public PageLayout Layout { get; private set; } = PageLayout.Single;
    public int Rotation { get; private set; }
    public LeftPanel LeftPanel { get; private set; } = LeftPanel.Thumbnails;
    public RightPanel RightPanel { get; private set; } = RightPanel.None;
    public ViewerTool Tool { get; private set; } = ViewerTool.Select;
    public Annotation? SelectedAnnotation { get; private set; }
    public int PageCount => Document.Pages.Length;
    public int ThumbnailCount => _thumbs.Count;
    public int CommentCardCount => _commentCards.Count;
    public IReadOnlyList<SearchHit> SearchHits => _hits;
    public int SearchIndex { get; private set; } = -1;
    public string SearchQuery { get; private set; } = "";
    /// <summary>Marked-but-not-yet-applied redaction boxes, by page index.</summary>
    public IReadOnlyDictionary<int, List<Rect>> PendingRedactions => _redactions;
    public PdfSession? Session => Document.Session;

    private readonly ScrollViewer _scroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        Focusable = false,
        PanningMode = PanningMode.Both,
    };
    private readonly Border _scrollContent = new() { Padding = new Thickness(PadX, PadTop, PadX, PadBottom) };
    private readonly StackPanel _pagesHost = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly List<RenderedPage> _rendered = [];
    private readonly List<Border> _frames = [];
    private readonly List<Border> _thumbs = [];
    private readonly List<Image> _thumbPictures = [];
    private readonly Dictionary<Annotation, Border> _commentCards = [];
    private readonly List<SearchHit> _hits = [];
    private readonly Dictionary<int, List<Rect>> _redactions = [];

    private readonly ContentControl _leftHost = new() { Focusable = false };
    private readonly ContentControl _rightHost = new() { Focusable = false };
    private readonly ContentControl _banner = new() { Focusable = false };
    private readonly Border _leftPanel = new() { Width = 184, BorderThickness = new Thickness(0, 0, 1, 0) };
    private readonly Border _rightPanel = new() { Width = 304, BorderThickness = new Thickness(1, 0, 0, 0) };
    private readonly Dictionary<LeftPanel, Button> _railButtons = [];
    private readonly Dictionary<RightPanel, Button> _rightButtons = [];
    private readonly Dictionary<PageLayout, RadioButton> _layoutButtons = [];
    private readonly Dictionary<ViewerTool, RadioButton> _toolButtons = [];
    private readonly Button _docButton = new() { Style = Ui.S("BaseButton"), Padding = new Thickness(8, 6, 10, 6), Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBox _pageBox = new() { Width = 46, MinHeight = 30, Padding = new Thickness(4, 3, 4, 3), HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _pageOf = Ui.Text("", muted: true, size: 13);
    private readonly Button _zoomButton = new() { Style = Ui.S("BaseButton"), Padding = new Thickness(8, 4, 8, 4), MinHeight = 30, MinWidth = 78 };
    private readonly TextBlock _status = Ui.Text("", muted: true, size: 12);
    private readonly TextBlock _statusRight = Ui.Text("", muted: true, size: 12);
    private TextBox _searchBox = null!;
    private Button _undoButton = null!, _redoButton = null!, _saveButton = null!, _readButton = null!;
    private readonly Popup _selectionBar = new() { AllowsTransparency = true, StaysOpen = true, Placement = PlacementMode.Bottom, PopupAnimation = PopupAnimation.Fade };
    private readonly DispatcherTimer _renderTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };

    private double _pinnedOffset = double.NaN;
    private int _navVersion;
    private Point? _panStart;
    private Point _panOffset;
    private int _version;
    private bool _renderLoopRunning, _thumbLoopRunning;
    private CancellationTokenSource? _searchCts;

    // Selection (real PDFs): character indices on one page.
    private int _selPage = -1, _selAnchor = -1, _selEnd = -1;
    // Drag state for tools.
    private int _dragPage = -1;
    private Point _dragStart;
    private List<Point>? _ink;
    private FrameworkElement? _dragShape;
    private FrameworkElement? _ghost;
    private int _ghostPage = -1;

    public ViewerView(PdfDocument document, int? page = null, RightPanel? right = null)
    {
        Document = document;
        Focusable = true;
        FocusVisualStyle = null;
        if (right.HasValue) RightPanel = right.Value;
        var s = App.Settings;
        ZoomMode = s.DefaultZoom switch { "FitPage" => ZoomMode.FitPage, "100" => ZoomMode.Custom, _ => ZoomMode.FitWidth };
        Layout = s.DefaultLayout == "TwoPage" ? PageLayout.TwoPage : PageLayout.Single;
        LeftPanel = s.ShowThumbnails ? LeftPanel.Thumbnails : LeftPanel.None;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(BuildToolbar().At(0, 0));
        root.Children.Add(BuildBody().At(0, 1));
        root.Children.Add(BuildStatusBar().At(0, 2));
        Content = root;

        _scrollContent.Child = _pagesHost;
        _scroll.Content = _scrollContent;
        _scroll.SetResourceReference(BackgroundProperty, "Brush.Canvas");
        _scroll.ScrollChanged += (_, e) =>
        {
            if (e.VerticalChange != 0 || e.ExtentHeightChange != 0) TrackPage();
            if (e.VerticalChange != 0 || e.HorizontalChange != 0) _selectionBar.IsOpen = false;
            ScheduleRender();
        };
        _scroll.SizeChanged += (_, _) =>
        {
            // Too little room for the pages with both side panels open: keep the one opened last (the right one).
            if (TooNarrowForBothPanels())
            {
                Dispatcher.BeginInvoke(new Action(() => { if (TooNarrowForBothPanels()) ShowLeftPanel(LeftPanel.None); }), DispatcherPriority.Loaded);
                return;
            }
            if (ZoomMode == ZoomMode.Custom || !IsLoaded) return;
            ApplyZoom();
            // Stay on the same page after a resize, unless something else navigated in the meantime.
            int keep = CurrentPage, nav = _navVersion;
            Dispatcher.BeginInvoke(new Action(() => { if (nav == _navVersion) GoToPage(keep); }), DispatcherPriority.Loaded);
        };
        _scroll.PreviewMouseWheel += OnWheel;
        _scroll.PreviewMouseLeftButtonDown += OnPanStart;
        _scroll.PreviewMouseMove += OnPanMove;
        _scroll.PreviewMouseLeftButtonUp += OnPanEnd;
        _renderTimer.Tick += (_, _) => { _renderTimer.Stop(); _ = RenderVisibleAsync(); };
        ReadAloud.StateChanged += OnReadAloudChanged;

        Loaded += (_, _) =>
        {
            if (TooNarrowForBothPanels()) { ShowLeftPanel(LeftPanel.None); UpdateLayout(); }
            ApplyZoom();
            GoToPage(CurrentPage);
            Focus();
            ScheduleRender();
        };
        Unloaded += (_, _) =>
        {
            ReadAloud.StateChanged -= OnReadAloudChanged;
            if (Document.Session is { } sess) sess.Changed -= OnSessionChanged;
            _selectionBar.IsOpen = false;
            if (Document.Session is { FilePath: { } path }) App.Settings.Remember(path, CurrentPage);
        };

        if (ZoomMode == ZoomMode.Custom) Zoom = 1;
        ShowDocument(document, page ?? (App.Settings.ReopenAtLastPage ? document.LastPage : 1));
    }

    // ===== Documents =====

    public void ShowDocument(PdfDocument document, int page = 1)
    {
        if (Document.Session is { } old) old.Changed -= OnSessionChanged;
        bool sameSession = Document.Session != null && Document.Session == document.Session;
        Document = document;
        if (document.Session is { } sess) sess.Changed += OnSessionChanged;
        _version++;
        SelectedAnnotation = null;
        ClearSelection();
        if (!sameSession)
        {
            _hits.Clear();
            SearchIndex = -1;
            _redactions.Clear();
            if (Tool != ViewerTool.Hand) SetTool(ViewerTool.Select);
        }
        MainWindow.Instance?.SetCurrentDocument(document);
        UpdateDocButton();
        BuildPages();
        BuildBanner();
        ShowLeftPanel(LeftPanel);
        ShowRightPanel(RightPanel);
        CurrentPage = Math.Clamp(page, 1, PageCount);
        ApplyZoom();
        GoToPage(CurrentPage);
        UpdateCommands();
        UpdateStatus();
        if (sameSession && SearchQuery.Length > 0) _ = FindAsync(SearchQuery, keepIndex: true);
        ScheduleRender();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (sender is not PdfSession session || session != Document.Session) return;
        int page = CurrentPage;
        PdfDocument doc;
        try { doc = session.ToDocument(); }
        catch (Exception ex) { HawkDialog.Error("Couldn't show the changes", ex.Message); return; }
        ShowDocument(doc, Math.Min(page, doc.Pages.Length));
    }

    /// <summary>The PDF to change, making a PDF copy of a sample first if needed (asks). Null when cancelled.</summary>
    private PdfSession? Editable(string toolName)
    {
        if (Document.Session != null) return Document.Session;
        var session = FileActions.EnsureEditable(Document, toolName);
        if (session == null) return null;
        ShowDocument(session.ToDocument(), CurrentPage);
        return session;
    }

    private bool Change(Func<byte[], byte[]> change, string what)
    {
        var session = Document.Session;
        return session != null && FileActions.Apply(session, change, what);
    }

    // ===== Navigation =====

    public void GoToPage(int number)
    {
        _navVersion++;
        number = Math.Clamp(number, 1, PageCount);
        CurrentPage = number;
        UpdatePageControls();
        if (!IsLoaded) return;
        _scroll.UpdateLayout();
        var frame = _frames[number - 1];
        double y = frame.TranslatePoint(new Point(0, 0), _scrollContent).Y - PadTop + 4;
        double target = Math.Max(0, Math.Min(y, _scroll.ScrollableHeight));
        _pinnedOffset = target;
        _scroll.ScrollToVerticalOffset(target);
        ScheduleRender();
    }

    /// <summary>Scrolls so a spot on a page (page units) is in view.</summary>
    private void ShowSpot(int pageIndex, Rect area)
    {
        _navVersion++;
        CurrentPage = pageIndex + 1;
        UpdatePageControls();
        if (!IsLoaded) return;
        _scroll.UpdateLayout();
        var paper = _rendered[pageIndex].Paper;
        Point p;
        try { p = paper.TranslatePoint(new Point(area.X, area.Y), _scrollContent); }
        catch (InvalidOperationException) { GoToPage(pageIndex + 1); return; }
        double target = Math.Max(0, Math.Min(p.Y - _scroll.ViewportHeight * 0.3, _scroll.ScrollableHeight));
        _pinnedOffset = target;
        _scroll.ScrollToVerticalOffset(target);
        var px = Math.Max(0, Math.Min(p.X - _scroll.ViewportWidth * 0.3, _scroll.ScrollableWidth));
        if (p.X < _scroll.HorizontalOffset || p.X > _scroll.HorizontalOffset + _scroll.ViewportWidth - 40) _scroll.ScrollToHorizontalOffset(px);
        ScheduleRender();
    }

    public void NextPage() => GoToPage(Math.Min(PageCount, CurrentPage + (Layout == PageLayout.TwoPage ? 2 - (CurrentPage + 1) % 2 : 1)));
    public void PreviousPage() => GoToPage(Layout == PageLayout.TwoPage ? ((CurrentPage - 1) / 2 - 1) * 2 + 1 : CurrentPage - 1);

    public void SetZoom(double zoom)
    {
        ZoomMode = ZoomMode.Custom;
        Zoom = Math.Clamp(zoom, ZoomSteps[0], ZoomSteps[^1]);
        ApplyZoom();
        GoToPage(CurrentPage);
    }

    public void SetZoomMode(ZoomMode mode)
    {
        ZoomMode = mode;
        ApplyZoom();
        GoToPage(CurrentPage);
    }

    public void ZoomIn() => SetZoom(ZoomSteps.FirstOrDefault(z => z > Zoom + 0.001, ZoomSteps[^1]));
    public void ZoomOut() => SetZoom(ZoomSteps.LastOrDefault(z => z < Zoom - 0.001, ZoomSteps[0]));

    public void SetLayout(PageLayout layout)
    {
        Layout = layout;
        if (_layoutButtons.TryGetValue(layout, out var rb)) rb.IsChecked = true;
        ArrangePages();
        ApplyZoom();
        GoToPage(CurrentPage);
    }

    public void Rotate(int degrees)
    {
        Rotation = ((Rotation + degrees) % 360 + 360) % 360;
        ApplyZoom();
        GoToPage(CurrentPage);
        string tip = Document.IsReal ? " To rotate the pages in the file, use Organize pages." : "";
        Toaster.Show(Rotation == 0 ? "Pages are back the right way up." : $"View rotated {Rotation}°.{tip}");
    }

    // ===== Tools =====

    private static bool IsEditingTool(ViewerTool t) => t is not (ViewerTool.Select or ViewerTool.Hand);

    private static string ToolName(ViewerTool t) => t switch
    {
        ViewerTool.Note => "Comments",
        ViewerTool.Highlight => "Highlight",
        ViewerTool.Underline => "Underline",
        ViewerTool.StrikeOut => "Strike-through",
        ViewerTool.Draw => "Draw",
        ViewerTool.Box => "Shapes",
        ViewerTool.Text or ViewerTool.Date or ViewerTool.Check or ViewerTool.Cross => "Fill & Sign",
        ViewerTool.Signature or ViewerTool.Initials => "Fill & Sign",
        ViewerTool.TextBox or ViewerTool.Image => "Edit PDF",
        ViewerTool.Redact => "Redact",
        _ => "this tool",
    };

    public void SetTool(ViewerTool tool)
    {
        if (IsEditingTool(tool) && Document.Session == null && !SelfTest.IsRunning)
        {
            if (Editable(ToolName(tool)) == null) { tool = ViewerTool.Select; }
        }
        if ((tool == ViewerTool.Signature && App.Settings.Signature == null) || (tool == ViewerTool.Initials && App.Settings.Initials == null))
        {
            if (SelfTest.IsRunning) { if (tool == ViewerTool.Signature) App.Settings.Signature = new SignatureData { Typed = "Self Test" }; else App.Settings.Initials = new SignatureData { Typed = "ST" }; }
            else if (SignatureDialog.Ask(tool == ViewerTool.Initials) == null) tool = ViewerTool.Select;
        }
        Tool = tool;
        foreach (var (t, rb) in _toolButtons) rb.IsChecked = t == tool;
        _scroll.Cursor = tool switch
        {
            ViewerTool.Hand => Cursors.Hand,
            ViewerTool.Select or ViewerTool.Highlight or ViewerTool.Underline or ViewerTool.StrikeOut => Cursors.IBeam,
            _ => Cursors.Cross,
        };
        RemoveGhost();
        if (tool is not (ViewerTool.Select or ViewerTool.Highlight or ViewerTool.Underline or ViewerTool.StrikeOut)) ClearSelection();
        UpdateStatus();
    }

    private static string ToolHint(ViewerTool t) => t switch
    {
        ViewerTool.Note => "Click where the comment should go.",
        ViewerTool.Highlight => "Drag across text to highlight it.",
        ViewerTool.Underline => "Drag across text to underline it.",
        ViewerTool.StrikeOut => "Drag across text to strike it through.",
        ViewerTool.Draw => "Drag to draw.",
        ViewerTool.Box => "Drag to draw a box.",
        ViewerTool.Text => "Click where the text should go.",
        ViewerTool.Date => "Click to add today's date.",
        ViewerTool.Check => "Click to add a check mark.",
        ViewerTool.Cross => "Click to add an X.",
        ViewerTool.Signature => "Click to add your signature.",
        ViewerTool.Initials => "Click to add your initials.",
        ViewerTool.TextBox => "Click where the text box should go.",
        ViewerTool.Image => "Click where the picture should go.",
        ViewerTool.Redact => "Drag over what should be removed for good.",
        _ => "",
    };

    // ===== Panels =====

    private bool TooNarrowForBothPanels() => !SelfTest.IsRunning && _scroll.ActualWidth > 0 && _scroll.ActualWidth < 560 && LeftPanel != LeftPanel.None && RightPanel != RightPanel.None;

    /// <summary>True when both side panels would leave the pages less than about 600 pixels: then only one stays open.</summary>
    private bool Narrow => IsLoaded && ActualWidth > 0 && ActualWidth - 52 - _leftPanel.Width - _rightPanel.Width < 600;

    public void ShowLeftPanel(LeftPanel panel)
    {
        if (panel != LeftPanel.None && Narrow && RightPanel != RightPanel.None && !SelfTest.IsRunning) ShowRightPanel(RightPanel.None);
        LeftPanel = panel;
        foreach (var (p, b) in _railButtons) SetActive(b, p == panel);
        _leftHost.Content = panel switch
        {
            LeftPanel.Thumbnails => BuildThumbnails(),
            LeftPanel.Bookmarks => BuildBookmarks(),
            LeftPanel.Search => BuildSearchPanel(),
            _ => null,
        };
        _leftPanel.Visibility = panel == LeftPanel.None ? Visibility.Collapsed : Visibility.Visible;
        if (panel == LeftPanel.Thumbnails) _ = RenderThumbsAsync();
    }

    public void ToggleLeftPanel(LeftPanel panel) => ShowLeftPanel(LeftPanel == panel ? LeftPanel.None : panel);

    public void ShowRightPanel(RightPanel panel)
    {
        if (panel != RightPanel.None && Narrow && LeftPanel != LeftPanel.None && !SelfTest.IsRunning)
        {
            LeftPanel = LeftPanel.None;
            foreach (var (p, b) in _railButtons) SetActive(b, false);
            _leftHost.Content = null;
            _leftPanel.Visibility = Visibility.Collapsed;
        }
        RightPanel = panel;
        foreach (var (p, b) in _rightButtons) SetActive(b, p == panel);
        _commentCards.Clear();
        _rightHost.Content = panel switch
        {
            RightPanel.Comments => BuildComments(),
            RightPanel.Properties => BuildProperties(),
            _ => null,
        };
        _rightPanel.Visibility = panel == RightPanel.None ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ToggleRightPanel(RightPanel panel) => ShowRightPanel(RightPanel == panel ? RightPanel.None : panel);

    public void SelectAnnotation(Annotation? annotation)
    {
        SelectedAnnotation = annotation;
        foreach (var rp in _rendered)
            foreach (var (a, mark) in rp.Marks)
                mark.SetResourceReference(Border.BorderBrushProperty, a == annotation ? "Brush.Accent" : "Brush.Transparent");
        foreach (var (a, card) in _commentCards)
            card.SetResourceReference(Border.BorderBrushProperty, a == annotation ? "Brush.Accent" : "Brush.Border");
        if (Document.IsReal) for (int i = 0; i < _rendered.Count; i++) RefreshOverlay(i);
        if (annotation == null) return;
        if (RightPanel != RightPanel.Comments) ShowRightPanel(RightPanel.Comments);
        if (_commentCards.TryGetValue(annotation, out var c)) c.BringIntoView();
        if (Document.IsReal && !annotation.Area.IsEmpty) ShowSpot(annotation.Page.Number - 1, annotation.Area);
        else GoToPage(annotation.Page.Number);
    }

    private static void SetActive(Button b, bool active)
    {
        b.SetResourceReference(BackgroundProperty, active ? "Brush.AccentSoft" : "Brush.Transparent");
        b.SetResourceReference(ForegroundProperty, active ? "Brush.Accent" : "Brush.TextMuted");
    }

    // ===== Pages =====

    private void BuildPages()
    {
        _rendered.Clear();
        _frames.Clear();
        foreach (var page in Document.Pages)
        {
            var r = PageRenderer.Render(page, interactive: true, SelectAnnotation);
            _rendered.Add(r);
            int index = page.Number - 1;
            r.Paper.MouseLeftButtonDown += (_, e) => OnPageDown(index, e);
            r.Paper.MouseMove += (_, e) => OnPageMove(index, e);
            r.Paper.MouseLeftButtonUp += (_, e) => OnPageUp(index, e);
            r.Paper.MouseRightButtonUp += (_, e) => OnPageRightClick(index, e);
            r.Paper.MouseLeave += (_, _) => { if (_ghostPage == index) RemoveGhost(); };
            var frame = new Border
            {
                Child = r.Paper,
                Margin = new Thickness(PageGap / 2, 0, PageGap / 2, PageGap),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.22, Direction = 270 },
            };
            System.Windows.Automation.AutomationProperties.SetName(frame, $"Page {page.Number}");
            _frames.Add(frame);
            if (Document.IsReal) RefreshOverlay(index);
        }
        ArrangePages();
    }

    private void ArrangePages()
    {
        foreach (var f in _frames) (f.Parent as Panel)?.Children.Remove(f);
        _pagesHost.Children.Clear();
        int step = Layout == PageLayout.TwoPage ? 2 : 1;
        for (int i = 0; i < _frames.Count; i += step)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            for (int j = i; j < Math.Min(i + step, _frames.Count); j++) row.Children.Add(_frames[j]);
            _pagesHost.Children.Add(row);
        }
    }

    private Size RotatedPageSize(PdfPage p) => Rotation % 180 == 0 ? new Size(p.Width, p.Height) : new Size(p.Height, p.Width);

    private void ApplyZoom()
    {
        if (ZoomMode != ZoomMode.Custom)
        {
            double vw = _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : Math.Max(400, _scroll.ActualWidth);
            double vh = _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : Math.Max(300, _scroll.ActualHeight);
            if (vw <= 0 || double.IsNaN(vw)) vw = 900;
            if (vh <= 0 || double.IsNaN(vh)) vh = 700;
            int across = Layout == PageLayout.TwoPage && PageCount > 1 ? 2 : 1;
            double widest = Document.Pages.Max(p => RotatedPageSize(p).Width);
            double tallest = Document.Pages.Max(p => RotatedPageSize(p).Height);
            double fitW = (vw - PadX * 2 - PageGap * across - 22) / (widest * across);
            double fitH = (vh - PadTop - PageGap - 12) / tallest;
            Zoom = Math.Clamp(ZoomMode == ZoomMode.FitPage ? Math.Min(fitW, fitH) : fitW, 0.1, 4);
        }
        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(Zoom, Zoom));
        transform.Children.Add(new RotateTransform(Rotation));
        transform.Freeze();
        foreach (var r in _rendered) r.Paper.LayoutTransform = transform;
        var thumbRotate = new RotateTransform(Rotation);
        thumbRotate.Freeze();
        foreach (var t in _thumbs) if (t.Child is Viewbox { Child: FrameworkElement thumbPaper }) thumbPaper.LayoutTransform = thumbRotate;
        UpdateZoomButton();
        ScheduleRender();
    }

    private void TrackPage()
    {
        if (!double.IsNaN(_pinnedOffset))
        {
            if (Math.Abs(_scroll.VerticalOffset - _pinnedOffset) < 1.5) return;
            _pinnedOffset = double.NaN;
        }
        double line = _scroll.VerticalOffset + Math.Min(_scroll.ViewportHeight * 0.35, 260);
        int page = 1;
        for (int i = 0; i < _frames.Count; i++)
        {
            if (!_frames[i].IsLoaded) continue;
            double top = _frames[i].TranslatePoint(new Point(0, 0), _scrollContent).Y;
            if (top <= line) page = i + 1;
        }
        if (_scroll.VerticalOffset >= _scroll.ScrollableHeight - 1 && _scroll.ScrollableHeight > 0) page = Math.Max(page, LastVisiblePage());
        if (page != CurrentPage)
        {
            CurrentPage = page;
            UpdatePageControls();
        }
    }

    private (int First, int Last) VisibleRange()
    {
        int first = -1, last = -1;
        double top = _scroll.VerticalOffset, bottom = top + Math.Max(1, _scroll.ViewportHeight);
        for (int i = 0; i < _frames.Count; i++)
        {
            if (!_frames[i].IsLoaded) continue;
            double y = _frames[i].TranslatePoint(new Point(0, 0), _scrollContent).Y;
            double h = _frames[i].ActualHeight;
            if (y + h >= top && y <= bottom)
            {
                if (first < 0) first = i;
                last = i;
            }
        }
        if (first < 0) { first = last = CurrentPage - 1; }
        return (first, last);
    }

    private int LastVisiblePage()
    {
        int last = 1;
        double bottom = _scroll.VerticalOffset + _scroll.ViewportHeight;
        for (int i = 0; i < _frames.Count; i++)
            if (_frames[i].TranslatePoint(new Point(0, 0), _scrollContent).Y < bottom - 80) last = i + 1;
        return Layout == PageLayout.TwoPage ? Math.Max(1, last - (last + 1) % 2) : last;
    }

    // ===== Drawing real PDF pages =====

    private void ScheduleRender()
    {
        if (!Document.IsReal) return;
        _renderTimer.Stop();
        _renderTimer.Start();
    }

    /// <summary>Draws the pages in view (and one either side) at a size that stays sharp at the current zoom, and lets
    /// go of pictures far away to save memory.</summary>
    private async Task RenderVisibleAsync()
    {
        if (!Document.IsReal || !IsLoaded || _renderLoopRunning) return;
        _renderLoopRunning = true;
        try
        {
            while (true)
            {
                var session = Document.Session;
                if (session == null) return;
                int version = _version;
                double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                double scale = PdfFile.ScaleForZoom(Zoom, dpi);
                var (first, last) = VisibleRange();
                int lo = Math.Max(0, first - 1), hi = Math.Min(_rendered.Count - 1, last + 1);
                for (int i = 0; i < _rendered.Count; i++)
                    if ((i < lo - 3 || i > hi + 3) && _rendered[i].PictureScale > 0)
                    {
                        _rendered[i].Picture!.Source = null;
                        _rendered[i].PictureScale = 0;
                    }
                int next = -1;
                foreach (int i in Enumerable.Range(lo, hi - lo + 1).OrderBy(k => Math.Abs(k - (CurrentPage - 1))))
                    if (Math.Abs(_rendered[i].PictureScale - scale) > 0.001) { next = i; break; }
                if (next < 0) return;
                var file = session.File;
                BitmapSource? bmp = null;
                try { bmp = await Task.Run(() => file.Render(next, scale)); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) when (!SelfTest.IsRunning) { Toaster.Show($"Couldn't draw page {next + 1}: {ex.Message}"); _rendered[next].PictureScale = scale; continue; }
                if (version != _version || bmp == null) continue;
                _rendered[next].Picture!.Source = bmp;
                _rendered[next].PictureScale = scale;
            }
        }
        finally { _renderLoopRunning = false; }
    }

    /// <summary>Waits until the pages in view are drawn (self-test and screenshots).</summary>
    public async Task WaitForPagesAsync()
    {
        for (int i = 0; i < 200 && Document.IsReal; i++)
        {
            await RenderVisibleAsync();
            var (first, last) = VisibleRange();
            if (Enumerable.Range(first, last - first + 1).All(p => _rendered[p].PictureScale > 0)) return;
            await Task.Delay(25);
        }
    }

    private async Task RenderThumbsAsync()
    {
        if (!Document.IsReal || _thumbLoopRunning) return;
        _thumbLoopRunning = true;
        try
        {
            while (true)
            {
                var session = Document.Session;
                if (session == null || LeftPanel != LeftPanel.Thumbnails) return;
                int version = _version;
                int next = _thumbPictures.FindIndex(p => p.Source == null);
                if (next < 0) return;
                var file = session.File;
                BitmapSource? bmp = null;
                try { bmp = await Task.Run(() => file.Render(next, 0.3)); }
                catch (Exception) { /* skip */ }
                if (version != _version) continue;
                if (next < _thumbPictures.Count) _thumbPictures[next].Source = bmp ?? new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null);
            }
        }
        finally { _thumbLoopRunning = false; }
    }

    // ===== Overlays (real PDFs) =====

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static readonly Brush HitBrush = Frozen(Color.FromArgb(0x66, 0xFF, 0xD4, 0x00));
    private static readonly Brush CurrentHitBrush = Frozen(Color.FromArgb(0x99, 0xFF, 0x8A, 0x00));
    private static readonly Brush SelectionBrush = Frozen(Color.FromArgb(0x55, 0x3B, 0x82, 0xF6));
    private static readonly Brush RedactBrush = Frozen(Color.FromArgb(0xCC, 0x10, 0x10, 0x10));
    private static readonly Brush RedactEdge = Frozen(Color.FromRgb(0xE5, 0x48, 0x4D));

    private void RefreshOverlay(int index)
    {
        if (index < 0 || index >= _rendered.Count) return;
        var rp = _rendered[index];
        var canvas = rp.Overlay;
        canvas.Children.Clear();
        if (!Document.IsReal)
        {
            RefreshSampleSearch();
            AddGhostIfHere(index);
            return;
        }
        // Comment hit areas, so clicking a highlight or note on the page selects it.
        foreach (var a in rp.Page.Annotations)
        {
            if (a.Area.IsEmpty) continue;
            var area = a.Area;
            if (area.Width < 14) area = new Rect(area.X - (14 - area.Width) / 2, area.Y, 14, area.Height);
            if (area.Height < 14) area = new Rect(area.X, area.Y - (14 - area.Height) / 2, area.Width, 14);
            var hit = new Border
            {
                Width = area.Width + 4, Height = area.Height + 4, Background = Brushes.Transparent, CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(a == SelectedAnnotation ? 2 : 0), Cursor = Tool == ViewerTool.Select ? Cursors.Hand : null,
                ToolTip = $"{a.KindLabel} · {a.Author}" + (a.Text.Length > 0 ? $"\n{a.Text}" : ""),
            };
            hit.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");
            Canvas.SetLeft(hit, area.X - 2);
            Canvas.SetTop(hit, area.Y - 2);
            var target = a;
            hit.MouseLeftButtonDown += (_, e) =>
            {
                if (Tool != ViewerTool.Select) return;
                e.Handled = true;
                SelectAnnotation(target);
            };
            canvas.Children.Add(hit);
        }
        // Search hits
        for (int h = 0; h < _hits.Count; h++)
        {
            if (_hits[h].Page != index) continue;
            foreach (var r in _hits[h].Rects) canvas.Children.Add(Box(r, h == SearchIndex ? CurrentHitBrush : HitBrush));
        }
        // Selection
        if (_selPage == index && _selAnchor >= 0)
            foreach (var r in SelectionRects()) canvas.Children.Add(Box(r, SelectionBrush));
        // Redactions marked but not applied yet
        if (_redactions.TryGetValue(index, out var boxes))
            foreach (var r in boxes)
            {
                var b = Box(r, RedactBrush);
                b.BorderBrush = RedactEdge;
                b.BorderThickness = new Thickness(1.5);
                b.ToolTip = "Marked for redaction. Apply redactions to remove it for good.";
                canvas.Children.Add(b);
            }
        AddGhostIfHere(index);
    }

    private static Border Box(Rect r, Brush fill)
    {
        var b = new Border { Width = Math.Max(1, r.Width), Height = Math.Max(1, r.Height), Background = fill, IsHitTestVisible = false, CornerRadius = new CornerRadius(1.5) };
        Canvas.SetLeft(b, r.X);
        Canvas.SetTop(b, r.Y);
        return b;
    }

    private static readonly Brush SampleHit = Frozen(Color.FromRgb(0xFF, 0xD9, 0x80));
    private static readonly Brush SampleCurrentHit = Frozen(Color.FromRgb(0xFF, 0xB0, 0x5C));
    private static readonly Brush SampleMarker = Frozen(Color.FromRgb(0xFF, 0xEF, 0x8A));

    private void RefreshSampleSearch()
    {
        if (Document.IsReal) return;
        for (int p = 0; p < _rendered.Count; p++)
        {
            var rp = _rendered[p];
            for (int b = 0; b < rp.BlockWraps.Count; b++)
            {
                int hit = _hits.FindIndex(h => h.Page == p && h.Block == b);
                bool marked = rp.Page.Annotations.Any(a => a.Block == b && a.Kind == AnnotationKind.Highlight);
                rp.BlockWraps[b].Background = hit >= 0 ? (hit == SearchIndex ? SampleCurrentHit : SampleHit) : marked ? SampleMarker : Brushes.Transparent;
            }
        }
    }

    // ===== Mouse on pages =====

    private Point PagePoint(int index, MouseEventArgs e) => e.GetPosition(_rendered[index].Paper);

    private void OnPageDown(int index, MouseButtonEventArgs e)
    {
        if (Tool == ViewerTool.Hand) return;
        var p = PagePoint(index, e);
        Focus();
        if (!Document.IsReal)
        {
            if (Tool != ViewerTool.Select) { e.Handled = true; if (Editable(ToolName(Tool)) != null) Toaster.Show("Now try that again on the PDF copy."); }
            return;
        }
        switch (Tool)
        {
            case ViewerTool.Select:
            case ViewerTool.Highlight:
            case ViewerTool.Underline:
            case ViewerTool.StrikeOut:
            {
                if (e.ClickCount == 2 && Tool == ViewerTool.Select) { SelectWordAt(index, p); e.Handled = true; return; }
                SelectAnnotation(null);
                int c = NearestChar(index, p);
                _dragPage = index;
                _dragStart = p;
                if (c >= 0)
                {
                    _selPage = index;
                    _selAnchor = _selEnd = c;
                }
                else ClearSelection();
                _rendered[index].Paper.CaptureMouse();
                e.Handled = true;
                break;
            }
            case ViewerTool.Draw:
            {
                _dragPage = index;
                _ink = [p];
                var line = new Polyline { Stroke = Frozen(DrawColor), StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false };
                line.Points.Add(p);
                _dragShape = line;
                _rendered[index].Overlay.Children.Add(line);
                _rendered[index].Paper.CaptureMouse();
                e.Handled = true;
                break;
            }
            case ViewerTool.Box:
            case ViewerTool.Redact:
            {
                _dragPage = index;
                _dragStart = p;
                var rect = new Rectangle
                {
                    Stroke = Tool == ViewerTool.Redact ? RedactEdge : Frozen(DrawColor), StrokeThickness = 2,
                    Fill = Tool == ViewerTool.Redact ? RedactBrush : Brushes.Transparent, IsHitTestVisible = false,
                };
                Canvas.SetLeft(rect, p.X);
                Canvas.SetTop(rect, p.Y);
                _dragShape = rect;
                _rendered[index].Overlay.Children.Add(rect);
                _rendered[index].Paper.CaptureMouse();
                e.Handled = true;
                break;
            }
            default:
                e.Handled = true;
                RemoveGhost();
                Place(index, p);
                break;
        }
    }

    private void OnPageMove(int index, MouseEventArgs e)
    {
        var p = PagePoint(index, e);
        if (_dragPage == index && e.LeftButton == MouseButtonState.Pressed)
        {
            switch (Tool)
            {
                case ViewerTool.Select:
                case ViewerTool.Highlight:
                case ViewerTool.Underline:
                case ViewerTool.StrikeOut:
                    if (_selPage == index && _selAnchor >= 0)
                    {
                        int c = NearestChar(index, p);
                        if (c >= 0 && c != _selEnd) { _selEnd = c; RefreshOverlay(index); }
                    }
                    else if (Tool != ViewerTool.Select) ShowDragRect(index, p);
                    break;
                case ViewerTool.Draw:
                    if (_ink != null && _dragShape is Polyline line && (p - _ink[^1]).Length > 1.2) { _ink.Add(p); line.Points.Add(p); }
                    break;
                case ViewerTool.Box:
                case ViewerTool.Redact:
                    ShowDragRect(index, p);
                    break;
            }
            return;
        }
        if (Document.IsReal) MoveGhost(index, p);
    }

    private void ShowDragRect(int index, Point p)
    {
        if (_dragShape == null)
        {
            _dragShape = new Rectangle { Stroke = Frozen(HighlightColor), StrokeThickness = 1.5, Fill = Frozen(Color.FromArgb(0x55, HighlightColor.R, HighlightColor.G, HighlightColor.B)), IsHitTestVisible = false };
            _rendered[index].Overlay.Children.Add(_dragShape);
        }
        var r = new Rect(_dragStart, p);
        Canvas.SetLeft(_dragShape, r.X);
        Canvas.SetTop(_dragShape, r.Y);
        _dragShape.Width = r.Width;
        _dragShape.Height = r.Height;
    }

    private void OnPageUp(int index, MouseButtonEventArgs e)
    {
        if (_dragPage != index) return;
        var paper = _rendered[index].Paper;
        paper.ReleaseMouseCapture();
        var p = PagePoint(index, e);
        var dragRect = new Rect(_dragStart, p);
        var shape = _dragShape;
        _dragShape = null;
        _dragPage = -1;
        if (shape != null) _rendered[index].Overlay.Children.Remove(shape);
        switch (Tool)
        {
            case ViewerTool.Select:
                if (_selPage == index && _selAnchor >= 0 && _selAnchor == _selEnd && (p - _dragStart).Length < 3) ClearSelection();
                else if (_selPage == index) ShowSelectionBar();
                break;
            case ViewerTool.Highlight:
            case ViewerTool.Underline:
            case ViewerTool.StrikeOut:
            {
                var kind = Tool switch { ViewerTool.Highlight => MarkupKind.Highlight, ViewerTool.Underline => MarkupKind.Underline, _ => MarkupKind.StrikeOut };
                if (_selPage == index && _selAnchor >= 0 && SelectedText.Trim().Length > 0) Markup(kind);
                else if (dragRect.Width > 4 && dragRect.Height > 4) AddMarkup(index, kind, [dragRect], "");
                ClearSelection();
                break;
            }
            case ViewerTool.Draw:
                if (_ink != null)
                {
                    var strokes = new List<Point[]> { _ink.ToArray() };
                    _ink = null;
                    Change(b => PdfOps.AddAnnotations(b, [new NewAnnotation { Page = index, Kind = MarkupKind.Ink, Rects = [], Strokes = strokes, Author = App.Settings.AuthorName, Color = DrawColor, Width = 2 }]), "Draw");
                }
                break;
            case ViewerTool.Box:
                if (dragRect.Width > 3 && dragRect.Height > 3)
                    Change(b => PdfOps.AddAnnotations(b, [new NewAnnotation { Page = index, Kind = MarkupKind.Square, Rects = [dragRect], Author = App.Settings.AuthorName, Color = DrawColor, Width = 2 }]), "Add a box");
                break;
            case ViewerTool.Redact:
                if (dragRect.Width > 3 && dragRect.Height > 3) MarkRedaction(index, dragRect);
                break;
        }
    }

    private void OnPageRightClick(int index, MouseButtonEventArgs e)
    {
        if (!Document.IsReal) return;
        e.Handled = true;
        var menu = new ContextMenu();
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        bool hasSel = _selPage == index && SelectedText.Length > 0;
        Add("Copy   Ctrl+C", CopySelection, hasSel);
        Add("Highlight", () => Markup(MarkupKind.Highlight), hasSel);
        Add("Underline", () => Markup(MarkupKind.Underline), hasSel);
        Add("Strike through", () => Markup(MarkupKind.StrikeOut), hasSel);
        menu.Items.Add(new Separator());
        var p = PagePoint(index, e);
        Add("Add a comment here", () => Place(index, p, ViewerTool.Note));
        Add("Select all text on this page   Ctrl+A", () => SelectAllOnPage(index));
        menu.Items.Add(new Separator());
        Add("Rotate this page right", () => Change(b => PdfOps.Rotate(b, [index], 90), $"Rotate page {index + 1}"));
        Add("Delete this page", () => DeletePages([index]), PageCount > 1);
        menu.PlacementTarget = _rendered[index].Paper;
        menu.IsOpen = true;
    }

    // ===== Placing things (comments, Fill & Sign, text boxes, pictures) =====

    private const double SignatureHeight = 46, InitialsHeight = 32;

    private static (Size Size, FrameworkElement Visual)? GhostFor(ViewerTool tool)
    {
        static FrameworkElement Label(string text, double size, string font = "Segoe UI", bool bold = false, bool italic = false) => new TextBlock
        {
            Text = text, FontSize = size, FontFamily = new FontFamily(font), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            FontStyle = italic ? FontStyles.Italic : FontStyles.Normal, Foreground = Brushes.Black, Opacity = 0.75,
        };
        double fs = App.Settings.FillTextSize * PdfFile.UnitsPerPoint;
        switch (tool)
        {
            case ViewerTool.Note:
            {
                var icon = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(4), Background = Frozen(Color.FromRgb(0xFF, 0xD2, 0x4D)), Opacity = 0.85 };
                icon.Child = Ui.Icon(Ic.Comment, 14, null, true).Also(i => { i.Foreground = Frozen(Color.FromRgb(0x5A, 0x43, 0x00)); i.HorizontalAlignment = HorizontalAlignment.Center; i.VerticalAlignment = VerticalAlignment.Center; });
                return (new Size(26, 26), icon);
            }
            case ViewerTool.Date: return (new Size(fs * 6, fs * 1.4), Label(DateTime.Today.ToString("MMM d, yyyy"), fs));
            case ViewerTool.Check: return (new Size(fs * 1.3, fs * 1.4), Label("✓", fs * 1.25, "Segoe UI Symbol", true));
            case ViewerTool.Cross: return (new Size(fs * 1.3, fs * 1.4), Label("✕", fs * 1.15, "Segoe UI Symbol", true));
            case ViewerTool.Text:
            case ViewerTool.TextBox: return (new Size(fs * 4, fs * 1.4), Label("Text", fs, italic: true));
            case ViewerTool.Signature when App.Settings.Signature is { } sig:
            {
                var size = SignatureDialog.SizeFor(sig, SignatureHeight);
                return (size, SignatureDialog.Preview(sig, SignatureHeight).Also(v => v.Opacity = 0.8));
            }
            case ViewerTool.Initials when App.Settings.Initials is { } ini:
            {
                var size = SignatureDialog.SizeFor(ini, InitialsHeight);
                return (size, SignatureDialog.Preview(ini, InitialsHeight).Also(v => v.Opacity = 0.8));
            }
            case ViewerTool.Image:
            {
                var b = new Border { Width = 180, Height = 120, BorderThickness = new Thickness(1.5), BorderBrush = Frozen(DrawColor), Background = Frozen(Color.FromArgb(0x22, DrawColor.R, DrawColor.G, DrawColor.B)) };
                b.Child = Ui.Icon(Ic.Image, 26, null).Also(i => { i.Foreground = Frozen(DrawColor); i.HorizontalAlignment = HorizontalAlignment.Center; i.VerticalAlignment = VerticalAlignment.Center; });
                return (new Size(180, 120), b);
            }
            default: return null;
        }
    }

    private void MoveGhost(int index, Point p)
    {
        if (!IsEditingTool(Tool) || Tool is ViewerTool.Highlight or ViewerTool.Underline or ViewerTool.StrikeOut or ViewerTool.Draw or ViewerTool.Box or ViewerTool.Redact) return;
        if (_ghostPage != index || _ghost == null)
        {
            RemoveGhost();
            var g = GhostFor(Tool);
            if (g == null) return;
            _ghost = new Border { Width = g.Value.Size.Width, Height = g.Value.Size.Height, Child = g.Value.Visual, IsHitTestVisible = false };
            _ghostPage = index;
            _rendered[index].Overlay.Children.Add(_ghost);
        }
        var (x, y) = GhostOrigin(Tool, p, new Size(_ghost.Width, _ghost.Height));
        Canvas.SetLeft(_ghost, x);
        Canvas.SetTop(_ghost, y);
    }

    private static (double X, double Y) GhostOrigin(ViewerTool tool, Point p, Size s) => tool switch
    {
        ViewerTool.Signature or ViewerTool.Initials or ViewerTool.Image or ViewerTool.Check or ViewerTool.Cross => (p.X - s.Width / 2, p.Y - s.Height / 2),
        ViewerTool.Note => (p.X - 4, p.Y - 4),
        _ => (p.X, p.Y - s.Height * 0.7),
    };

    private void AddGhostIfHere(int index)
    {
        if (_ghost != null && _ghostPage == index && _ghost.Parent == null) _rendered[index].Overlay.Children.Add(_ghost);
    }

    private void RemoveGhost()
    {
        if (_ghost?.Parent is Panel panel) panel.Children.Remove(_ghost);
        _ghost = null;
        _ghostPage = -1;
    }

    /// <summary>What a click does with a placing tool. Public so the self-test can place things without a mouse.</summary>
    public void Place(int index, Point p, ViewerTool? tool = null)
    {
        var t = tool ?? Tool;
        if (Document.Session == null) return;
        double fsPt = App.Settings.FillTextSize;
        double fs = fsPt * PdfFile.UnitsPerPoint;
        Overlay? overlay = null;
        string what = "Add text";
        switch (t)
        {
            case ViewerTool.Note:
            {
                var text = HawkDialog.Input("Add a comment", null, SelfTest.IsRunning ? "Self-test comment" : "", "Add", multiline: true, glyph: Ic.Comment);
                if (string.IsNullOrWhiteSpace(text)) return;
                var note = new NewAnnotation { Page = index, Kind = MarkupKind.Note, Rects = [new Rect(p.X - 4, p.Y - 4, 26, 26)], Author = App.Settings.AuthorName, Text = text.Trim(), Color = Color.FromRgb(0xFF, 0xD2, 0x4D) };
                Change(b => PdfOps.AddAnnotations(b, [note]), "Add a comment");
                return;
            }
            case ViewerTool.Text:
            {
                var text = HawkDialog.Input("Add text", "It's written onto the page where you clicked, like filling in a form by hand.", SelfTest.IsRunning ? "Self-test text" : "", "Add", multiline: true, glyph: Ic.TextTool);
                if (string.IsNullOrWhiteSpace(text)) return;
                var lines = text.Replace("\r\n", "\n").Split('\n');
                double w = Math.Max(40, lines.Max(l => l.Length) * fs * 0.62);
                overlay = new Overlay { Page = index, Kind = OverlayKind.Text, Area = new Rect(p.X, p.Y - fs * 0.85, w, fs * 1.3 * lines.Length), Text = text.TrimEnd(), FontSize = fsPt };
                break;
            }
            case ViewerTool.Date:
                overlay = new Overlay { Page = index, Kind = OverlayKind.Text, Area = new Rect(p.X, p.Y - fs * 0.85, fs * 8, fs * 1.4), Text = DateTime.Today.ToString("MMM d, yyyy"), FontSize = fsPt };
                what = "Add the date";
                break;
            case ViewerTool.Check:
            case ViewerTool.Cross:
                overlay = new Overlay { Page = index, Kind = OverlayKind.Text, Area = new Rect(p.X - fs * 0.6, p.Y - fs * 0.75, fs * 1.6, fs * 1.6), Text = t == ViewerTool.Check ? "✓" : "✕", Font = "Segoe UI Symbol", FontSize = fsPt * 1.2, Bold = true };
                what = t == ViewerTool.Check ? "Add a check mark" : "Add an X";
                break;
            case ViewerTool.Signature:
            case ViewerTool.Initials:
            {
                var sig = t == ViewerTool.Signature ? App.Settings.Signature : App.Settings.Initials;
                if (sig == null) return;
                var size = SignatureDialog.SizeFor(sig, t == ViewerTool.Signature ? SignatureHeight : InitialsHeight);
                overlay = SignatureDialog.ToOverlay(sig, index, new Rect(p.X - size.Width / 2, p.Y - size.Height / 2, size.Width, size.Height));
                what = t == ViewerTool.Signature ? "Sign" : "Add initials";
                break;
            }
            case ViewerTool.TextBox:
                overlay = AskTextBox(index, p);
                what = "Add a text box";
                break;
            case ViewerTool.Image:
                overlay = AskImage(index, p);
                what = "Add a picture";
                break;
        }
        if (overlay == null) return;
        var o = overlay;
        if (Change(b => PdfOps.Stamp(b, [o]), what) && t is ViewerTool.Signature or ViewerTool.Initials or ViewerTool.Image)
            Toaster.Show("Added. Ctrl+Z undoes it if it's not in the right spot.");
    }

    private static Overlay? AskTextBox(int index, Point p)
    {
        var body = new StackPanel { Width = 400 };
        var text = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, Text = SelfTest.IsRunning ? "Self-test text box" : "" };
        body.Children.Add(HawkDialog.Field("Text", text));
        var sizes = new[] { "10", "12", "14", "18", "24", "36" };
        var size = HawkDialog.Choices(sizes, 2);
        body.Children.Add(HawkDialog.Field("Size", size));
        var colors = new (string Name, Color C)[] { ("Black", Colors.Black), ("Gray", Color.FromRgb(0x55, 0x55, 0x55)), ("Red", Color.FromRgb(0xC4, 0x2F, 0x3D)), ("Blue", Color.FromRgb(0x1E, 0x40, 0xAF)), ("Green", Color.FromRgb(0x1F, 0x7A, 0x55)) };
        var color = HawkDialog.Choices(colors.Select(c => c.Name), 0);
        body.Children.Add(HawkDialog.Field("Color", color));
        var bold = HawkDialog.Check("Bold");
        body.Children.Add(bold);
        if (!HawkDialog.Form("Add a text box", "The text is added to the page where you clicked.", body, "Add", Ic.TextTool, () => text.Text.Trim().Length > 0)) return null;
        double pt = double.Parse(size.SelectedText, System.Globalization.CultureInfo.InvariantCulture);
        double u = pt * PdfFile.UnitsPerPoint;
        var lines = text.Text.Replace("\r\n", "\n").Split('\n');
        double w = Math.Max(40, lines.Max(l => l.Length) * u * 0.6);
        return new Overlay { Page = index, Kind = OverlayKind.Text, Area = new Rect(p.X, p.Y - u * 0.85, w, u * 1.35 * lines.Length), Text = text.Text.TrimEnd(), FontSize = pt, Color = colors[color.SelectedIndex].C, Bold = bold.IsChecked == true };
    }

    private static Overlay? AskImage(int index, Point p)
    {
        string? path = SelfTest.IsRunning ? null : FileActions.PickFiles(FileActions.ImageFilter, false, "Choose a picture").FirstOrDefault();
        byte[] bytes;
        if (path == null)
        {
            if (!SelfTest.IsRunning) return null;
            bytes = SelfTestPicture();
        }
        else
        {
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception ex) { HawkDialog.Error("Couldn't read that picture", ex.Message); return null; }
        }
        double w, h;
        try
        {
            var frame = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            double aspect = frame.PixelHeight / (double)Math.Max(1, frame.PixelWidth);
            w = 220;
            h = w * aspect;
            if (h > 300) { h = 300; w = h / aspect; }
        }
        catch (Exception ex) { HawkDialog.Error("Couldn't read that picture", ex.Message); return null; }
        return new Overlay { Page = index, Kind = OverlayKind.Image, Area = new Rect(p.X - w / 2, p.Y - h / 2, w, h), Image = bytes };
    }

    internal static byte[] SelfTestPicture()
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Brushes.SteelBlue, null, new Rect(0, 0, 120, 80));
            dc.DrawEllipse(Brushes.Gold, null, new Point(40, 30), 16, 16);
        }
        var rtb = new RenderTargetBitmap(120, 80, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(v);
        return Printing.Encode(rtb, jpeg: false);
    }

    // ===== Text selection (real PDFs) =====

    private PdfChar[] Chars(int index)
    {
        try { return Document.Session?.File.Characters(index) ?? []; }
        catch { return []; }
    }

    private int NearestChar(int index, Point p)
    {
        var chars = Chars(index);
        int best = -1;
        double bestD = double.MaxValue;
        for (int i = 0; i < chars.Length; i++)
        {
            var b = chars[i].Box;
            if (b.Width <= 0 && b.Height <= 0) continue;
            double dx = p.X < b.Left ? b.Left - p.X : p.X > b.Right ? p.X - b.Right : 0;
            double dy = p.Y < b.Top ? b.Top - p.Y : p.Y > b.Bottom ? p.Y - b.Bottom : 0;
            double d = dx + dy * 3;
            if (d < bestD) { bestD = d; best = i; }
        }
        return bestD < 60 ? best : -1;
    }

    public string SelectedText
    {
        get
        {
            if (_selPage < 0 || _selAnchor < 0) return "";
            var chars = Chars(_selPage);
            int a = Math.Min(_selAnchor, _selEnd), b = Math.Max(_selAnchor, _selEnd);
            if (b >= chars.Length) return "";
            return PdfFile.CharsToText(chars[a..(b + 1)]);
        }
    }

    /// <summary>Selects characters <paramref name="from"/> to <paramref name="to"/> on a page (self-test).</summary>
    public void SelectText(int index, int from, int to)
    {
        _selPage = index;
        _selAnchor = from;
        _selEnd = to;
        RefreshOverlay(index);
    }

    public void SelectAllOnPage(int index)
    {
        var chars = Chars(index);
        if (chars.Length == 0) { Toaster.Show("This page has no text. If it's a scan, recognize its text first (Scan & OCR)."); return; }
        SelectText(index, 0, chars.Length - 1);
        ShowSelectionBar();
    }

    private void SelectWordAt(int index, Point p)
    {
        var chars = Chars(index);
        int c = NearestChar(index, p);
        if (c < 0) return;
        int a = c, b = c;
        while (a > 0 && char.IsLetterOrDigit(chars[a - 1].C)) a--;
        while (b < chars.Length - 1 && char.IsLetterOrDigit(chars[b + 1].C)) b++;
        SelectText(index, a, b);
        ShowSelectionBar();
    }

    private List<Rect> SelectionRects()
    {
        if (_selPage < 0) return [];
        var chars = Chars(_selPage);
        int a = Math.Min(_selAnchor, _selEnd), b = Math.Max(_selAnchor, _selEnd);
        if (a < 0 || b >= chars.Length) return [];
        return MergeLines(chars[a..(b + 1)].Where(c => !char.IsWhiteSpace(c.C) && c.Box.Width > 0).Select(c => c.Box));
    }

    /// <summary>Joins character boxes into one box per line.</summary>
    public static List<Rect> MergeLines(IEnumerable<Rect> boxes)
    {
        var lines = new List<Rect>();
        foreach (var r in boxes)
        {
            if (lines.Count > 0)
            {
                var last = lines[^1];
                double mid = r.Top + r.Height / 2;
                if (mid > last.Top && mid < last.Bottom && r.Left > last.Left - r.Height)
                {
                    last.Union(r);
                    lines[^1] = last;
                    continue;
                }
            }
            lines.Add(r);
        }
        return lines;
    }

    private void ClearSelection()
    {
        int page = _selPage;
        _selPage = _selAnchor = _selEnd = -1;
        _selectionBar.IsOpen = false;
        if (page >= 0) RefreshOverlay(page);
    }

    private void ShowSelectionBar()
    {
        var rects = SelectionRects();
        if (rects.Count == 0 || SelfTest.IsRunning) return;
        var bounds = rects[0];
        foreach (var r in rects) bounds.Union(r);
        var bar = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(4), BorderThickness = new Thickness(1), Margin = new Thickness(6), Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.25 } };
        bar.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        bar.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Ui.IconAction(Ic.Copy, "Copy (Ctrl+C)", CopySelection, 14));
        row.Children.Add(Ui.IconAction(Ic.Highlight, "Highlight", () => Markup(MarkupKind.Highlight), 14));
        row.Children.Add(Ui.IconAction(Ic.Underline, "Underline", () => Markup(MarkupKind.Underline), 14));
        row.Children.Add(Ui.IconAction(Ic.Strike, "Strike through", () => Markup(MarkupKind.StrikeOut), 14));
        row.Children.Add(Ui.IconAction(Ic.Comment, "Highlight and comment", () =>
        {
            var text = HawkDialog.Input("Add a comment", $"On: “{Shorten(SelectedText, 80)}”", "", "Add", multiline: true, glyph: Ic.Comment);
            if (text != null) Markup(MarkupKind.Highlight, text.Trim());
        }, 14));
        row.Children.Add(Ui.IconAction(Ic.ReadAloud, "Read aloud", () => _ = SpeakAsync(SelectedText), 14));
        bar.Child = row;
        _selectionBar.Child = bar;
        _selectionBar.PlacementTarget = _rendered[_selPage].Paper;
        _selectionBar.PlacementRectangle = bounds;
        _selectionBar.IsOpen = false;
        _selectionBar.IsOpen = true;
    }

    private static string Shorten(string s, int max) { s = s.Replace('\n', ' ').Trim(); return s.Length > max ? s[..(max - 1)] + "…" : s; }

    public void CopySelection()
    {
        var text = SelectedText;
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); Toaster.Show("Copied."); }
        catch (Exception) { Toaster.Show("Couldn't reach the clipboard. Try again."); }
    }

    /// <summary>Highlights, underlines or strikes through the selected text (a real PDF comment).</summary>
    public void Markup(MarkupKind kind, string comment = "")
    {
        if (_selPage < 0) return;
        var rects = SelectionRects();
        int page = _selPage;
        ClearSelection();
        if (rects.Count > 0) AddMarkup(page, kind, rects, comment);
    }

    private void AddMarkup(int page, MarkupKind kind, IReadOnlyList<Rect> rects, string comment)
    {
        var color = kind == MarkupKind.Highlight ? HighlightColor : DrawColor;
        string what = kind switch { MarkupKind.Highlight => "Highlight", MarkupKind.Underline => "Underline", _ => "Strike through" };
        var annotation = new NewAnnotation { Page = page, Kind = kind, Rects = rects.ToArray(), Author = App.Settings.AuthorName, Text = comment, Color = color };
        Change(b => PdfOps.AddAnnotations(b, [annotation]), what);
    }

    // ===== Redaction =====

    public void MarkRedaction(int page, Rect area)
    {
        if (!_redactions.TryGetValue(page, out var list)) _redactions[page] = list = [];
        list.Add(area);
        RefreshOverlay(page);
        BuildBanner();
    }

    public void ClearRedactions()
    {
        var pages = _redactions.Keys.ToList();
        _redactions.Clear();
        foreach (var p in pages) RefreshOverlay(p);
        BuildBanner();
    }

    public bool ApplyRedactions(bool ask = true)
    {
        if (_redactions.Count == 0 || Document.Session == null) return false;
        int count = _redactions.Values.Sum(l => l.Count);
        if (ask && !HawkDialog.Confirm("Apply redactions?",
            $"PaperHawk will black out {count} area{(count == 1 ? "" : "s")} for good. The {(_redactions.Count == 1 ? "page" : $"{_redactions.Count} pages")} with redactions become pictures, so the text under the boxes can't be copied or recovered. You can undo this until you save.",
            "Apply redactions", "Cancel", Ic.Redact, danger: true)) return false;
        var boxes = _redactions.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        var pages = new HashSet<int>(boxes.Keys);
        _redactions.Clear();
        bool ok = Change(b => PdfOps.Rasterize(b, pages, 200, 100, boxes), "Apply redactions");
        if (ok) { Toaster.Show("Redacted. Save to keep it that way."); SetTool(ViewerTool.Select); }
        BuildBanner();
        return ok;
    }

    // ===== Pages (quick actions) =====

    private void DeletePages(IReadOnlyList<int> pages)
    {
        if (!HawkDialog.Confirm(pages.Count == 1 ? $"Delete page {pages[0] + 1}?" : $"Delete {pages.Count} pages?", "You can undo this until you save.", "Delete", "Cancel", Ic.Delete, danger: true)) return;
        Change(b => PdfOps.Delete(b, pages), pages.Count == 1 ? $"Delete page {pages[0] + 1}" : "Delete pages");
    }

    // ===== Find =====

    public void FocusSearch()
    {
        _searchBox.Focus();
        _searchBox.SelectAll();
    }

    /// <summary>Finds every match of <paramref name="query"/> (case-insensitive) and jumps to the first one.</summary>
    public async Task FindAsync(string query, bool keepIndex = false)
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        query = query.Trim();
        SearchQuery = query;
        if (_searchBox.Text.Trim() != query) _searchBox.Text = query;
        int oldIndex = SearchIndex;
        _hits.Clear();
        SearchIndex = -1;
        if (query.Length == 0) { RefreshAllOverlays(); UpdateSearchPanel(); return; }
        if (LeftPanel != LeftPanel.Search) ShowLeftPanel(LeftPanel.Search);
        UpdateSearchPanel(searching: true);
        if (Document.IsReal)
        {
            var file = Document.Session!.File;
            int version = _version;
            for (int p = 0; p < PageCount; p++)
            {
                int page = p;
                List<SearchHit> found;
                try { found = await Task.Run(() => FindOnPage(file, page, query), cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (Exception) { continue; }
                if (cts.IsCancellationRequested || version != _version) return;
                _hits.AddRange(found);
                if (p % 10 == 9) UpdateSearchPanel(searching: true);
            }
        }
        else
        {
            foreach (var page in Document.Pages)
                for (int b = 0; b < page.Blocks.Length; b++)
                {
                    string text = page.Blocks[b].PlainText;
                    int at = text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
                    if (at < 0) continue;
                    _hits.Add(MakeHit(page.Number - 1, [], b, text, at, query.Length));
                }
        }
        if (cts.IsCancellationRequested) return;
        SearchIndex = _hits.Count == 0 ? -1 : keepIndex ? Math.Clamp(oldIndex, 0, _hits.Count - 1) : FirstHitFrom(CurrentPage - 1);
        RefreshAllOverlays();
        UpdateSearchPanel();
        if (SearchIndex >= 0) ShowHit(SearchIndex);
        else if (!keepIndex) Toaster.Show($"No matches for “{query}”.");
    }

    private int FirstHitFrom(int pageIndex)
    {
        int i = _hits.FindIndex(h => h.Page >= pageIndex);
        return i < 0 ? 0 : i;
    }

    private static List<SearchHit> FindOnPage(PdfFile file, int page, string query)
    {
        var chars = file.Characters(page);
        var hits = new List<SearchHit>();
        if (chars.Length == 0) return hits;
        // One entry per character so matches map back to boxes; line breaks count as spaces.
        var text = new string(chars.Select(c => c.C is '\r' or '\n' ? ' ' : c.C).ToArray());
        int from = 0;
        while (from < text.Length)
        {
            int at = text.IndexOf(query, from, StringComparison.CurrentCultureIgnoreCase);
            if (at < 0) break;
            var rects = MergeLines(chars.Skip(at).Take(query.Length).Where(c => !char.IsWhiteSpace(c.C) && c.Box.Width > 0).Select(c => c.Box));
            hits.Add(MakeHit(page, rects.ToArray(), -1, text, at, query.Length));
            from = at + Math.Max(1, query.Length);
        }
        return hits;
    }

    private static SearchHit MakeHit(int page, Rect[] rects, int block, string text, int at, int length)
    {
        length = Math.Min(length, text.Length - at);
        int s = Math.Max(0, at - 40), e = Math.Min(text.Length, at + length + 60);
        string before = (s > 0 ? "…" : "") + text[s..at].TrimStart();
        string after = text[(at + length)..e].TrimEnd() + (e < text.Length ? "…" : "");
        return new SearchHit(page, rects, block, before.Replace('\n', ' '), text.Substring(at, length), after.Replace('\n', ' '));
    }

    public void FindNext() { if (_hits.Count > 0) ShowHit((SearchIndex + 1) % _hits.Count); }
    public void FindPrevious() { if (_hits.Count > 0) ShowHit((SearchIndex - 1 + _hits.Count) % _hits.Count); }

    private void ShowHit(int index)
    {
        int old = SearchIndex;
        SearchIndex = index;
        var hit = _hits[index];
        if (Document.IsReal)
        {
            if (old >= 0 && old < _hits.Count) RefreshOverlay(_hits[old].Page);
            RefreshOverlay(hit.Page);
            ShowSpot(hit.Page, hit.Rects.Length > 0 ? hit.Rects[0] : new Rect(0, 0, 1, 1));
        }
        else
        {
            RefreshSampleSearch();
            GoToPage(hit.Page + 1);
            if (hit.Block >= 0 && hit.Block < _rendered[hit.Page].BlockWraps.Count)
            {
                var wrap = _rendered[hit.Page].BlockWraps[hit.Block];
                Dispatcher.BeginInvoke(new Action(() => wrap.BringIntoView()), DispatcherPriority.Loaded);
            }
        }
        UpdateSearchPanel();
    }

    private void RefreshAllOverlays()
    {
        if (Document.IsReal) for (int i = 0; i < _rendered.Count; i++) RefreshOverlay(i);
        else RefreshSampleSearch();
    }

    // ===== Read aloud =====

    public string PageText(int index)
    {
        if (Document.Session is { } s)
        {
            try { return s.File.Text(index); } catch { return ""; }
        }
        return string.Join("\n", Document.Pages[index].Blocks.Select(b => b.PlainText).Where(t => t.Trim().Length > 0));
    }

    private async Task SpeakAsync(string text)
    {
        try { await ReadAloud.SpeakAsync(text); }
        catch (Exception ex) { HawkDialog.Error("Couldn't read aloud", ex.Message); }
    }

    private void ToggleReadAloud()
    {
        if (ReadAloud.IsSpeaking) { ReadAloud.Stop(); return; }
        _ = SpeakAsync(_selPage >= 0 && SelectedText.Length > 0 ? SelectedText : PageText(CurrentPage - 1));
    }

    private void OnReadAloudChanged(object? sender, EventArgs e)
    {
        if (_readButton == null) return;
        _readButton.Content = Ui.Icon(ReadAloud.IsSpeaking ? Ic.Dismiss : Ic.ReadAloud, 16);
        _readButton.ToolTip = ReadAloud.IsSpeaking ? "Stop reading" : "Read this page aloud";
    }

    // ===== Mouse and keyboard =====

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (e.Delta > 0) ZoomIn(); else ZoomOut();
    }

    private void OnPanStart(object sender, MouseButtonEventArgs e)
    {
        if (Tool != ViewerTool.Hand) return;
        _panStart = e.GetPosition(_scroll);
        _panOffset = new Point(_scroll.HorizontalOffset, _scroll.VerticalOffset);
        _scroll.CaptureMouse();
        e.Handled = true;
    }

    private void OnPanMove(object sender, MouseEventArgs e)
    {
        if (_panStart is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(_scroll);
        _scroll.ScrollToHorizontalOffset(_panOffset.X - (p.X - start.X));
        _scroll.ScrollToVerticalOffset(_panOffset.Y - (p.Y - start.Y));
    }

    private void OnPanEnd(object sender, MouseButtonEventArgs e)
    {
        if (_panStart == null) return;
        _panStart = null;
        _scroll.ReleaseMouseCapture();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        bool inText = e.OriginalSource is TextBox;
        bool handled = true;
        if (mods == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.F: FocusSearch(); break;
                case Key.S: SaveCommand(); break;
                case Key.P: PrintCommand(); break;
                case Key.Z when !inText: Session?.Undo(); break;
                case Key.Y when !inText: Session?.Redo(); break;
                case Key.C when !inText && _selPage >= 0: CopySelection(); break;
                case Key.A when !inText && Document.IsReal: SelectAllOnPage(CurrentPage - 1); break;
                case Key.OemPlus or Key.Add when !inText: ZoomIn(); break;
                case Key.OemMinus or Key.Subtract when !inText: ZoomOut(); break;
                case Key.D0 or Key.NumPad0 when !inText: SetZoomMode(ZoomMode.FitPage); break;
                case Key.D1 or Key.NumPad1 when !inText: SetZoom(1); break;
                case Key.D2 or Key.NumPad2 when !inText: SetZoomMode(ZoomMode.FitWidth); break;
                default: handled = false; break;
            }
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            switch (e.Key)
            {
                case Key.S: SaveAsCommand(); break;
                case Key.Z when !inText: Session?.Redo(); break;
                default: handled = false; break;
            }
        }
        else if (e.Key == Key.F3) { if (mods == ModifierKeys.Shift) FindPrevious(); else FindNext(); }
        else if (inText) handled = false;
        else if (mods == ModifierKeys.None)
        {
            switch (e.Key)
            {
                case Key.PageDown or Key.Right: NextPage(); break;
                case Key.PageUp or Key.Left: PreviousPage(); break;
                case Key.Home: GoToPage(1); break;
                case Key.End: GoToPage(PageCount); break;
                case Key.H: SetTool(Tool == ViewerTool.Hand ? ViewerTool.Select : ViewerTool.Hand); break;
                case Key.V: SetTool(ViewerTool.Select); break;
                case Key.Delete when SelectedAnnotation != null && Document.IsReal: DeleteComment(SelectedAnnotation); break;
                case Key.Escape:
                    if (_selPage >= 0) ClearSelection();
                    else if (Tool != ViewerTool.Select && Tool != ViewerTool.Hand) SetTool(ViewerTool.Select);
                    else SelectAnnotation(null);
                    break;
                default: handled = false; break;
            }
        }
        else handled = false;
        e.Handled = handled;
        base.OnPreviewKeyDown(e);
    }

    // ===== Commands =====

    public void SaveCommand()
    {
        if (Session is { } s) FileActions.Save(s);
        else Toaster.Show("Sample documents are built in, so there's nothing to save. Use Save a copy as PDF in the ⋯ menu.");
    }

    public void SaveAsCommand()
    {
        if (Session is { } s) { FileActions.SaveAs(s); return; }
        var copy = FileActions.EnsureEditable(Document, "Save as");
        if (copy != null) { ShowDocument(copy.ToDocument(), CurrentPage); FileActions.SaveAs(copy); }
    }

    public void PrintCommand()
    {
        try { Printing.Print(Document, CurrentPage); }
        catch (Exception ex) { HawkDialog.Error("Couldn't print", ex.Message); }
    }

    private void EditProperties()
    {
        var session = Editable("Document properties");
        if (session == null) return;
        var d = Document;
        var body = new StackPanel { Width = 400 };
        var title = new TextBox { Text = d.Title };
        var author = new TextBox { Text = d.Author };
        var subject = new TextBox { Text = d.Subject };
        var keywords = new TextBox { Text = d.Keywords };
        body.Children.Add(HawkDialog.Field("Title", title));
        body.Children.Add(HawkDialog.Field("Author", author));
        body.Children.Add(HawkDialog.Field("Subject", subject));
        body.Children.Add(HawkDialog.Field("Keywords", keywords, "Separate keywords with commas."));
        if (!HawkDialog.Form("Document properties", "Shown in File Explorer, search and other PDF apps.", body, "Save", Ic.Properties)) return;
        Change(b => PdfOps.SetInfo(b, title.Text.Trim(), author.Text.Trim(), subject.Text.Trim(), keywords.Text.Trim()), "Change document properties");
    }

    private void EditComment(Annotation a)
    {
        var text = HawkDialog.Input("Edit comment", null, a.Text, "Save", multiline: true, glyph: Ic.Comment);
        if (text == null) return;
        Change(b => PdfOps.SetAnnotationText(b, a.Page.Number - 1, a.Index, text.Trim()), "Edit comment");
    }

    public void DeleteComment(Annotation a)
    {
        if (!Document.IsReal || a.Index < 0) return;
        if (Change(b => PdfOps.RemoveAnnotation(b, a.Page.Number - 1, a.Index), "Delete comment"))
            Toaster.Show("Comment deleted. Ctrl+Z brings it back.");
    }

    private void ShowMoreMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        var w = MainWindow.Instance;
        Add("Open a PDF…   Ctrl+O", FileActions.OpenWithDialog);
        Add(Document.IsReal ? "Save as…   Ctrl+Shift+S" : "Save a copy as PDF…", SaveAsCommand);
        Add("Print…   Ctrl+P", PrintCommand);
        menu.Items.Add(new Separator());
        Add("Organize pages", () => w?.GoTo("organize"));
        Add("Export (pictures, text)", () => w?.GoTo("export"));
        Add("Compress…", () => CompressDialog.Show(Document));
        Add("Protect with a password", () => w?.GoTo("protect"));
        Add("Recognize text (OCR)", () => w?.GoTo("scan"));
        menu.Items.Add(new Separator());
        Add("Document properties…", EditProperties);
        if (Document.IsReal) Add("Close document", () => w?.CloseDocument(Document));
        menu.IsOpen = true;
    }

    private void UpdateCommands()
    {
        var s = Session;
        if (_undoButton == null) return;
        _undoButton.IsEnabled = s?.CanUndo == true;
        _redoButton.IsEnabled = s?.CanRedo == true;
        _undoButton.ToolTip = s?.UndoText is { } u ? $"Undo {u.ToLowerInvariant()} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        _redoButton.ToolTip = s?.RedoText is { } r ? $"Redo {r.ToLowerInvariant()} (Ctrl+Y)" : "Redo (Ctrl+Y)";
        _saveButton.ToolTip = s == null ? "Save a copy as PDF" : s.IsDirty ? "Save changes (Ctrl+S)" : "Saved";
        _saveButton.SetResourceReference(ForegroundProperty, s?.IsDirty == true ? "Brush.Accent" : "Brush.Text");
    }

    // ===== Toolbar =====

    private FrameworkElement BuildToolbar()
    {
        var bar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 8, 14, 8) };
        bar.SetResourceReference(Border.BackgroundProperty, "Brush.Bg");
        bar.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var rows = new StackPanel();
        var dock = new DockPanel();

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var search = Ui.SearchField("Find in document…", out _searchBox, 200);
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (_searchBox.Text.Trim() == SearchQuery && _hits.Count > 0) { if (Keyboard.Modifiers == ModifierKeys.Shift) FindPrevious(); else FindNext(); }
            else _ = FindAsync(_searchBox.Text);
        };
        right.Children.Add(search.Also(s => s.Margin = new Thickness(0, 0, 6, 0)));
        _undoButton = Ui.IconAction(Ic.Undo, "Undo (Ctrl+Z)", () => Session?.Undo(), 16);
        _redoButton = Ui.IconAction(Ic.Redo, "Redo (Ctrl+Y)", () => Session?.Redo(), 16);
        _saveButton = Ui.IconAction(Ic.Save, "Save (Ctrl+S)", SaveCommand, 16);
        _readButton = Ui.IconAction(Ic.ReadAloud, "Read this page aloud", ToggleReadAloud, 16);
        right.Children.Add(_undoButton);
        right.Children.Add(_redoButton);
        right.Children.Add(_saveButton);
        right.Children.Add(Ui.IconAction(Ic.Print, "Print (Ctrl+P)", PrintCommand, 16));
        right.Children.Add(_readButton);
        var more = Ui.IconAction(Ic.More, "More", () => { }, 16);
        more.Click += (_, _) => ShowMoreMenu(more);
        right.Children.Add(more);
        right.Children.Add(Ui.Separator().Also(s => { s.Height = 22; s.Margin = new Thickness(6, 4, 6, 4); }));
        right.Children.Add(PanelButton(RightPanel.Comments, Ic.Comments, "Comments"));
        right.Children.Add(PanelButton(RightPanel.Properties, Ic.Info, "Document properties"));
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);

        _docButton.Click += (_, _) => ShowDocumentMenu();
        System.Windows.Automation.AutomationProperties.SetName(_docButton, "Switch document");
        DockPanel.SetDock(_docButton, Dock.Left);
        dock.Children.Add(_docButton);

        // Second row: the tools.
        var groups = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 8, 0, 0) };
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        tools.Children.Add(ToolRadio(ViewerTool.Select, Ic.Cursor, "Select text (V)"));
        tools.Children.Add(ToolRadio(ViewerTool.Hand, Ic.Hand, "Hand tool: drag to move around (H)"));
        groups.Children.Add(Group(tools));

        var markup = new StackPanel { Orientation = Orientation.Horizontal };
        markup.Children.Add(ToolRadio(ViewerTool.Note, Ic.Comment, "Add a comment"));
        markup.Children.Add(ToolRadio(ViewerTool.Highlight, Ic.Highlight, "Highlight text"));
        markup.Children.Add(ToolRadio(ViewerTool.Underline, Ic.Underline, "Underline text"));
        markup.Children.Add(ToolRadio(ViewerTool.StrikeOut, Ic.Strike, "Strike through text"));
        markup.Children.Add(ToolRadio(ViewerTool.Draw, Ic.Draw, "Draw"));
        markup.Children.Add(ToolRadio(ViewerTool.Box, Ic.Shapes, "Draw a box"));
        groups.Children.Add(Group(markup));

        var work = new StackPanel { Orientation = Orientation.Horizontal };
        Button? sign = null, edit = null;
        sign = Ui.LabeledButton("Fill & Sign", Ic.Signature, () => ShowFillSignMenu(sign!));
        sign.Margin = new Thickness(0, 0, 6, 0);
        edit = Ui.LabeledButton("Edit", Ic.Edit, () => ShowEditMenu(edit!), "PrimaryButton");
        work.Children.Add(sign);
        work.Children.Add(edit);
        groups.Children.Add(work);
        // The first row's last child fills it (nothing else to add), so give it an empty filler.
        dock.Children.Add(new Border());
        rows.Children.Add(dock);
        rows.Children.Add(new Border { Height = 1, Margin = new Thickness(-14, 8, -14, 0) }.Also(b => b.SetResourceReference(Border.BackgroundProperty, "Brush.Border")));
        rows.Children.Add(groups);
        bar.Child = rows;
        return bar;
    }

    private void ShowFillSignMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Add(string header, ViewerTool tool)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => SetTool(tool);
            menu.Items.Add(item);
        }
        Add("Add text", ViewerTool.Text);
        Add("Add today's date", ViewerTool.Date);
        Add("Add a check mark  ✓", ViewerTool.Check);
        Add("Add an X  ✕", ViewerTool.Cross);
        menu.Items.Add(new Separator());
        Add(App.Settings.Signature == null ? "Create and add your signature…" : "Add your signature", ViewerTool.Signature);
        Add(App.Settings.Initials == null ? "Create and add your initials…" : "Add your initials", ViewerTool.Initials);
        var change = new MenuItem { Header = "Change your signature…" };
        change.Click += (_, _) => { if (SignatureDialog.Ask(false, App.Settings.Signature) != null) SetTool(ViewerTool.Signature); };
        menu.Items.Add(change);
        menu.Items.Add(new Separator());
        var size = new MenuItem { Header = $"Text size: {App.Settings.FillTextSize:0} pt…" };
        size.Click += (_, _) =>
        {
            double[] options = [8, 9, 10, 11, 12, 14, 16, 20];
            var choices = HawkDialog.Choices(options.Select(o => o.ToString("0")), Math.Max(0, Array.IndexOf(options, App.Settings.FillTextSize)));
            if (HawkDialog.Form("Text size", "For text, dates and marks added with Fill & Sign.", choices, "Save", Ic.TextTool))
            {
                App.Settings.FillTextSize = options[choices.SelectedIndex];
                App.Settings.Save();
            }
        };
        menu.Items.Add(size);
        menu.IsOpen = true;
    }

    private void ShowEditMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Add a text box", () => SetTool(ViewerTool.TextBox));
        Add("Add a picture", () => SetTool(ViewerTool.Image));
        menu.Items.Add(new Separator());
        Add("Watermark, page numbers, header and footer…", () => MainWindow.Instance?.GoTo("edit"));
        Add("Redact (black out)", () => SetTool(ViewerTool.Redact));
        Add("Organize pages", () => MainWindow.Instance?.GoTo("organize"));
        Add("Document properties…", EditProperties);
        menu.Items.Add(new Separator());
        Add("Edit the existing text (coming soon)", () => Toaster.Soon("Editing the text already in a PDF"));
        menu.IsOpen = true;
    }

    private static FrameworkElement Group(UIElement content)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(content);
        sp.Children.Add(Ui.Separator().Also(s => { s.Margin = new Thickness(8, 4, 8, 4); s.Height = 22; }));
        return sp;
    }

    private RadioButton ToolRadio(ViewerTool tool, string glyph, string tip)
    {
        var rb = new RadioButton
        {
            Style = Ui.S("ChipRadio"), GroupName = "ViewerTool" + GetHashCode(), IsChecked = tool == Tool, ToolTip = tip,
            Content = Ui.Icon(glyph, 15), Margin = new Thickness(0, 0, 4, 0), Padding = new Thickness(0),
        };
        rb.Click += (_, _) => { if (Tool != tool) SetTool(tool); else rb.IsChecked = true; };
        System.Windows.Automation.AutomationProperties.SetName(rb, tip);
        _toolButtons[tool] = rb;
        return rb;
    }

    private Button PanelButton(RightPanel panel, string glyph, string tip)
    {
        var b = new Button { Style = Ui.S("BaseButton"), Padding = new Thickness(7), MinHeight = 32, MinWidth = 32, ToolTip = tip, Content = Ui.Icon(glyph, 16), Margin = new Thickness(2, 0, 0, 0) };
        b.Click += (_, _) => ToggleRightPanel(panel);
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        _rightButtons[panel] = b;
        return b;
    }

    private void UpdateDocButton()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Ui.Icon(Document.IsScan ? Ic.Scan : Ic.Pdf, 18, null, filled: true).Also(i => { i.Foreground = Ui.Hex(Document.Color); i.Margin = new Thickness(0, 0, 9, 0); }));
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 260 };
        bool dirty = Session?.IsDirty == true;
        texts.Children.Add(Ui.Text((dirty ? "• " : "") + Document.Title, size: 15, weight: FontWeights.Bold).Also(t => { t.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont"); t.TextTrimming = TextTrimming.CharacterEllipsis; }));
        texts.Children.Add(Ui.Text(Document.FileName + (dirty ? "  ·  unsaved changes" : ""), muted: true, size: 11.5).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
        row.Children.Add(texts);
        row.Children.Add(Ui.Icon(Ic.ChevronDown, 12, "Brush.TextMuted").Also(i => i.Margin = new Thickness(10, 2, 0, 0)));
        _docButton.Content = row;
        _docButton.ToolTip = Document.Session?.FilePath ?? $"{Document.Kind} · {Document.PageCountText} · {Document.SizeText}";
    }

    private void ShowDocumentMenu()
    {
        var menu = new ContextMenu { PlacementTarget = _docButton, Placement = PlacementMode.Bottom };
        var w = MainWindow.Instance;
        var open = w?.Sessions.ToList() ?? [];
        foreach (var s in open)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(Ui.Icon(Ic.Pdf, 14, "Brush.Accent", true).Also(x => x.Margin = new Thickness(0, 0, 10, 0)));
            header.Children.Add(new TextBlock { Text = (s.IsDirty ? "• " : "") + s.FileName, FontWeight = s == Session ? FontWeights.SemiBold : FontWeights.Normal });
            var item = new MenuItem { Header = header };
            var target = s;
            item.Click += (_, _) => w!.OpenDocument(target.ToDocument());
            menu.Items.Add(item);
        }
        if (open.Count > 0) menu.Items.Add(new Separator());
        foreach (var d in SampleDocs.Recent)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(Ui.Dot(d.Color, 10).Also(x => x.Margin = new Thickness(2, 0, 12, 0)));
            header.Children.Add(new TextBlock { Text = d.Title + "  (sample)", FontWeight = d == Document ? FontWeights.SemiBold : FontWeights.Normal });
            var item = new MenuItem { Header = header };
            var target = d;
            item.Click += (_, _) => ShowDocument(target, target.LastPage);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var openItem = new MenuItem { Header = "Open a PDF file…   Ctrl+O" };
        openItem.Click += (_, _) => FileActions.OpenWithDialog();
        menu.Items.Add(openItem);
        menu.IsOpen = true;
    }

    // ===== Body =====

    private FrameworkElement BuildBody()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(BuildRail().At(0));
        _leftPanel.Child = _leftHost;
        _leftPanel.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        _leftPanel.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        grid.Children.Add(_leftPanel.At(1));

        var center = new Grid();
        center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        center.RowDefinitions.Add(new RowDefinition());
        center.Children.Add(_banner.At(0, 0));
        center.Children.Add(_scroll.At(0, 1));
        center.Children.Add(BuildPageControls().At(0, 1));
        grid.Children.Add(center.At(2));

        _rightPanel.Child = _rightHost;
        _rightPanel.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        _rightPanel.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        grid.Children.Add(_rightPanel.At(3));
        return grid;
    }

    private FrameworkElement BuildRail()
    {
        var rail = new Border { Width = 52, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(6, 10, 6, 10) };
        rail.SetResourceReference(Border.BackgroundProperty, "Brush.Bg");
        rail.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var sp = new StackPanel();
        sp.Children.Add(RailButton(LeftPanel.Thumbnails, Ic.Pages, "Page thumbnails"));
        sp.Children.Add(RailButton(LeftPanel.Bookmarks, Ic.Bookmark, "Bookmarks"));
        sp.Children.Add(RailButton(LeftPanel.Search, Ic.Search, "Find (Ctrl+F)"));
        sp.Children.Add(RailSoon("Attachments", Ic.Attach));
        sp.Children.Add(RailSoon("Layers", Ic.Layers));
        sp.Children.Add(RailSoon("Accessibility tags", Ic.Accessibility, "Accessibility tags"));
        rail.Child = sp;
        return rail;
    }

    private Button RailButton(LeftPanel panel, string glyph, string tip)
    {
        var b = new Button { Style = Ui.S("BaseButton"), Padding = new Thickness(8), MinHeight = 38, Margin = new Thickness(0, 0, 0, 4), ToolTip = tip, Content = Ui.Icon(glyph, 18) };
        b.Click += (_, _) => { ToggleLeftPanel(panel); if (panel == LeftPanel.Search && LeftPanel == LeftPanel.Search) FocusSearch(); };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        _railButtons[panel] = b;
        SetActive(b, false);
        return b;
    }

    private static Button RailSoon(string feature, string glyph, string? tip = null)
    {
        var b = new Button { Style = Ui.S("BaseButton"), Padding = new Thickness(8), MinHeight = 38, Margin = new Thickness(0, 0, 0, 4), ToolTip = (tip ?? feature) + " (coming soon)", Content = Ui.Icon(glyph, 18), Tag = feature, Opacity = 0.6 };
        b.SetResourceReference(ForegroundProperty, "Brush.TextMuted");
        b.Click += (s, _) => Toaster.Soon(s);
        System.Windows.Automation.AutomationProperties.SetName(b, tip ?? feature);
        return b;
    }

    private void BuildBanner()
    {
        string? glyph = null, text = null;
        var actions = new List<Button>();
        if (_redactions.Count > 0)
        {
            int n = _redactions.Values.Sum(l => l.Count);
            glyph = Ic.Redact;
            text = $"{n} area{(n == 1 ? "" : "s")} marked for redaction. Nothing is removed until you apply.";
            actions.Add(Ui.LabeledButton("Clear", null, ClearRedactions));
            actions.Add(Ui.LabeledButton("Apply redactions", Ic.Check, () => ApplyRedactions(), "PrimaryButton"));
        }
        else if (Document.IsScan && Document.Session is { } sess && sess.File.OcrText.Count == 0)
        {
            glyph = Ic.Scan;
            text = "This PDF is a scanned picture, so its text can't be searched or copied yet.";
            actions.Add(Ui.LabeledButton("Recognize text", Ic.Scan, () => _ = RecognizeAllAsync(), "PrimaryButton"));
        }
        else if (Document.IsScan && !Document.IsReal)
        {
            glyph = Ic.Scan;
            text = "This sample is a scanned picture. Make a PDF copy of it to try text recognition.";
            actions.Add(Ui.LabeledButton("Make a PDF copy", Ic.CreatePdf, () => Editable("Scan & OCR"), "PrimaryButton"));
        }
        else if (Document.NeedsSignature)
        {
            glyph = Ic.Signature;
            text = "Your signature is requested. Signature fields are marked \"Sign here\".";
            actions.Add(Ui.LabeledButton("Sign now", Ic.Signature, () => SetTool(ViewerTool.Signature), "PrimaryButton"));
        }
        else if (Document.IsForm)
        {
            glyph = Ic.Form;
            text = "This document has form fields you can fill in. They're shaded blue.";
            actions.Add(Ui.LabeledButton("Fill in", Ic.TextTool, () => SetTool(ViewerTool.Text), "PrimaryButton"));
        }
        if (text == null) { _banner.Content = null; return; }
        var border = new Border { Padding = new Thickness(18, 8, 14, 8), BorderThickness = new Thickness(0, 0, 0, 1) };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var dock = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var b in actions) { b.Padding = new Thickness(14, 5, 14, 5); b.MinHeight = 30; b.Margin = new Thickness(8, 0, 0, 0); buttons.Children.Add(b); }
        DockPanel.SetDock(buttons, Dock.Right);
        dock.Children.Add(buttons);
        dock.Children.Add(Ui.Icon(glyph!, 16, "Brush.Accent").Also(i => { i.Margin = new Thickness(0, 0, 10, 0); DockPanel.SetDock(i, Dock.Left); }));
        dock.Children.Add(Ui.Text(text, size: 13).Also(t => { t.VerticalAlignment = VerticalAlignment.Center; t.TextTrimming = TextTrimming.CharacterEllipsis; }));
        border.Child = dock;
        _banner.Content = border;
    }

    /// <summary>Recognizes the text on every page without text, so Find, selection, copy and read aloud work.</summary>
    public async Task<int> RecognizeAllAsync()
    {
        if (Document.Session is not { } session) return 0;
        var file = session.File;
        int done = 0;
        try
        {
            for (int i = 0; i < file.PageCount; i++)
            {
                if (file.HasText(i) || file.OcrText.ContainsKey(i)) continue;
                _status.Text = $"Recognizing text on page {i + 1} of {file.PageCount}…";
                var words = await Ocr.RecognizePageAsync(file, i);
                file.OcrText[i] = Ocr.ToChars(words);
                done++;
            }
        }
        catch (Exception ex)
        {
            HawkDialog.Error("Couldn't recognize the text", ex.Message);
        }
        UpdateStatus();
        BuildBanner();
        if (done > 0) Toaster.Show($"Recognized text on {done} page{(done == 1 ? "" : "s")}. Find and copy work now; Scan & OCR can save it into the PDF.");
        return done;
    }

    private FrameworkElement BuildPageControls()
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(14), Padding = new Thickness(8, 5, 8, 5), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 22),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.2, Direction = 270 },
        };
        pill.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        pill.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        row.Children.Add(Small(Ic.First, "First page (Home)", () => GoToPage(1)));
        row.Children.Add(Small(Ic.ChevronLeft, "Previous page (Page Up)", PreviousPage));
        _pageBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (int.TryParse(_pageBox.Text.Trim(), out int n)) GoToPage(n); else UpdatePageControls();
            e.Handled = true;
            Focus();
        };
        _pageBox.LostKeyboardFocus += (_, _) => UpdatePageControls();
        System.Windows.Automation.AutomationProperties.SetName(_pageBox, "Page number");
        row.Children.Add(_pageBox.Also(b => b.Margin = new Thickness(4, 0, 6, 0)));
        row.Children.Add(_pageOf.Also(t => { t.Margin = new Thickness(0, 0, 4, 0); t.VerticalAlignment = VerticalAlignment.Center; }));
        row.Children.Add(Small(Ic.ChevronRight, "Next page (Page Down)", NextPage));
        row.Children.Add(Small(Ic.Last, "Last page (End)", () => GoToPage(PageCount)));
        row.Children.Add(Ui.Separator().Also(s => { s.Height = 20; s.Margin = new Thickness(6, 4, 6, 4); }));

        row.Children.Add(Small(Ic.ZoomOut, "Zoom out (Ctrl+−)", ZoomOut));
        _zoomButton.Click += (_, _) => ShowZoomMenu();
        System.Windows.Automation.AutomationProperties.SetName(_zoomButton, "Zoom");
        row.Children.Add(_zoomButton);
        row.Children.Add(Small(Ic.ZoomIn, "Zoom in (Ctrl+=)", ZoomIn));
        row.Children.Add(Ui.Separator().Also(s => { s.Height = 20; s.Margin = new Thickness(6, 4, 6, 4); }));

        foreach (var (layout, glyph, tip) in new[] { (PageLayout.Single, Ic.SinglePage, "One page at a time, scrolling"), (PageLayout.TwoPage, Ic.TwoPage, "Two pages side by side") })
        {
            var rb = new RadioButton
            {
                Style = Ui.S("ChipRadio"), GroupName = "ViewerLayout" + GetHashCode(), IsChecked = layout == Layout, ToolTip = tip,
                Content = Ui.Icon(glyph, 14), Margin = new Thickness(0, 0, 4, 0), Padding = new Thickness(0),
            };
            var l = layout;
            rb.Checked += (_, _) => { if (Layout != l) SetLayout(l); };
            System.Windows.Automation.AutomationProperties.SetName(rb, tip);
            _layoutButtons[layout] = rb;
            row.Children.Add(rb);
        }
        row.Children.Add(Ui.Separator().Also(s => { s.Height = 20; s.Margin = new Thickness(4, 4, 6, 4); }));
        row.Children.Add(Small(Ic.RotateCcw, "Rotate view left", () => Rotate(-90)));
        row.Children.Add(Small(Ic.RotateCw, "Rotate view right", () => Rotate(90)));

        pill.Child = row;
        // On narrow windows the controls shrink instead of being cut off.
        pill.Margin = new Thickness(0);
        return new Viewbox
        {
            Child = pill, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(16, 0, 16, 22),
        };
    }

    private static Button Small(string glyph, string tip, Action click)
    {
        var b = new Button { Style = Ui.S("BaseButton"), Padding = new Thickness(6), MinHeight = 30, MinWidth = 30, ToolTip = tip, Content = Ui.Icon(glyph, 14) };
        b.Click += (_, _) => click();
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        return b;
    }

    private void ShowZoomMenu()
    {
        var menu = new ContextMenu { PlacementTarget = _zoomButton, Placement = PlacementMode.Top };
        void Add(string header, Action action, bool current)
        {
            var item = new MenuItem { Header = new TextBlock { Text = header, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal } };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Fit width   (Ctrl+2)", () => SetZoomMode(ZoomMode.FitWidth), ZoomMode == ZoomMode.FitWidth);
        Add("Fit page   (Ctrl+0)", () => SetZoomMode(ZoomMode.FitPage), ZoomMode == ZoomMode.FitPage);
        menu.Items.Add(new Separator());
        foreach (var z in ZoomSteps)
        {
            double zoom = z;
            Add(z == 1 ? "100%  Actual size   (Ctrl+1)" : $"{z * 100:0}%", () => SetZoom(zoom), ZoomMode == ZoomMode.Custom && Math.Abs(Zoom - z) < 0.001);
        }
        menu.IsOpen = true;
    }

    private void UpdatePageControls()
    {
        _pageBox.Text = CurrentPage.ToString();
        _pageOf.Text = $"of {PageCount}";
        if (MainWindow.Instance is { } mw) mw.LastViewerPage = CurrentPage;
        for (int i = 0; i < _thumbs.Count; i++)
            _thumbs[i].SetResourceReference(Border.BorderBrushProperty, i + 1 == CurrentPage ? "Brush.Accent" : "Brush.Border");
        if (_thumbs.Count >= CurrentPage && IsLoaded) _thumbs[CurrentPage - 1].BringIntoView();
        UpdateStatus();
    }

    private void UpdateZoomButton()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Ui.Text($"{Zoom * 100:0}%", size: 13, weight: FontWeights.SemiBold));
        row.Children.Add(Ui.Icon(Ic.ChevronDown, 10, "Brush.TextMuted").Also(i => i.Margin = new Thickness(6, 1, 0, 0)));
        _zoomButton.Content = row;
        _zoomButton.ToolTip = ZoomMode switch { ZoomMode.FitWidth => "Zoom: fit width", ZoomMode.FitPage => "Zoom: fit page", _ => "Zoom" };
    }

    // ===== Left panels =====

    private static FrameworkElement PanelShell(string title, string? subtitle, UIElement body, UIElement? headerRight = null, UIElement? underHeader = null)
    {
        var dock = new DockPanel();
        var head = new DockPanel { Margin = new Thickness(16, 14, 10, 10) };
        if (headerRight != null) { DockPanel.SetDock(headerRight, Dock.Right); head.Children.Add(headerRight); }
        var titles = new StackPanel();
        titles.Children.Add(Ui.Text(title, size: 14, weight: FontWeights.SemiBold));
        if (subtitle != null) titles.Children.Add(Ui.Text(subtitle, muted: true, size: 11.5));
        head.Children.Add(titles);
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        if (underHeader != null) { DockPanel.SetDock(underHeader, Dock.Top); dock.Children.Add(underHeader); }
        dock.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Content = body });
        return dock;
    }

    private FrameworkElement BuildThumbnails()
    {
        _thumbs.Clear();
        _thumbPictures.Clear();
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        foreach (var page in Document.Pages)
        {
            var rendered = PageRenderer.Render(page, interactive: false);
            var paper = rendered.Paper;
            if (rendered.Picture != null) _thumbPictures.Add(rendered.Picture);
            paper.LayoutTransform = new RotateTransform(Rotation);
            var frame = new Border
            {
                BorderThickness = new Thickness(2.5), CornerRadius = new CornerRadius(4), Padding = new Thickness(0),
                Child = new Viewbox { Width = 104, Stretch = Stretch.Uniform, Child = paper },
            };
            frame.SetResourceReference(Border.BorderBrushProperty, page.Number == CurrentPage ? "Brush.Accent" : "Brush.Border");
            _thumbs.Add(frame);
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(frame);
            var label = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            label.Children.Add(Ui.Text(page.Number.ToString(), muted: true, size: 12));
            if (page.Annotations.Count > 0)
                label.Children.Add(Ui.Icon(Ic.Comment, 11, "Brush.Accent", filled: true).Also(i => { i.Margin = new Thickness(6, 1, 0, 0); i.ToolTip = $"{page.Annotations.Count} comment{(page.Annotations.Count == 1 ? "" : "s")}"; }));
            sp.Children.Add(label);
            var b = new Button { Style = Ui.S("BaseButton"), Content = sp, Padding = new Thickness(8, 8, 8, 6), Margin = new Thickness(8, 0, 8, 2), ToolTip = $"Page {page.Number}" };
            int n = page.Number;
            b.Click += (_, _) => GoToPage(n);
            if (Document.IsReal) b.MouseRightButtonUp += (_, e) => { e.Handled = true; ShowThumbMenu(b, n - 1); };
            System.Windows.Automation.AutomationProperties.SetName(b, $"Page {page.Number}");
            list.Children.Add(b);
        }
        Button? options = null;
        options = Ui.IconAction(Ic.More, "Page options", () => ShowThumbMenu(options!, CurrentPage - 1), 15);
        return PanelShell("Pages", Document.PageCountText, list, options);
    }

    private void ShowThumbMenu(FrameworkElement anchor, int index)
    {
        if (Editable("Organize pages") == null) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        int count = PageCount;
        Add($"Rotate page {index + 1} right", () => Change(b => PdfOps.Rotate(b, [index], 90), $"Rotate page {index + 1}"));
        Add($"Rotate page {index + 1} left", () => Change(b => PdfOps.Rotate(b, [index], -90), $"Rotate page {index + 1}"));
        Add("Insert a blank page after", () => Change(b => PdfOps.InsertBlank(b, index + 1), "Insert a blank page"));
        Add("Move earlier", () => Change(b => PdfOps.Reorder(b, MoveOrder(count, index, index - 1)), $"Move page {index + 1}"), index > 0);
        Add("Move later", () => Change(b => PdfOps.Reorder(b, MoveOrder(count, index, index + 1)), $"Move page {index + 1}"), index < count - 1);
        Add($"Save page {index + 1} as a new PDF…", () =>
        {
            try { FileActions.SaveBytes(PdfOps.Extract(Session!.Bytes, [index]), $"{System.IO.Path.GetFileNameWithoutExtension(Document.FileName)} - page {index + 1}.pdf"); }
            catch (Exception ex) { HawkDialog.Error("Couldn't save the page", ex.Message); }
        });
        menu.Items.Add(new Separator());
        Add($"Delete page {index + 1}", () => DeletePages([index]), count > 1);
        menu.Items.Add(new Separator());
        Add("Organize all pages…", () => MainWindow.Instance?.GoTo("organize"));
        menu.IsOpen = true;
    }

    /// <summary>Page order after moving one page.</summary>
    public static int[] MoveOrder(int count, int from, int to)
    {
        var order = Enumerable.Range(0, count).ToList();
        order.RemoveAt(from);
        order.Insert(Math.Clamp(to, 0, count - 1), from);
        return [.. order];
    }

    private FrameworkElement BuildBookmarks()
    {
        var list = new StackPanel { Margin = new Thickness(6, 0, 6, 16) };
        if (Document.Outline.Length == 0)
            list.Children.Add(Ui.Wrap("This document has no bookmarks.", muted: true, size: 12.5).Also(t => t.Margin = new Thickness(10, 4, 10, 4)));
        foreach (var item in Document.Outline)
        {
            var row = new DockPanel();
            row.Children.Add(Ui.Text(item.Page.ToString(), muted: true, size: 11.5).Also(t => { t.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(t, Dock.Right); }));
            row.Children.Add(Ui.Icon(item.Level == 0 ? Ic.Bookmark : Ic.ChevronRight, item.Level == 0 ? 13 : 10, "Brush.Accent").Also(i => { i.Margin = new Thickness(0, 0, 8, 0); DockPanel.SetDock(i, Dock.Left); }));
            row.Children.Add(Ui.Text(item.Title, size: 13, weight: item.Level == 0 ? FontWeights.SemiBold : FontWeights.Normal).Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
            var b = new Button
            {
                Style = Ui.S("BaseButton"), Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10 + item.Level * 14, 7, 10, 7), MinHeight = 32, ToolTip = $"{item.Title} (page {item.Page})",
            };
            int page = item.Page;
            b.Click += (_, _) => GoToPage(page);
            System.Windows.Automation.AutomationProperties.SetName(b, item.Title);
            list.Children.Add(b);
        }
        return PanelShell("Bookmarks", Document.Outline.Length == 0 ? null : $"{Document.Outline.Length} bookmarks", list);
    }

    private StackPanel? _searchResults;
    private TextBlock? _searchSummary;

    private FrameworkElement BuildSearchPanel()
    {
        _searchResults = new StackPanel { Margin = new Thickness(8, 0, 8, 16) };
        _searchSummary = Ui.Text("", muted: true, size: 11.5);
        var nav = new StackPanel { Orientation = Orientation.Horizontal };
        nav.Children.Add(Ui.IconAction(Ic.ChevronUp, "Previous match (Shift+F3)", FindPrevious, 13));
        nav.Children.Add(Ui.IconAction(Ic.ChevronDown, "Next match (F3)", FindNext, 13));
        var field = Ui.SearchField("Search this document", out var box);
        box.Text = SearchQuery;
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _ = FindAsync(box.Text); } };
        var under = new StackPanel { Margin = new Thickness(14, 0, 14, 10) };
        under.Children.Add(field);
        under.Children.Add(_searchSummary.Also(s => s.Margin = new Thickness(2, 8, 0, 0)));
        var shell = PanelShell("Find", null, _searchResults, nav, under);
        LeftPanel = LeftPanel.Search;
        UpdateSearchPanel();
        return shell;
    }

    private void UpdateSearchPanel(bool searching = false)
    {
        if (_searchResults == null || _searchSummary == null || LeftPanel != LeftPanel.Search) return;
        _searchSummary.Text = searching ? "Searching…"
            : SearchQuery.Length == 0 ? (Document.IsScan && Document.IsReal && Session?.File.OcrText.Count == 0 ? "This is a scan. Recognize its text to search it." : "Type a word or phrase and press Enter.")
            : _hits.Count == 0 ? "No matches."
            : $"{SearchIndex + 1} of {_hits.Count} match{(_hits.Count == 1 ? "" : "es")}";
        _searchResults.Children.Clear();
        int lastPage = -1;
        for (int i = 0; i < _hits.Count && i < 400; i++)
        {
            var h = _hits[i];
            if (h.Page != lastPage)
            {
                _searchResults.Children.Add(new TextBlock { Text = $"PAGE {h.Page + 1}", Style = Ui.S("SectionLabel"), Margin = new Thickness(8, 10, 0, 4) });
                lastPage = h.Page;
            }
            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            tb.Inlines.Add(new System.Windows.Documents.Run(h.Before));
            tb.Inlines.Add(new System.Windows.Documents.Run(h.Match) { FontWeight = FontWeights.Bold, Background = HitBrush });
            tb.Inlines.Add(new System.Windows.Documents.Run(h.After));
            var b = new Button { Style = Ui.S("BaseButton"), Content = tb, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 6, 8, 6) };
            if (i == SearchIndex) b.SetResourceReference(BackgroundProperty, "Brush.AccentSoft");
            int index = i;
            b.Click += (_, _) => ShowHit(index);
            _searchResults.Children.Add(b);
        }
        if (_hits.Count > 400) _searchResults.Children.Add(Ui.Text($"…and {_hits.Count - 400} more.", muted: true, size: 12).Also(t => t.Margin = new Thickness(8)));
    }

    // ===== Right panels =====

    private FrameworkElement BuildComments()
    {
        var list = new StackPanel { Margin = new Thickness(14, 0, 14, 16) };
        var all = Document.Annotations.ToList();
        if (all.Count == 0)
        {
            var empty = new StackPanel { Margin = new Thickness(0, 30, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            empty.Children.Add(Ui.Icon(Ic.Comments, 26, "Brush.Accent").Also(i => i.HorizontalAlignment = HorizontalAlignment.Center));
            empty.Children.Add(Ui.Text("No comments yet", size: 14, weight: FontWeights.SemiBold).Also(t => { t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 8, 0, 2); }));
            empty.Children.Add(Ui.Wrap("Use the comment, highlight and drawing tools in the toolbar. Comments are saved in the PDF, so other PDF apps show them too.", muted: true, size: 12.5).Also(t => t.TextAlignment = TextAlignment.Center));
            list.Children.Add(empty);
        }
        foreach (var group in all.GroupBy(a => a.Page.Number))
        {
            list.Children.Add(new TextBlock { Text = $"PAGE {group.Key}", Style = Ui.S("SectionLabel"), Margin = new Thickness(2, 10, 0, 8) });
            foreach (var a in group) list.Children.Add(CommentCard(a));
        }
        var add = Ui.LabeledButton("Add", Ic.Add, () => SetTool(ViewerTool.Note), "PrimaryButton").Also(b => { b.Padding = new Thickness(12, 5, 12, 5); b.MinHeight = 30; });
        return PanelShell("Comments", all.Count == 1 ? "1 comment" : $"{all.Count} comments", list, add);
    }

    private Border CommentCard(Annotation a)
    {
        var sp = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var kindGlyph = a.Kind switch
        {
            AnnotationKind.Highlight => Ic.Highlight,
            AnnotationKind.Underline => Ic.Underline,
            AnnotationKind.StrikeOut => Ic.Strike,
            AnnotationKind.Ink => Ic.Draw,
            AnnotationKind.Shape => Ic.Shapes,
            _ => Ic.Note,
        };
        var kind = Ui.Icon(kindGlyph, 14, "Brush.Amber", filled: true);
        kind.ToolTip = a.KindLabel;
        DockPanel.SetDock(kind, Dock.Right);
        head.Children.Add(kind);
        head.Children.Add(Avatar(a.Author).Also(x => { x.Margin = new Thickness(0, 0, 10, 0); DockPanel.SetDock(x, Dock.Left); }));
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(Ui.Text(a.Author, size: 13, weight: FontWeights.SemiBold));
        who.Children.Add(Ui.Text(a.Date == DateTime.MinValue ? a.KindLabel : When.Ago(a.Date), muted: true, size: 11.5));
        head.Children.Add(who);
        sp.Children.Add(head);

        string quote = a.Block >= 0 && a.Block < a.Page.Blocks.Length ? a.Page.Blocks[a.Block].PlainText : a.Quote;
        if (quote.Length > 110) quote = quote[..107].TrimEnd() + "…";
        if (a.Kind is AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.StrikeOut && quote.Length > 0)
        {
            var q = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(9, 2, 0, 2), Margin = new Thickness(0, 0, 0, 8) };
            q.SetResourceReference(Border.BorderBrushProperty, "Brush.Amber");
            q.Child = Ui.Wrap(quote, muted: true, size: 12.5, lineHeight: 18).Also(t => t.FontStyle = FontStyles.Italic);
            sp.Children.Add(q);
        }
        if (a.Text.Length > 0) sp.Children.Add(Ui.Wrap(a.Text, size: 13, lineHeight: 19));
        else sp.Children.Add(Ui.Text(a.Kind == AnnotationKind.Highlight ? "Highlighted, no comment" : a.KindLabel, muted: true, size: 12.5));
        foreach (var reply in a.Replies)
        {
            int colon = reply.IndexOf(':');
            var r = new StackPanel { Margin = new Thickness(14, 10, 0, 0) };
            r.Children.Add(Ui.Text(colon > 0 ? reply[..colon] : "Reply", size: 12, weight: FontWeights.SemiBold));
            r.Children.Add(Ui.Wrap(colon > 0 ? reply[(colon + 1)..].Trim() : reply, size: 12.5, lineHeight: 18));
            sp.Children.Add(r);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-8, 6, 0, -6) };
        if (Document.IsReal)
        {
            actions.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Edit" }.Also(b => b.Click += (_, _) => EditComment(a)));
            actions.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Delete" }.Also(b => b.Click += (_, _) => DeleteComment(a)));
        }
        else
        {
            actions.Children.Add(new Button { Style = Ui.S("LinkButton"), Content = "Reply" }.Also(b => b.Click += (_, _) => Toaster.Show("Sample comments are read-only. Open your own PDF to comment.")));
        }
        sp.Children.Add(actions);

        var card = new Border { Style = Ui.S("Card"), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10), Child = sp, Cursor = Cursors.Hand };
        card.BorderThickness = new Thickness(1.5);
        card.SetResourceReference(Border.BorderBrushProperty, a == SelectedAnnotation ? "Brush.Accent" : "Brush.Border");
        card.MouseLeftButtonUp += (_, _) => SelectAnnotation(a);
        System.Windows.Automation.AutomationProperties.SetName(card, $"Comment from {a.Author} on page {a.Page.Number}");
        _commentCards[a] = card;
        return card;
    }

    private static readonly string[] AvatarColors = ["#C42F3D", "#2563EB", "#2F7D4A", "#D97706", "#7C3AED", "#0F766E"];

    internal static Border Avatar(string name, double size = 30)
    {
        var initials = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0])));
        if (initials.Length == 0) initials = "?";
        int hash = 0;
        foreach (char c in name) hash = hash * 31 + c;
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
            Background = Ui.Hex(AvatarColors[Math.Abs(hash % AvatarColors.Length)]),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = initials, Foreground = Brushes.White, FontSize = size * 0.4, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
    }

    private FrameworkElement BuildProperties()
    {
        var sp = new StackPanel { Margin = new Thickness(16, 0, 16, 16) };
        var d = Document;
        void Section(string title) => sp.Children.Add(new TextBlock { Text = title, Style = Ui.S("SectionLabel"), Margin = new Thickness(0, 12, 0, 6) });
        void Pair(string key, string value)
        {
            if (value.Length == 0) return;
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
            row.Children.Add(Ui.Text(key, muted: true, size: 11.5));
            row.Children.Add(Ui.Wrap(value, size: 13));
            sp.Children.Add(row);
        }
        Section("DESCRIPTION");
        Pair("File name", d.FileName);
        Pair("Title", d.Title);
        Pair("Author", d.Author);
        Pair("Subject", d.Subject);
        Pair("Keywords", d.Keywords);
        Pair("Type", d.Kind);
        Section("FILE");
        Pair("Location", d.IsReal ? d.Folder : $@"This PC\{d.Folder}");
        Pair("Size", d.SizeText);
        Pair("Pages", d.PageCountText);
        Pair("Page size", d.PageSizeText);
        Pair("Created", When.Full(d.Created));
        Pair("Modified", When.Full(d.Modified));
        Section("ADVANCED");
        Pair("PDF version", d.PdfVersion);
        Pair("Made with", d.Producer);
        Pair("Security", d.Security);
        Pair("Comments", d.CommentCount == 0 ? "None" : d.CommentCount.ToString());
        if (!d.IsReal) Pair("Fonts", d.IsScan ? "None (picture only)" : $"{d.Font}, embedded");
        sp.Children.Add(Ui.LabeledButton("Edit properties", Ic.Pencil, EditProperties).Also(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Margin = new Thickness(0, 6, 0, 0); }));
        return PanelShell("Document properties", null, sp);
    }

    // ===== Status bar =====

    private FrameworkElement BuildStatusBar()
    {
        var border = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(22, 7, 22, 7) };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceAlt");
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var dock = new DockPanel();
        DockPanel.SetDock(_statusRight, Dock.Right);
        dock.Children.Add(_statusRight);
        dock.Children.Add(_status);
        border.Child = dock;
        return border;
    }

    private void UpdateStatus()
    {
        var d = Document;
        string text = $"Page {CurrentPage} of {PageCount}  ·  {d.PageSizeText}  ·  {d.SizeText}";
        if (d.CommentCount > 0) text += $"  ·  {d.CommentCount} comment{(d.CommentCount == 1 ? "" : "s")}";
        if (Rotation != 0) text += $"  ·  view rotated {Rotation}°";
        if (IsEditingTool(Tool)) text += $"  ·  {ToolHint(Tool)} Esc to stop.";
        _status.Text = text;
        _statusRight.Text = d.Session is { } s
            ? (s.IsDirty ? "Unsaved changes" : s.FilePath != null ? "Saved" : "Not saved yet") + (s.Password != null ? "  ·  password protected" : "")
            : "Sample document: built in, read-only";
        UpdateCommands();
        UpdateDocButton();
    }
}
