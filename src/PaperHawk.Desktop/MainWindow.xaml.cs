using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PaperHawk.Models;
using PaperHawk.Services;
using PaperHawk.Views;

namespace PaperHawk;

public partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }

    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private PdfDocument? _pendingDocument;
    private int? _pendingPage;
    private RightPanel? _pendingPanel;
    private Annotation? _pendingAnnotation;

    /// <summary>The document the Viewer shows (null when no PDF is open).</summary>
    public PdfDocument? CurrentDocument { get; private set; }

    /// <summary>The page the viewer was last on (for tools like Export's "current page").</summary>
    public int LastViewerPage { get; set; } = 1;

    /// <summary>PDFs open in this window (newest first).</summary>
    public List<PdfSession> Sessions { get; } = [];

    /// <summary>Files to open once the window is up (from the command line or a second launch).</summary>
    public static List<string> PendingFiles { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        Instance = this;
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); HideToast(); };

        NavList.ItemsSource = ModuleCatalog.Sidebar;
        BuildRecentList();

        App.ThemeChanged += OnThemeChanged;
        SourceInitialized += (_, _) => SystemTheme.ApplyTitleBar(this, App.IsDark);
        UpdateThemeButton();
        RestorePlacement();

        Loaded += async (_, _) =>
        {
            if (SelfTest.IsRunning) { Application.Current.Shutdown(await SelfTest.RunAsync(this)); return; }
            if (Screenshots.IsRunning) { Application.Current.Shutdown(await Screenshots.RunAsync(this)); return; }
        };

        AllowDrop = true;
        DragOver += OnDragOver;
        Drop += OnDrop;
        Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(OpenPendingFiles), DispatcherPriority.Background);

        GoTo(App.StartPage ?? "home");
    }

    // ----- Open documents -----

    /// <summary>Opens files passed on the command line, by Explorer or by a second launch.</summary>
    public void OpenPendingFiles()
    {
        if (SelfTest.IsRunning || Screenshots.IsRunning) return;
        var files = PendingFiles.ToList();
        PendingFiles.Clear();
        foreach (var f in files) FileActions.OpenPath(f);
    }

    /// <summary>Adds an open PDF (and shows it unless <paramref name="show"/> is false).</summary>
    public void AddSession(PdfSession session, bool show)
    {
        if (!Sessions.Contains(session)) Sessions.Insert(0, session);
        session.Changed -= OnSessionChanged;
        session.Changed += OnSessionChanged;
        if (session.FilePath != null) App.Settings.Remember(session.FilePath, App.Settings.FindRecent(session.FilePath)?.LastPage ?? 1);
        if (show) OpenDocument(session.ToDocument());
        BuildRecentList();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => BuildRecentList();

    /// <summary>The page a session's document is showing (for remembering where you left off).</summary>
    public int CurrentPageOf(PdfSession session) => CurrentPage is ViewerView v && v.Session == session ? v.CurrentPage : 1;

    /// <summary>Closes a PDF (asking to save changes). Returns false when cancelled.</summary>
    public bool CloseDocument(PdfDocument document)
    {
        if (document.Session is not { } session) return true;
        if (!FileActions.ConfirmClose(session)) return false;
        if (session.FilePath != null) App.Settings.Remember(session.FilePath, CurrentPageOf(session));
        Sessions.Remove(session);
        session.Changed -= OnSessionChanged;
        bool showing = CurrentDocument?.Session == session;
        session.Dispose();
        if (showing)
        {
            CurrentDocument = Sessions.Count > 0 ? Sessions[0].ToDocument() : null;
            if (_currentKey == "viewer") { if (CurrentDocument != null) OpenDocument(CurrentDocument); else GoTo("viewer", force: true); }
            else BuildRecentList();
        }
        else BuildRecentList();
        return true;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        var pdfs = files.Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
        var images = files.Where(FileActions.IsImage).ToList();
        if (_currentKey == "combine" && CurrentPage is CombineView combine) { combine.AddFiles(files); return; }
        foreach (var f in pdfs) FileActions.OpenPath(f);
        if (images.Count > 0)
        {
            try
            {
                var bytes = PdfOps.FromImages(images.Select(System.IO.File.ReadAllBytes));
                AddSession(PdfSession.FromBytes(bytes, System.IO.Path.GetFileNameWithoutExtension(images[0])), show: true);
                Toaster.Show(images.Count == 1 ? "Made a PDF from the picture. Save it to keep it." : $"Made a PDF from {images.Count} pictures. Save it to keep it.");
            }
            catch (Exception ex) { HawkDialog.Error("Couldn't make a PDF from those pictures", ex.Message); }
        }
        if (pdfs.Count == 0 && images.Count == 0) Toaster.Show("PaperHawk opens PDFs and pictures.");
    }

    // ----- Navigation -----

    private string? _currentKey;
    private bool _selecting;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_selecting) return; // GoTo is choosing the page itself
        if (sender is FrameworkElement { DataContext: ModuleInfo module } && module.Key != _currentKey)
            Show(module);
    }

    /// <summary>Selects a sidebar section (or Settings) by key. <paramref name="force"/> rebuilds the page even if it's showing.</summary>
    public void GoTo(string key, bool force = false)
    {
        var module = ModuleCatalog.Find(key) ?? ModuleCatalog.Home;
        // Selecting the sidebar item raises Nav_Checked; don't let that build the page a second time
        // (it would use up a pending document and then show the default one).
        _selecting = true;
        try
        {
            if (module == ModuleCatalog.Settings)
                foreach (var m in ModuleCatalog.Sidebar) m.IsSelected = false;
            else if (ModuleCatalog.Pages.Contains(module))
                ModuleCatalog.Tools.IsSelected = true;
            else
                module.IsSelected = true;
        }
        finally { _selecting = false; }
        if (force || _currentKey != module.Key) Show(module);
    }

    private void Show(ModuleInfo module)
    {
        _currentKey = module.Key;
        if (_pendingDocument != null) CurrentDocument = _pendingDocument;
        var pageNumber = _pendingPage;
        var panel = _pendingPanel;
        var annotation = _pendingAnnotation;
        _pendingDocument = null;
        _pendingPage = null;
        _pendingPanel = null;
        _pendingAnnotation = null;
        FrameworkElement page = module.Key switch
        {
            "home" => new HomeView(),
            "viewer" => CurrentDocument != null ? new ViewerView(CurrentDocument, pageNumber, panel) : new StartView(),
            "files" => new FilesView(),
            "tools" => new ToolsView(),
            "edit" => new EditView(),
            "fillsign" => new FillSignView(),
            "organize" => new OrganizeView(),
            "combine" => new CombineView(),
            "export" => new ExportView(),
            "create" => new CreateView(),
            "protect" => new ProtectView(),
            "scan" => new ScanView(),
            "forms" => new FormsView(),
            "certificates" => new CertificatesView(),
            "request" => new RequestSignView(),
            "compare" => new CompareView(),
            "accessibility" => new AccessibilityView(),
            "translate" => new TranslateView(),
            "settings" => new SettingsView(),
            _ => new ComingSoonView(module),
        };
        SetPage(page);
        if (annotation != null && page is ViewerView viewer)
        {
            if (viewer.IsLoaded) viewer.SelectAnnotation(annotation);
            else viewer.Loaded += (_, _) => viewer.SelectAnnotation(annotation);
        }
        BuildRecentList();
    }

    /// <summary>Opens a document in the Viewer, optionally on a page and with the comments or properties panel open.</summary>
    public void OpenDocument(PdfDocument document, int? page = null, RightPanel? panel = null)
    {
        _pendingDocument = document;
        _pendingPage = page;
        _pendingPanel = panel;
        GoTo("viewer", force: true);
    }

    /// <summary>Opens a comment's document on its page with the comment selected.</summary>
    public void OpenComment(Annotation annotation)
    {
        _pendingDocument = annotation.Page.Document;
        _pendingPage = annotation.Page.Number;
        _pendingPanel = RightPanel.Comments;
        _pendingAnnotation = annotation;
        GoTo("viewer", force: true);
    }

    /// <summary>Remembers which document the Viewer switched to, so the sidebar follows.</summary>
    public void SetCurrentDocument(PdfDocument? document)
    {
        CurrentDocument = document;
        BuildRecentList();
    }

    public object? CurrentPage => PageHost.Content is ScrollViewer { Content: ContentControl { Content: var inner } } ? inner : PageHost.Content;

    private void SetPage(FrameworkElement page)
    {
        // The viewer fills the window; every other page scrolls with the usual Hawkline margins.
        FrameworkElement host = page is ViewerView
            ? page
            : new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(40, 32, 40, 36),
                Focusable = false,
                Content = new ContentControl { MaxWidth = 1240, Content = page, Focusable = false },
            };
        PageHost.Content = host;
        if (SelfTest.IsRunning || Screenshots.IsRunning) return;

        // A short fade-and-rise so page changes feel smooth.
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        PageShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private void BuildRecentList()
    {
        RecentList.Children.Clear();
        int shown = 0;
        foreach (var session in Sessions.Take(4))
        {
            bool current = CurrentDocument?.Session == session && _currentKey == "viewer";
            var target = session;
            AddRecentRow(Ic.Pdf, null, (session.IsDirty ? "• " : "") + System.IO.Path.GetFileNameWithoutExtension(session.FileName), session.File.PageCount.ToString(),
                session.FilePath ?? "Not saved yet", current, () => OpenDocument(target.ToDocument()));
            shown++;
        }
        foreach (var r in App.Settings.RecentFiles.Where(r => Sessions.All(s => !string.Equals(s.FilePath, r.Path, StringComparison.OrdinalIgnoreCase))).Take(Math.Max(0, 4 - shown)))
        {
            var path = r.Path;
            AddRecentRow(Ic.Document, null, System.IO.Path.GetFileNameWithoutExtension(path), "", $"{path}\nOpened {When.Ago(r.Opened).ToLowerInvariant()}", false, () => FileActions.OpenPath(path));
            shown++;
        }
        if (shown == 0)
            AddRecentRow(Ic.Files, null, "Open a PDF…", "", "Open a PDF file (Ctrl+O), or drop one anywhere in this window", false, FileActions.OpenWithDialog);
    }

    private void AddRecentRow(string? glyph, string? dot, string title, string right, string tip, bool current, Action open)
    {
        var row = new DockPanel();
        var count = new TextBlock { Text = right, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        count.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SidebarMuted");
        DockPanel.SetDock(count, Dock.Right);
        row.Children.Add(count);
        FrameworkElement mark = dot != null
            ? Ui.Dot(dot, 10).Also(d => d.HorizontalAlignment = HorizontalAlignment.Center)
            : Ui.Icon(glyph ?? Ic.Pdf, 15, "Brush.Highlight", filled: true).Also(i => i.HorizontalAlignment = HorizontalAlignment.Center);
        row.Children.Add(new Border { Width = 18, Margin = new Thickness(0, 0, 12, 0), Child = mark });
        row.Children.Add(new TextBlock { Text = title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal });
        var b = new Button
        {
            Style = (Style)FindResource("SidebarButton"), Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(14, 8, 14, 8), ToolTip = tip,
        };
        if (current) b.SetResourceReference(BackgroundProperty, "Brush.SidebarSelected");
        System.Windows.Automation.AutomationProperties.SetName(b, title);
        b.Click += (_, _) => open();
        RecentList.Children.Add(b);
    }

    // ----- Sidebar buttons -----

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = OpenButton, Placement = PlacementMode.Bottom };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Open a PDF file…   Ctrl+O", FileActions.OpenWithDialog);
        Add("Create a PDF from pictures or text", () => GoTo("create"));
        Add("Combine files into a PDF", () => GoTo("combine"));
        Add("Recognize text in a scan", () => GoTo("scan"));
        var recent = App.Settings.RecentFiles.Where(r => r.Exists).Take(6).ToList();
        if (recent.Count > 0) menu.Items.Add(new Separator());
        foreach (var r in recent)
        {
            var path = r.Path;
            Add(System.IO.Path.GetFileName(path), () => FileActions.OpenPath(path));
        }
        menu.IsOpen = true;
    }

    private void AllFiles_Click(object sender, RoutedEventArgs e) => GoTo("files");
    private void Search_Click(object sender, MouseButtonEventArgs e) => FocusFind();

    /// <summary>Ctrl+F outside the viewer opens the current document in the viewer with Find ready.</summary>
    private void FocusFind()
    {
        if (CurrentPage is not ViewerView && CurrentDocument != null) OpenDocument(CurrentDocument);
        if (CurrentPage is ViewerView v) Dispatcher.BeginInvoke(new Action(() => v.FocusSearch()), DispatcherPriority.Loaded);
    }
    private void Settings_Click(object sender, RoutedEventArgs e) => GoTo("settings");
    private void Theme_Click(object sender, RoutedEventArgs e) => App.SetThemePreference(App.IsDark ? AppTheme.Light : AppTheme.Dark);

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.O: FileActions.OpenWithDialog(); e.Handled = true; break;
                case Key.P when CurrentPage is not ViewerView && CurrentDocument != null: Printing.Print(CurrentDocument, 1); e.Handled = true; break;
                case Key.F when CurrentPage is not ViewerView: FocusFind(); e.Handled = true; break;
                case Key.OemComma: GoTo("settings"); e.Handled = true; break;
            }
        }
        base.OnPreviewKeyDown(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        UpdateThemeButton();
        SystemTheme.ApplyTitleBar(this, App.IsDark);
    }

    private void UpdateThemeButton()
    {
        // Sun when dark (click for light), moon when light (click for dark).
        ThemeGlyph.Text = App.IsDark ? Ic.Sun : Ic.Moon;
        ThemeLabel.Text = App.IsDark ? "Light mode" : "Dark mode";
        ThemeButton.ToolTip = App.IsDark ? "Switch to light mode" : "Switch to dark mode";
    }

    // ----- Toast -----

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
        ToastShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
        fade.Completed += (_, _) => { if (Toast.Opacity == 0) Toast.Visibility = Visibility.Collapsed; };
        Toast.BeginAnimation(OpacityProperty, fade);
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    // ----- Window placement -----

    private void RestorePlacement()
    {
        var s = App.Settings;
        if (s.WindowWidth is double w && s.WindowHeight is double h && s.WindowLeft is double l && s.WindowTop is double t)
        {
            // Only restore if it's still on screen
            if (l + 100 < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth && t >= SystemParameters.VirtualScreenTop - 10 &&
                l + w > SystemParameters.VirtualScreenLeft + 100 && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = l; Top = t; Width = Math.Max(w, MinWidth); Height = Math.Max(h, MinHeight);
            }
        }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        ReadAloud.Stop();
        if (!SelfTest.IsRunning && !Screenshots.IsRunning)
        {
            foreach (var session in Sessions.Where(x => x.IsDirty).ToList())
            {
                OpenDocument(session.ToDocument());
                if (!FileActions.ConfirmClose(session)) { e.Cancel = true; return; }
            }
            if (CurrentPage is ViewerView v && v.Session is { FilePath: { } path }) App.Settings.Remember(path, v.CurrentPage);
        }
        var s = App.Settings;
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        s.WindowLeft = r.Left; s.WindowTop = r.Top; s.WindowWidth = r.Width; s.WindowHeight = r.Height;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        s.Save();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        App.ThemeChanged -= OnThemeChanged;
        base.OnClosed(e);
        Application.Current.Shutdown();
    }
}
