using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using czytAI_i_sluchAI_ai.MVVM.Controls;
using czytAI_i_sluchAI_ai.MVVM.ViewModels;
using czytAI_i_sluchAI_ai.PdfReader.Controls;
using czytAI_i_sluchAI_ai.PdfReader.Models;
using czytAI_i_sluchAI_ai.PdfReader.Native;
using czytAI_i_sluchAI_ai.PdfReader.Services;
using czytAI_i_sluchAI_ai.PdfReader.Views;

namespace czytAI_i_sluchAI_ai.MVVM.Views;

public partial class MainWindow : Window
{
    private enum FitMode
    {
        Custom,
        FitWidth,
        FitPage
    }

    private sealed class ThumbnailItem : INotifyPropertyChanged
    {
        private BitmapSource? _thumbnail;
        private double _width;
        private double _height;

        public int PageIndex { get; }
        public string PageLabel { get; }
        public string RenderedKey { get; set; } = string.Empty;

        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    OnPropertyChanged();
                }
            }
        }

        public double ThumbnailWidth
        {
            get => _width;
            set
            {
                if (Math.Abs(_width - value) > 0.5)
                {
                    _width = value;
                    OnPropertyChanged();
                }
            }
        }

        public double ThumbnailHeight
        {
            get => _height;
            set
            {
                if (Math.Abs(_height - value) > 0.5)
                {
                    _height = value;
                    OnPropertyChanged();
                }
            }
        }

        public ThumbnailItem(PageMetrics metrics)
        {
            PageIndex = metrics.PageIndex;
            PageLabel = metrics.Label;
            UpdateDimensions(metrics, 0);
        }

        public void UpdateDimensions(PageMetrics metrics, int rotationQuarterTurns)
        {
            const double targetWidth = 132.0;
            bool swapped = (rotationQuarterTurns & 1) == 1;
            double w = swapped ? metrics.HeightPoints : metrics.WidthPoints;
            double h = swapped ? metrics.WidthPoints : metrics.HeightPoints;
            double aspect = h / Math.Max(1.0, w);

            ThumbnailWidth = targetWidth;
            ThumbnailHeight = Math.Clamp(Math.Round(targetWidth * aspect), 60.0, 240.0);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed record RecentFileViewItem(string FilePath, string FileName, string Directory, string PageHint);

    private static readonly double[] ZoomSteps =
        [0.25, 0.33, 0.50, 0.67, 0.75, 0.85, 1.0, 1.15, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 4.0, 5.0];

    private readonly MainViewModel _viewModel;
    private readonly PdfDocumentService _pdfService;
    private readonly PdfReadingContext _readingContext;
    private readonly AppStateService _stateService = new();
    private readonly AppState _appState;

    private readonly List<PdfPageControl> _pageControls = [];
    private readonly List<Border> _pageContainers = [];
    private readonly ObservableCollection<ThumbnailItem> _thumbnails = [];
    private readonly ObservableCollection<PdfBookmarkItem> _bookmarks = [];

    private readonly Stack<int> _backHistory = new();
    private readonly Stack<int> _forwardHistory = new();

    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _renderDebounceTimer;

    private CancellationTokenSource? _renderCts;
    private CancellationTokenSource? _thumbnailCts;
    private CancellationTokenSource? _searchCts;
    private readonly HashSet<int> _inFlightPages = [];
    private readonly HashSet<int> _inFlightThumbnails = [];

    private List<PdfSearchMatch> _searchMatches = [];
    private int _activeSearchMatchIndex = -1;

    private PdfPageControl? _selectedPageControl;
    private int _currentPageIndex;
    private double _zoom = 1.0;
    private int _rotationQuarterTurns;
    private FitMode _fitMode = FitMode.FitWidth;
    private bool _isSinglePageMode;
    private bool _isNightReadingMode;
    private bool _isDarkTheme;
    private bool _isSidebarOpen = true;
    private double _savedSidebarWidth = 250;
    private bool _isAgentPanelOpen = true;
    private double _savedAgentPanelWidth = 340;

    private bool _suppressUiEvents;
    private bool _isLoadingDocument;
    private bool _isMiddlePanning;
    private Point _panStartPoint;
    private double _panStartHOffset;
    private double _panStartVOffset;
    private string? _initialPdfPath;

    public MainWindow(MainViewModel viewModel, PdfDocumentService pdfService, PdfReadingContext readingContext)
    {
        InitializeComponent();

        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _pdfService = pdfService ?? throw new ArgumentNullException(nameof(pdfService));
        _readingContext = readingContext ?? throw new ArgumentNullException(nameof(readingContext));
        DataContext = _viewModel;
        _viewModel.ChatMessageAdded += OnChatMessageAdded;

        _appState = _stateService.Load();

        ThumbnailsListBox.ItemsSource = _thumbnails;
        OutlineTreeView.ItemsSource = _bookmarks;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

        _renderDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        _renderDebounceTimer.Tick += RenderDebounceTimer_Tick;

        RestorePreferences();
        RefreshRecentFilesUi();

        SourceInitialized += (_, _) => WindowTitleBarHelper.ApplyDarkTitleBar(this, _isDarkTheme);
        Loaded += MainWindow_Loaded;
    }

    public void SetInitialPdfPath(string? initialPdfPath)
    {
        _initialPdfPath = initialPdfPath;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_initialPdfPath) && File.Exists(_initialPdfPath))
        {
            OpenPdfFile(_initialPdfPath);
        }
    }

    private void RestorePreferences()
    {
        _isDarkTheme = _appState.IsDarkTheme;
        _isNightReadingMode = _appState.IsNightReadingMode;
        _isSidebarOpen = _appState.IsSidebarOpen;
        _isAgentPanelOpen = _appState.IsAgentPanelOpen;
        _isSinglePageMode = _appState.IsSinglePageMode;
        _viewModel.IsAutoSyncEnabled = _appState.IsAutoSyncEnabled;

        if (_appState.WindowWidth >= MinWidth && _appState.WindowHeight >= MinHeight)
        {
            Width = _appState.WindowWidth;
            Height = _appState.WindowHeight;
        }

        if (_appState.IsMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        App.ApplyTheme(_isDarkTheme);

        _suppressUiEvents = true;
        DarkThemeToggleButton.IsChecked = _isDarkTheme;
        NightPaperToggleButton.IsChecked = _isNightReadingMode;
        SidebarToggleButton.IsChecked = _isSidebarOpen;
        AgentPanelToggleButton.IsChecked = _isAgentPanelOpen;
        SinglePageToggleButton.IsChecked = _isSinglePageMode;
        _suppressUiEvents = false;

        ApplySidebarVisibility();
        ApplyAgentPanelVisibility();
        UpdateViewModeIcon();
        UpdateStatusBar();
    }

    private void SavePreferences()
    {
        _appState.IsDarkTheme = _isDarkTheme;
        _appState.IsNightReadingMode = _isNightReadingMode;
        _appState.IsSidebarOpen = _isSidebarOpen;
        _appState.IsAgentPanelOpen = _isAgentPanelOpen;
        _appState.IsAutoSyncEnabled = _viewModel.IsAutoSyncEnabled;
        _appState.IsSinglePageMode = _isSinglePageMode;
        _appState.IsMaximized = WindowState == WindowState.Maximized;

        if (WindowState == WindowState.Normal)
        {
            _appState.WindowWidth = Width;
            _appState.WindowHeight = Height;
        }
        else
        {
            _appState.WindowWidth = RestoreBounds.Width;
            _appState.WindowHeight = RestoreBounds.Height;
        }

        RecordCurrentDocumentPosition();
        _stateService.Save(_appState);
    }

    /// <summary>
    /// Remembers the open document's page and zoom in the recent files. Documents opened from
    /// the internet are not remembered: they are not on disk to reopen.
    /// </summary>
    private void RecordCurrentDocumentPosition()
    {
        if (_pdfService.IsOpen && !_pdfService.IsFromMemory)
        {
            _stateService.RecordOpenedFile(_appState, _pdfService.FilePath, _currentPageIndex, _zoom);
        }
    }

    private void OpenPdfFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        if (!File.Exists(filePath))
        {
            MessageBox.Show(this, $"The file could not be found:\n{filePath}", "File Not Found",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        OpenDocument(password => _pdfService.Open(filePath, password), Path.GetFileName(filePath));
    }

    /// <summary>
    /// Asks for a PDF's address, downloads it into memory and opens it; nothing is written to disk.
    /// </summary>
    /// <param name="initialUrl">Address to fill in, e.g. a link dropped on the window.</param>
    /// <param name="startImmediately">Starts the download without waiting for the user.</param>
    private void OpenPdfFromUrl(string? initialUrl = null, bool startImmediately = false)
    {
        var dialog = new OpenUrlDialog(initialUrl, startImmediately) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Result is not { } pdf)
        {
            return;
        }

        // A password retry reuses the downloaded bytes instead of downloading again.
        OpenDocument(password => _pdfService.OpenFromMemory(pdf.Data, pdf.Url, pdf.DisplayName, password), pdf.DisplayName);
    }

    /// <summary>
    /// Opens a document with <paramref name="open"/>, asking for a password as long as one is
    /// needed, then shows it.
    /// </summary>
    /// <param name="open">Opens the document with the given password (null at first).</param>
    private void OpenDocument(Func<string?, PdfOpenResult> open, string displayName)
    {
        // Save position of currently open document before switching.
        RecordCurrentDocumentPosition();

        string? password = null;
        PdfOpenResult result;

        while (true)
        {
            result = open(password);
            if (result.IsSuccess)
            {
                break;
            }

            if (result.Status == PdfOpenStatus.PasswordRequired)
            {
                var dlg = new PasswordDialog(
                    displayName,
                    password is null ? null : result.ErrorMessage)
                {
                    Owner = this
                };

                if (dlg.ShowDialog() == true)
                {
                    password = dlg.Password;
                    continue;
                }

                return;
            }

            MessageBox.Show(this, result.ErrorMessage ?? "Could not open PDF document.",
                "Unable to Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        OnDocumentLoaded();
    }

    private void OnDocumentLoaded()
    {
        _isLoadingDocument = true;
        CancelPendingWork();
        _readingContext.NotifyDocumentSwitching();
        ClearSearchState(closeBar: false);

        _pageControls.Clear();
        _pageContainers.Clear();
        PagesHost.Children.Clear();
        _thumbnails.Clear();
        _bookmarks.Clear();
        _backHistory.Clear();
        _forwardHistory.Clear();
        _selectedPageControl = null;

        _rotationQuarterTurns = 0;

        // Downloaded documents have no saved position: they always start at the first page.
        RecentFileEntry? previous = _pdfService.IsFromMemory
            ? null
            : _stateService.FindRecentFile(_appState, _pdfService.FilePath);
        int restorePage = previous is not null
            ? Math.Clamp(previous.LastPageIndex, 0, Math.Max(0, _pdfService.PageCount - 1))
            : 0;

        if (previous is not null && previous.LastZoom is >= 0.25 and <= 5.0)
        {
            _zoom = previous.LastZoom;
            _fitMode = FitMode.Custom;
        }
        else
        {
            _fitMode = FitMode.FitWidth;
            _zoom = 1.0;
        }

        _currentPageIndex = restorePage;

        foreach (PageMetrics metrics in _pdfService.Pages)
        {
            var pageControl = new PdfPageControl(_pdfService, metrics);
            pageControl.SelectionChanged += PageControl_SelectionChanged;
            pageControl.LinkClicked += PageControl_LinkClicked;
            pageControl.LinkHovered += PageControl_LinkHovered;
            pageControl.CopyRequested += p => CopyTextToClipboard(p.SelectedText);
            pageControl.CopyPageTextRequested += p => CopyTextToClipboard(_pdfService.GetPageText(p.PageIndex));
            pageControl.SelectAllRequested += p => SelectAllOnPage(p);
            pageControl.ZoomInRequested += ZoomIn;
            pageControl.ZoomOutRequested += ZoomOut;
            pageControl.FitWidthRequested += () => SetFitMode(FitMode.FitWidth);
            pageControl.FitPageRequested += () => SetFitMode(FitMode.FitPage);
            pageControl.RotateClockwiseRequested += () => RotatePages(1);

            var container = new Border
            {
                Child = pageControl,
                Margin = new Thickness(0, 0, 0, 14),
                HorizontalAlignment = HorizontalAlignment.Center,
                BorderBrush = new SolidColorBrush(Color.FromArgb(30, 0, 0, 0)),
                BorderThickness = new Thickness(0, 0, 1, 2)
            };

            _pageControls.Add(pageControl);
            _pageContainers.Add(container);
            PagesHost.Children.Add(container);
            _thumbnails.Add(new ThumbnailItem(metrics));
        }

        // Initialize concrete page dimensions immediately before making the viewport visible.
        ApplyPageLayoutMetrics();
        ApplyPageVisibilityForMode();

        foreach (PdfBookmarkItem bm in _pdfService.GetBookmarks())
        {
            _bookmarks.Add(bm);
        }

        NoOutlineText.Visibility = _bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        WelcomeOverlay.Visibility = Visibility.Collapsed;
        DocumentScrollViewer.Visibility = Visibility.Visible;

        SetDocumentControlsEnabled(true);
        Title = $"{_pdfService.DisplayName} — czytAI & słuchAI";

        RecordCurrentDocumentPosition();
        _stateService.Save(_appState);
        RefreshRecentFilesUi();

        // Wait one layout pass so ViewportWidth / ViewportHeight are accurate before FitWidth & scroll.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            try
            {
                if (_fitMode != FitMode.Custom)
                {
                    RecalculateFitZoom();
                }

                ApplyPageLayoutMetrics();
                ApplyPageVisibilityForMode();
                ScrollToPage(restorePage, recordHistory: false);
                UpdateNavigationUi();
                UpdateStatusBar();
                ScheduleVisiblePageRenders(forceRefresh: true);
                ScheduleVisibleThumbnailRenders(forceRefresh: true);
            }
            finally
            {
                _isLoadingDocument = false;
                PdfDocumentProperties? props = _pdfService.GetProperties();
                _readingContext.NotifyDocumentLoaded(
                    _pdfService.FilePath,
                    _pdfService.PageCount,
                    _currentPageIndex,
                    props?.Title,
                    props?.Author);
            }
        });
    }

    private void SetDocumentControlsEnabled(bool enabled)
    {
        PrevPageButton.IsEnabled = enabled;
        NextPageButton.IsEnabled = enabled;
        PageNumberTextBox.IsEnabled = enabled;
        ZoomOutButton.IsEnabled = enabled;
        ZoomInButton.IsEnabled = enabled;
        ZoomComboBox.IsEnabled = enabled;
        FitWidthButton.IsEnabled = enabled;
        FitPageButton.IsEnabled = enabled;
        RotateLeftButton.IsEnabled = enabled;
        RotateRightButton.IsEnabled = enabled;
        SinglePageToggleButton.IsEnabled = enabled;
        FindToggleButton.IsEnabled = enabled;
        PrintButton.IsEnabled = enabled;
        PropertiesButton.IsEnabled = enabled;
    }

    private void CancelPendingWork()
    {
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = null;

        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        _inFlightPages.Clear();
        _inFlightThumbnails.Clear();
    }

    // ==================== LAYOUT, ZOOM & MODE ====================

    private void ApplyPageLayoutMetrics()
    {
        for (int i = 0; i < _pageControls.Count; i++)
        {
            _pageControls[i].UpdateLayoutMetrics(_zoom, _rotationQuarterTurns, _isNightReadingMode);
        }

        UpdateZoomUi();
    }

    private void ApplyPageVisibilityForMode()
    {
        for (int i = 0; i < _pageContainers.Count; i++)
        {
            _pageContainers[i].Visibility =
                (!_isSinglePageMode || i == _currentPageIndex)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }
    }

    private void RecalculateFitZoom()
    {
        if (!_pdfService.IsOpen || _pageControls.Count == 0)
        {
            return;
        }

        double availW = DocumentScrollViewer.ViewportWidth - 56;
        double availH = DocumentScrollViewer.ViewportHeight - 40;
        if (availW < 100 || availH < 100)
        {
            return;
        }

        PageMetrics current = _pdfService.Pages[Math.Clamp(_currentPageIndex, 0, _pdfService.PageCount - 1)];
        double baseW = current.GetDisplayWidth(1.0, _rotationQuarterTurns);
        double baseH = current.GetDisplayHeight(1.0, _rotationQuarterTurns);

        if (_fitMode == FitMode.FitWidth)
        {
            _zoom = Math.Clamp(availW / Math.Max(1.0, baseW), 0.25, 5.0);
        }
        else if (_fitMode == FitMode.FitPage)
        {
            double zW = availW / Math.Max(1.0, baseW);
            double zH = availH / Math.Max(1.0, baseH);
            _zoom = Math.Clamp(Math.Min(zW, zH), 0.25, 5.0);
        }
    }

    private void SetZoom(double newZoom, FitMode fitMode = FitMode.Custom, bool preserveAnchor = true)
    {
        if (!_pdfService.IsOpen)
        {
            return;
        }

        double clamped = Math.Clamp(newZoom, 0.25, 5.0);
        double verticalRatio = 0;
        if (preserveAnchor && DocumentScrollViewer.ExtentHeight > 0 && !_isSinglePageMode)
        {
            verticalRatio = (DocumentScrollViewer.VerticalOffset + (DocumentScrollViewer.ViewportHeight / 2.0))
                            / DocumentScrollViewer.ExtentHeight;
        }

        _fitMode = fitMode;
        _zoom = clamped;
        ApplyPageLayoutMetrics();
        UpdateStatusBar();

        if (preserveAnchor && !_isSinglePageMode)
        {
            PagesHost.UpdateLayout();
            double targetOffset = (verticalRatio * DocumentScrollViewer.ExtentHeight) - (DocumentScrollViewer.ViewportHeight / 2.0);
            DocumentScrollViewer.ScrollToVerticalOffset(Math.Max(0, targetOffset));
        }

        ScheduleVisiblePageRenders(forceRefresh: true);
    }

    private void SetFitMode(FitMode mode)
    {
        if (!_pdfService.IsOpen)
        {
            return;
        }

        _fitMode = mode;
        RecalculateFitZoom();
        SetZoom(_zoom, mode, preserveAnchor: true);
    }

    private void ZoomIn()
    {
        foreach (double step in ZoomSteps)
        {
            if (step > _zoom + 0.01)
            {
                SetZoom(step);
                return;
            }
        }

        SetZoom(5.0);
    }

    private void ZoomOut()
    {
        for (int i = ZoomSteps.Length - 1; i >= 0; i--)
        {
            if (ZoomSteps[i] < _zoom - 0.01)
            {
                SetZoom(ZoomSteps[i]);
                return;
            }
        }

        SetZoom(0.25);
    }

    private void RotatePages(int deltaQuarterTurns)
    {
        if (!_pdfService.IsOpen)
        {
            return;
        }

        _rotationQuarterTurns = ((_rotationQuarterTurns + deltaQuarterTurns) % 4 + 4) % 4;

        for (int i = 0; i < _thumbnails.Count; i++)
        {
            _thumbnails[i].UpdateDimensions(_pdfService.Pages[i], _rotationQuarterTurns);
        }

        if (_fitMode != FitMode.Custom)
        {
            RecalculateFitZoom();
        }

        ApplyPageLayoutMetrics();
        UpdateStatusBar();
        ScheduleVisiblePageRenders(forceRefresh: true);
        ScheduleVisibleThumbnailRenders(forceRefresh: true);
    }

    // ==================== NAVIGATION ====================

    private void ScrollToPage(int pageIndex, bool recordHistory = true, double? extraOffsetY = null, bool? isExplicitJump = null)
    {
        if (!_pdfService.IsOpen || _pageContainers.Count == 0)
        {
            return;
        }

        int target = Math.Clamp(pageIndex, 0, _pageContainers.Count - 1);

        if (recordHistory && target != _currentPageIndex)
        {
            _backHistory.Push(_currentPageIndex);
            _forwardHistory.Clear();
        }

        _currentPageIndex = target;

        if (_isSinglePageMode)
        {
            ApplyPageVisibilityForMode();
            DocumentScrollViewer.ScrollToVerticalOffset(extraOffsetY ?? 0);
        }
        else
        {
            PagesHost.UpdateLayout();
            Border container = _pageContainers[target];
            Point relative = container.TransformToAncestor(PagesHost).Transform(new Point(0, 0));
            double top = relative.Y + PagesHost.Margin.Top - 8;
            if (extraOffsetY.HasValue)
            {
                top += extraOffsetY.Value;
            }

            DocumentScrollViewer.ScrollToVerticalOffset(Math.Max(0, top));
        }

        UpdateNavigationUi();
        UpdateStatusBar();
        ScheduleVisiblePageRenders(forceRefresh: false);

        if (!_isLoadingDocument)
        {
            _readingContext.NotifyPageChanged(_currentPageIndex, isExplicitJump: isExplicitJump ?? recordHistory);
        }
    }

    private void UpdateCurrentPageFromScroll()
    {
        if (!_pdfService.IsOpen || _isLoadingDocument || _isSinglePageMode || _pageContainers.Count == 0)
        {
            return;
        }

        double viewportMidY = DocumentScrollViewer.VerticalOffset + (DocumentScrollViewer.ViewportHeight * 0.35);
        int bestPage = _currentPageIndex;
        double accumulatedY = PagesHost.Margin.Top;

        for (int i = 0; i < _pageContainers.Count; i++)
        {
            double ctrlH = _pageControls[i].ActualHeight > 0 ? _pageControls[i].ActualHeight : _pageControls[i].Height;
            if (double.IsNaN(ctrlH) || ctrlH <= 0)
            {
                return;
            }

            double itemH = ctrlH + _pageContainers[i].Margin.Bottom + 2;
            if (viewportMidY >= accumulatedY && viewportMidY <= accumulatedY + itemH)
            {
                bestPage = i;
                break;
            }

            if (accumulatedY > viewportMidY)
            {
                bestPage = Math.Max(0, i - 1);
                break;
            }

            accumulatedY += itemH;
            bestPage = i;
        }

        if (bestPage != _currentPageIndex)
        {
            _currentPageIndex = bestPage;
            UpdateNavigationUi();
            UpdateStatusBar();
            _readingContext.NotifyPageChanged(_currentPageIndex);
        }
    }

    private void UpdateNavigationUi()
    {
        _suppressUiEvents = true;

        if (_pdfService.IsOpen)
        {
            PageNumberTextBox.Text = (_currentPageIndex + 1).ToString();
            PageCountText.Text = $"/ {_pdfService.PageCount}";
            PrevPageButton.IsEnabled = _currentPageIndex > 0;
            NextPageButton.IsEnabled = _currentPageIndex < _pdfService.PageCount - 1;
            HistoryBackButton.IsEnabled = _backHistory.Count > 0;
            HistoryForwardButton.IsEnabled = _forwardHistory.Count > 0;

            if (_currentPageIndex >= 0 && _currentPageIndex < _thumbnails.Count)
            {
                ThumbnailsListBox.SelectedIndex = _currentPageIndex;
                if (_isSidebarOpen && ThumbnailsTabRadio.IsChecked == true)
                {
                    ThumbnailsListBox.ScrollIntoView(_thumbnails[_currentPageIndex]);
                }
            }
        }
        else
        {
            PageNumberTextBox.Text = string.Empty;
            PageCountText.Text = "/ 0";
            HistoryBackButton.IsEnabled = false;
            HistoryForwardButton.IsEnabled = false;
        }

        _suppressUiEvents = false;
    }

    private void UpdateZoomUi()
    {
        _suppressUiEvents = true;
        ZoomComboBox.Text = $"{Math.Round(_zoom * 100):0}%";
        FitWidthButton.IsChecked = _fitMode == FitMode.FitWidth;
        FitPageButton.IsChecked = _fitMode == FitMode.FitPage;
        _suppressUiEvents = false;
    }

    private void UpdateViewModeIcon()
    {
        string key = _isSinglePageMode ? "IconSinglePage" : "IconContinuous";
        if (TryFindResource(key) is Geometry geo)
        {
            ViewModeIconPath.Data = geo;
        }
    }

    private void UpdateStatusBar(PdfLinkInfo? hoveredLink = null)
    {
        if (!_pdfService.IsOpen)
        {
            StatusLeftText.Text = "Ready — Open a PDF or drag and drop a file here";
            StatusSelectionText.Text = string.Empty;
            StatusDimensionsText.Text = string.Empty;
            StatusModeText.Text = string.Empty;
            StatusZoomText.Text = string.Empty;
            return;
        }

        if (hoveredLink is not null)
        {
            StatusLeftText.Text = hoveredLink.TooltipText;
        }
        else
        {
            StatusLeftText.Text = $"{_pdfService.DisplayName}  •  Page {_currentPageIndex + 1} of {_pdfService.PageCount}";
        }

        PageMetrics current = _pdfService.Pages[Math.Clamp(_currentPageIndex, 0, _pdfService.PageCount - 1)];
        bool swapped = (_rotationQuarterTurns & 1) == 1;
        double wMm = (swapped ? current.HeightPoints : current.WidthPoints) * 25.4 / 72.0;
        double hMm = (swapped ? current.WidthPoints : current.HeightPoints) * 25.4 / 72.0;

        StatusDimensionsText.Text = $"{wMm:0} × {hMm:0} mm";
        StatusModeText.Text = _isSinglePageMode ? "Single Page" : "Continuous";
        StatusZoomText.Text = $"{Math.Round(_zoom * 100):0}%";
    }

    // ==================== LAZY ASYNC RENDERING ====================

    private void ScheduleVisiblePageRenders(bool forceRefresh)
    {
        if (!_pdfService.IsOpen || _pageControls.Count == 0)
        {
            return;
        }

        if (forceRefresh)
        {
            _renderCts?.Cancel();
            _renderCts?.Dispose();
            _renderCts = new CancellationTokenSource();
            _inFlightPages.Clear();
        }

        _renderCts ??= new CancellationTokenSource();
        CancellationToken ct = _renderCts.Token;

        (int firstVisible, int lastVisible) = GetVisiblePageRange();
        int preloadStart = Math.Max(0, firstVisible - 2);
        int preloadEnd = Math.Min(_pageControls.Count - 1, lastVisible + 2);

        // Evict bitmaps far from the viewport to keep RAM low on large documents.
        const int keepMargin = 8;
        for (int i = 0; i < _pageControls.Count; i++)
        {
            if (i < firstVisible - keepMargin || i > lastVisible + keepMargin)
            {
                _pageControls[i].ClearBitmap();
            }
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double dpiX = Math.Max(1.0, dpi.DpiScaleX);
        double dpiY = Math.Max(1.0, dpi.DpiScaleY);

        // Prioritize currently visible pages before preload buffer pages.
        var orderedPages = new List<int>(preloadEnd - preloadStart + 1);
        for (int i = firstVisible; i <= lastVisible; i++) orderedPages.Add(i);
        for (int i = preloadStart; i < firstVisible; i++) orderedPages.Add(i);
        for (int i = lastVisible + 1; i <= preloadEnd; i++) orderedPages.Add(i);

        int rotation = _rotationQuarterTurns;
        bool nightMode = _isNightReadingMode;

        foreach (int pageIndex in orderedPages)
        {
            PdfPageControl ctrl = _pageControls[pageIndex];
            int pxW = Math.Max(1, (int)Math.Round(ctrl.Width * dpiX));
            int pxH = Math.Max(1, (int)Math.Round(ctrl.Height * dpiY));
            string renderKey = $"{pxW}x{pxH}_r{rotation}_n{(nightMode ? 1 : 0)}";

            if (!forceRefresh && ctrl.RenderedKey == renderKey && ctrl.HasBitmap)
            {
                continue;
            }

            if (!_inFlightPages.Add(pageIndex))
            {
                continue;
            }

            Task.Run(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                BitmapSource? bmp = _pdfService.RenderPage(pageIndex, pxW, pxH, rotation, nightMode);
                if (bmp is null || ct.IsCancellationRequested)
                {
                    return;
                }

                Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                {
                    _inFlightPages.Remove(pageIndex);
                    if (ct.IsCancellationRequested || pageIndex >= _pageControls.Count)
                    {
                        return;
                    }

                    _pageControls[pageIndex].SetRenderedBitmap(bmp, renderKey);
                });
            }, ct).ContinueWith(_ =>
            {
                Dispatcher.BeginInvoke(() => _inFlightPages.Remove(pageIndex));
            }, TaskScheduler.Default);
        }
    }

    private (int First, int Last) GetVisiblePageRange()
    {
        if (_pageControls.Count == 0)
        {
            return (0, -1);
        }

        if (_isSinglePageMode)
        {
            int idx = Math.Clamp(_currentPageIndex, 0, _pageControls.Count - 1);
            return (idx, idx);
        }

        double viewTop = DocumentScrollViewer.VerticalOffset;
        double viewBottom = viewTop + Math.Max(400, DocumentScrollViewer.ViewportHeight);
        double y = PagesHost.Margin.Top;

        int first = -1;
        int last = -1;

        for (int i = 0; i < _pageControls.Count; i++)
        {
            double itemH = _pageControls[i].Height + _pageContainers[i].Margin.Bottom + 2;
            double itemBottom = y + itemH;

            if (itemBottom >= viewTop && y <= viewBottom)
            {
                if (first < 0) first = i;
                last = i;
            }

            y = itemBottom;
            if (y > viewBottom && first >= 0)
            {
                break;
            }
        }

        if (first < 0)
        {
            int idx = Math.Clamp(_currentPageIndex, 0, _pageControls.Count - 1);
            return (idx, idx);
        }

        return (first, last);
    }

    private void ScheduleVisibleThumbnailRenders(bool forceRefresh)
    {
        if (!_pdfService.IsOpen || !_isSidebarOpen || ThumbnailsTabRadio.IsChecked != true || _thumbnails.Count == 0)
        {
            return;
        }

        if (forceRefresh)
        {
            _thumbnailCts?.Cancel();
            _thumbnailCts?.Dispose();
            _thumbnailCts = new CancellationTokenSource();
            _inFlightThumbnails.Clear();
        }

        _thumbnailCts ??= new CancellationTokenSource();
        CancellationToken ct = _thumbnailCts.Token;

        // Render thumbnails around the visible sidebar scroll window (or current page).
        int center = _currentPageIndex;
        if (FindDescendant<ScrollViewer>(ThumbnailsListBox) is ScrollViewer sv && sv.ExtentHeight > 0)
        {
            double ratio = sv.VerticalOffset / Math.Max(1.0, sv.ExtentHeight);
            center = Math.Clamp((int)Math.Round(ratio * _thumbnails.Count) + 2, 0, _thumbnails.Count - 1);
        }

        int start = Math.Max(0, center - 8);
        int end = Math.Min(_thumbnails.Count - 1, center + 12);

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int rotation = _rotationQuarterTurns;
        bool nightMode = _isNightReadingMode;

        for (int i = start; i <= end; i++)
        {
            int pageIdx = i;
            ThumbnailItem item = _thumbnails[pageIdx];
            int pxW = Math.Max(1, (int)Math.Round(item.ThumbnailWidth * dpi.DpiScaleX));
            int pxH = Math.Max(1, (int)Math.Round(item.ThumbnailHeight * dpi.DpiScaleY));
            string key = $"thumb_{pxW}x{pxH}_r{rotation}_n{(nightMode ? 1 : 0)}";

            if (!forceRefresh && item.RenderedKey == key && item.Thumbnail is not null)
            {
                continue;
            }

            if (!_inFlightThumbnails.Add(pageIdx))
            {
                continue;
            }

            Task.Run(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                BitmapSource? bmp = _pdfService.RenderPage(pageIdx, pxW, pxH, rotation, nightMode);
                if (bmp is null || ct.IsCancellationRequested)
                {
                    return;
                }

                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    _inFlightThumbnails.Remove(pageIdx);
                    if (ct.IsCancellationRequested || pageIdx >= _thumbnails.Count)
                    {
                        return;
                    }

                    _thumbnails[pageIdx].RenderedKey = key;
                    _thumbnails[pageIdx].Thumbnail = bmp;
                });
            }, ct).ContinueWith(_ =>
            {
                Dispatcher.BeginInvoke(() => _inFlightThumbnails.Remove(pageIdx));
            }, TaskScheduler.Default);
        }
    }

    // ==================== SEARCH ====================

    private void OpenSearchBar()
    {
        if (!_pdfService.IsOpen)
        {
            return;
        }

        SearchBar.Visibility = Visibility.Visible;
        _suppressUiEvents = true;
        FindToggleButton.IsChecked = true;
        _suppressUiEvents = false;

        SearchTextBox.Focus();
        SearchTextBox.SelectAll();
    }

    private void ClearSearchState(bool closeBar)
    {
        _searchDebounceTimer.Stop();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        _searchMatches = [];
        _activeSearchMatchIndex = -1;

        foreach (PdfPageControl page in _pageControls)
        {
            page.SetSearchHighlights([], null);
        }

        SearchCountText.Text = string.Empty;
        PrevMatchButton.IsEnabled = false;
        NextMatchButton.IsEnabled = false;

        if (closeBar)
        {
            SearchBar.Visibility = Visibility.Collapsed;
            _suppressUiEvents = true;
            FindToggleButton.IsChecked = false;
            _suppressUiEvents = false;
        }
    }

    private async void RunSearchAsync()
    {
        if (!_pdfService.IsOpen)
        {
            return;
        }

        string query = SearchTextBox.Text;
        if (string.IsNullOrEmpty(query))
        {
            ClearSearchState(closeBar: false);
            return;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        CancellationToken ct = _searchCts.Token;

        bool matchCase = MatchCaseToggle.IsChecked == true;
        bool wholeWord = WholeWordToggle.IsChecked == true;
        SearchCountText.Text = "Searching...";

        try
        {
            List<PdfSearchMatch> matches = await _pdfService.SearchAllPagesAsync(query, matchCase, wholeWord, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            _searchMatches = matches;
            if (_searchMatches.Count == 0)
            {
                _activeSearchMatchIndex = -1;
                SearchCountText.Text = "No matches";
                PrevMatchButton.IsEnabled = false;
                NextMatchButton.IsEnabled = false;
                ApplySearchHighlightsToPages();
                return;
            }

            // Jump to the first match on or after the current page.
            int firstIndex = _searchMatches.FindIndex(m => m.PageIndex >= _currentPageIndex);
            _activeSearchMatchIndex = firstIndex >= 0 ? firstIndex : 0;

            PrevMatchButton.IsEnabled = true;
            NextMatchButton.IsEnabled = true;
            NavigateToActiveMatch();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search query.
        }
    }

    private void NavigateToActiveMatch()
    {
        if (_searchMatches.Count == 0 || _activeSearchMatchIndex < 0 || _activeSearchMatchIndex >= _searchMatches.Count)
        {
            return;
        }

        SearchCountText.Text = $"{_activeSearchMatchIndex + 1} / {_searchMatches.Count}";
        ApplySearchHighlightsToPages();

        PdfSearchMatch active = _searchMatches[_activeSearchMatchIndex];
        double? extraY = null;
        if (active.PageIndex >= 0 && active.PageIndex < _pageControls.Count)
        {
            Rect? rect = _pageControls[active.PageIndex].GetMatchDisplayRect(active);
            if (rect.HasValue)
            {
                extraY = Math.Max(0, rect.Value.Top - (DocumentScrollViewer.ViewportHeight * 0.35));
            }
        }

        ScrollToPage(active.PageIndex, recordHistory: false, extraOffsetY: extraY);
    }

    private void ApplySearchHighlightsToPages()
    {
        PdfSearchMatch? active = (_activeSearchMatchIndex >= 0 && _activeSearchMatchIndex < _searchMatches.Count)
            ? _searchMatches[_activeSearchMatchIndex]
            : null;

        var grouped = _searchMatches
            .GroupBy(m => m.PageIndex)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PdfSearchMatch>)g.ToList());

        for (int i = 0; i < _pageControls.Count; i++)
        {
            if (grouped.TryGetValue(i, out var pageMatches))
            {
                _pageControls[i].SetSearchHighlights(pageMatches, active);
            }
            else
            {
                _pageControls[i].SetSearchHighlights([], null);
            }
        }
    }

    private void StepSearchMatch(int delta)
    {
        if (_searchMatches.Count == 0)
        {
            return;
        }

        _activeSearchMatchIndex = ((_activeSearchMatchIndex + delta) % _searchMatches.Count + _searchMatches.Count) % _searchMatches.Count;
        NavigateToActiveMatch();
    }

    // ==================== SELECTION, LINKS & CLIPBOARD ====================

    private void PageControl_SelectionChanged(PdfPageControl page, string selectedText)
    {
        if (!string.IsNullOrEmpty(selectedText))
        {
            if (_selectedPageControl is not null && !ReferenceEquals(_selectedPageControl, page))
            {
                _selectedPageControl.ClearSelection(notify: false);
            }

            _selectedPageControl = page;
            StatusSelectionText.Text = $"{selectedText.Length} chars selected";
        }
        else if (ReferenceEquals(_selectedPageControl, page))
        {
            _selectedPageControl = null;
            StatusSelectionText.Text = string.Empty;
        }
    }

    private void SelectAllOnPage(PdfPageControl page)
    {
        if (_selectedPageControl is not null && !ReferenceEquals(_selectedPageControl, page))
        {
            _selectedPageControl.ClearSelection(notify: false);
        }

        page.SelectAllText();
    }

    private void ClearAllSelection()
    {
        _selectedPageControl?.ClearSelection();
        _selectedPageControl = null;
        StatusSelectionText.Text = string.Empty;
    }

    private static void CopyTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            // Clipboard can occasionally be locked by another process.
        }
    }

    private void PageControl_LinkHovered(PdfLinkInfo? link)
    {
        UpdateStatusBar(link);
    }

    private void PageControl_LinkClicked(PdfLinkInfo link)
    {
        if (link.IsInternal && link.TargetPageIndex.HasValue)
        {
            ScrollToPage(link.TargetPageIndex.Value, recordHistory: true);
        }
        else if (link.IsExternal && !string.IsNullOrWhiteSpace(link.Uri))
        {
            OpenSafeExternalUri(link.Uri);
        }
    }

    private void OpenSafeExternalUri(string rawUri)
    {
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out Uri? uri))
        {
            return;
        }

        bool allowedScheme =
            uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals(Uri.UriSchemeMailto, StringComparison.OrdinalIgnoreCase);

        if (!allowedScheme)
        {
            MessageBox.Show(this, $"Blocked opening link with unsupported scheme:\n{rawUri}",
                "Link Blocked", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open link:\n{ex.Message}",
                "Open Link Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ==================== RECENT FILES UI ====================

    private void RefreshRecentFilesUi()
    {
        var existing = _appState.RecentFiles
            .Where(r => File.Exists(r.FilePath))
            .Take(8)
            .Select(r => new RecentFileViewItem(
                r.FilePath,
                Path.GetFileName(r.FilePath),
                Path.GetDirectoryName(r.FilePath) ?? string.Empty,
                $"Page {r.LastPageIndex + 1}"))
            .ToList();

        WelcomeRecentList.ItemsSource = existing;
        WelcomeRecentPanel.Visibility = existing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RecentFilesButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var existing = _appState.RecentFiles.Where(r => File.Exists(r.FilePath)).Take(10).ToList();

        if (existing.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No recent documents", IsEnabled = false });
        }
        else
        {
            foreach (RecentFileEntry entry in existing)
            {
                string path = entry.FilePath;
                var item = new MenuItem
                {
                    Header = $"{Path.GetFileName(path)}  (p. {entry.LastPageIndex + 1})",
                    ToolTip = path
                };
                item.Click += (_, _) => OpenPdfFile(path);
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator());
            var clearItem = new MenuItem { Header = "Clear Recent Files" };
            clearItem.Click += ClearRecentButton_Click;
            menu.Items.Add(clearItem);
        }

        menu.PlacementTarget = RecentFilesButton;
        menu.IsOpen = true;
    }

    private void RecentFileItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string path)
        {
            OpenPdfFile(path);
        }
    }

    private void ClearRecentButton_Click(object sender, RoutedEventArgs e)
    {
        _appState.RecentFiles.Clear();
        _stateService.Save(_appState);
        RefreshRecentFilesUi();
    }

    // ==================== PRINTING & PROPERTIES ====================

    private void PrintDocument()
    {
        if (!_pdfService.IsOpen || _pdfService.PageCount == 0)
        {
            return;
        }

        var printDialog = new PrintDialog
        {
            UserPageRangeEnabled = true,
            MinPage = 1,
            MaxPage = (uint)_pdfService.PageCount,
            PageRangeSelection = PageRangeSelection.AllPages,
            PageRange = new PageRange(1, _pdfService.PageCount)
        };

        if (printDialog.ShowDialog() != true)
        {
            return;
        }

        int startIdx = 0;
        int endIdx = _pdfService.PageCount - 1;
        if (printDialog.PageRangeSelection == PageRangeSelection.UserPages)
        {
            startIdx = Math.Clamp(printDialog.PageRange.PageFrom - 1, 0, _pdfService.PageCount - 1);
            endIdx = Math.Clamp(printDialog.PageRange.PageTo - 1, startIdx, _pdfService.PageCount - 1);
        }

        var area = new Size(printDialog.PrintableAreaWidth, printDialog.PrintableAreaHeight);
        var paginator = new PdfPrintPaginator(_pdfService, area, startIdx, endIdx, _rotationQuarterTurns);

        try
        {
            printDialog.PrintDocument(paginator, _pdfService.DisplayName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Printing failed:\n{ex.Message}", "Print Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ShowPropertiesDialog()
    {
        PdfDocumentProperties? props = _pdfService.GetProperties();
        if (props is null)
        {
            return;
        }

        var dialog = new PropertiesDialog(props) { Owner = this };
        dialog.ShowDialog();
    }

    // ==================== EVENT HANDLERS ====================

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open PDF Document",
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            OpenPdfFile(dialog.FileName);
        }
    }

    private void OpenUrlButton_Click(object sender, RoutedEventArgs e)
    {
        // A link in the clipboard is filled in, so copying it from the browser is enough.
        string? clipboardUrl = null;
        try
        {
            if (Clipboard.ContainsText())
            {
                clipboardUrl = RemotePdfDownloader.TryParseUrl(Clipboard.GetText())?.ToString();
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // The clipboard is busy in another app; start with an empty box.
        }

        OpenPdfFromUrl(clipboardUrl);
    }

    private void SidebarToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _isSidebarOpen = SidebarToggleButton.IsChecked == true;
        ApplySidebarVisibility();

        if (_pdfService.IsOpen)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_fitMode != FitMode.Custom)
                {
                    RecalculateFitZoom();
                    ApplyPageLayoutMetrics();
                    UpdateStatusBar();
                    ScheduleVisiblePageRenders(forceRefresh: true);
                }

                if (_isSidebarOpen)
                {
                    ScheduleVisibleThumbnailRenders(forceRefresh: false);
                }
            });
        }
    }

    private void ApplySidebarVisibility()
    {
        if (_isSidebarOpen)
        {
            SidebarBorder.Visibility = Visibility.Visible;
            SidebarSplitter.Visibility = Visibility.Visible;
            SidebarColumn.MinWidth = 170;
            SidebarColumn.Width = new GridLength(_savedSidebarWidth > 170 ? _savedSidebarWidth : 250);
        }
        else
        {
            if (SidebarColumn.ActualWidth >= 170)
            {
                _savedSidebarWidth = SidebarColumn.ActualWidth;
            }

            SidebarBorder.Visibility = Visibility.Collapsed;
            SidebarSplitter.Visibility = Visibility.Collapsed;
            SidebarColumn.MinWidth = 0;
            SidebarColumn.Width = new GridLength(0);
        }
    }

    private void AgentPanelToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _isAgentPanelOpen = AgentPanelToggleButton.IsChecked == true;
        ApplyAgentPanelVisibility();

        if (_pdfService.IsOpen)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_fitMode != FitMode.Custom)
                {
                    RecalculateFitZoom();
                    ApplyPageLayoutMetrics();
                    UpdateStatusBar();
                    ScheduleVisiblePageRenders(forceRefresh: true);
                }
            });
        }
    }

    private void ApplyAgentPanelVisibility()
    {
        if (_isAgentPanelOpen)
        {
            AgentPanelBorder.Visibility = Visibility.Visible;
            AgentSplitter.Visibility = Visibility.Visible;
            AgentPanelColumn.MinWidth = 260;
            AgentPanelColumn.Width = new GridLength(_savedAgentPanelWidth > 260 ? _savedAgentPanelWidth : 340);
        }
        else
        {
            if (AgentPanelColumn.ActualWidth >= 260)
            {
                _savedAgentPanelWidth = AgentPanelColumn.ActualWidth;
            }

            AgentPanelBorder.Visibility = Visibility.Collapsed;
            AgentSplitter.Visibility = Visibility.Collapsed;
            AgentPanelColumn.MinWidth = 0;
            AgentPanelColumn.Width = new GridLength(0);
        }
    }

    private void OnChatMessageAdded()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (ChatScrollViewer.Visibility == Visibility.Visible)
            {
                ChatScrollViewer.ScrollToEnd();
            }
        });
    }

    private void AgentTab_Changed(object sender, RoutedEventArgs e)
    {
        if (ChatScrollViewer is null || LogsTextBox is null) return;

        bool showChat = ChatTabRadio.IsChecked == true;
        ChatScrollViewer.Visibility = showChat ? Visibility.Visible : Visibility.Collapsed;
        LogsTextBox.Visibility = showChat ? Visibility.Collapsed : Visibility.Visible;

        if (showChat)
        {
            ChatScrollViewer.ScrollToEnd();
        }
        else
        {
            LogsTextBox.ScrollToEnd();
        }
    }

    private void LogsTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        LogsTextBox.ScrollToEnd();
    }

    private void MarkdownHost_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Panel panel)
        {
            MarkdownRenderer.RenderInto(panel, panel.Tag as string);
        }
    }

    private void MarkdownHost_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Panel panel)
        {
            MarkdownRenderer.RenderInto(panel, panel.Tag as string);
        }
    }

    private void CopyChatMessageMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string text } && !string.IsNullOrEmpty(text))
        {
            CopyTextToClipboard(text);
        }
    }

    private void SidebarTab_Changed(object sender, RoutedEventArgs e)
    {
        if (ThumbnailsListBox is null || OutlinePanel is null) return;

        bool showThumbnails = ThumbnailsTabRadio.IsChecked == true;
        ThumbnailsListBox.Visibility = showThumbnails ? Visibility.Visible : Visibility.Collapsed;
        OutlinePanel.Visibility = showThumbnails ? Visibility.Collapsed : Visibility.Visible;

        if (showThumbnails)
        {
            ScheduleVisibleThumbnailRenders(forceRefresh: false);
        }
    }

    private void ThumbnailsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (ThumbnailsListBox.SelectedItem is ThumbnailItem item && item.PageIndex != _currentPageIndex)
        {
            ScrollToPage(item.PageIndex, recordHistory: true);
        }
    }

    private void ThumbnailsListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        ScheduleVisibleThumbnailRenders(forceRefresh: false);
    }

    private void OutlineTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not PdfBookmarkItem bookmark)
        {
            return;
        }

        if (bookmark.TargetPageIndex.HasValue)
        {
            ScrollToPage(bookmark.TargetPageIndex.Value, recordHistory: true);
        }
        else if (!string.IsNullOrWhiteSpace(bookmark.ExternalUri))
        {
            OpenSafeExternalUri(bookmark.ExternalUri);
        }
    }

    private void HistoryBackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backHistory.Count == 0) return;
        _forwardHistory.Push(_currentPageIndex);
        ScrollToPage(_backHistory.Pop(), recordHistory: false, isExplicitJump: true);
    }

    private void HistoryForwardButton_Click(object sender, RoutedEventArgs e)
    {
        if (_forwardHistory.Count == 0) return;
        _backHistory.Push(_currentPageIndex);
        ScrollToPage(_forwardHistory.Pop(), recordHistory: false, isExplicitJump: true);
    }

    private void PrevPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex > 0)
        {
            ScrollToPage(_currentPageIndex - 1, recordHistory: false);
        }
    }

    private void NextPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex + 1 < _pdfService.PageCount)
        {
            ScrollToPage(_currentPageIndex + 1, recordHistory: false);
        }
    }

    private void PageNumberTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPageNumberInput();
            DocumentScrollViewer.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            UpdateNavigationUi();
            DocumentScrollViewer.Focus();
            e.Handled = true;
        }
    }

    private void PageNumberTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitPageNumberInput();
    }

    private void CommitPageNumberInput()
    {
        if (!_pdfService.IsOpen) return;

        if (int.TryParse(PageNumberTextBox.Text.Trim(), out int pageNum) &&
            pageNum >= 1 && pageNum <= _pdfService.PageCount)
        {
            if (pageNum - 1 != _currentPageIndex)
            {
                ScrollToPage(pageNum - 1, recordHistory: true);
            }
        }
        else
        {
            UpdateNavigationUi();
        }
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomOut();
    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomIn();

    private void ZoomComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || ZoomComboBox.SelectedItem is not ComboBoxItem item) return;
        ApplyZoomText(item.Content?.ToString());
    }

    private void ZoomComboBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyZoomText(ZoomComboBox.Text);
            DocumentScrollViewer.Focus();
            e.Handled = true;
        }
    }

    private void ApplyZoomText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !_pdfService.IsOpen) return;

        string trimmed = text.Trim();
        if (trimmed.Equals("Fit Width", StringComparison.OrdinalIgnoreCase))
        {
            SetFitMode(FitMode.FitWidth);
            return;
        }

        if (trimmed.Equals("Fit Page", StringComparison.OrdinalIgnoreCase))
        {
            SetFitMode(FitMode.FitPage);
            return;
        }

        trimmed = trimmed.TrimEnd('%', ' ');
        if (double.TryParse(trimmed, out double pct) && pct >= 10 && pct <= 500)
        {
            SetZoom(pct / 100.0);
        }
        else
        {
            UpdateZoomUi();
        }
    }

    private void FitWidthButton_Click(object sender, RoutedEventArgs e) => SetFitMode(FitMode.FitWidth);
    private void FitPageButton_Click(object sender, RoutedEventArgs e) => SetFitMode(FitMode.FitPage);
    private void RotateLeftButton_Click(object sender, RoutedEventArgs e) => RotatePages(-1);
    private void RotateRightButton_Click(object sender, RoutedEventArgs e) => RotatePages(1);

    private void SinglePageToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _isSinglePageMode = SinglePageToggleButton.IsChecked == true;
        UpdateViewModeIcon();
        ApplyPageVisibilityForMode();
        ScrollToPage(_currentPageIndex, recordHistory: false);
        UpdateStatusBar();
        ScheduleVisiblePageRenders(forceRefresh: false);
    }

    private void FindToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (FindToggleButton.IsChecked == true)
        {
            OpenSearchBar();
        }
        else
        {
            ClearSearchState(closeBar: true);
        }
    }

    private void NightPaperToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _isNightReadingMode = NightPaperToggleButton.IsChecked == true;
        if (_pdfService.IsOpen)
        {
            ApplyPageLayoutMetrics();
            ScheduleVisiblePageRenders(forceRefresh: true);
            ScheduleVisibleThumbnailRenders(forceRefresh: true);
        }
    }

    private void DarkThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _isDarkTheme = DarkThemeToggleButton.IsChecked == true;
        App.ApplyTheme(_isDarkTheme);
    }

    private void PrintButton_Click(object sender, RoutedEventArgs e) => PrintDocument();
    private void PropertiesButton_Click(object sender, RoutedEventArgs e) => ShowPropertiesDialog();

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void SearchDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _searchDebounceTimer.Stop();
        RunSearchAsync();
    }

    private void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (_searchDebounceTimer.IsEnabled)
            {
                _searchDebounceTimer.Stop();
                RunSearchAsync();
            }
            else
            {
                StepSearchMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ClearSearchState(closeBar: true);
            e.Handled = true;
        }
    }

    private void SearchOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(SearchTextBox.Text))
        {
            RunSearchAsync();
        }
    }

    private void PrevMatchButton_Click(object sender, RoutedEventArgs e) => StepSearchMatch(-1);
    private void NextMatchButton_Click(object sender, RoutedEventArgs e) => StepSearchMatch(1);
    private void CloseSearchButton_Click(object sender, RoutedEventArgs e) => ClearSearchState(closeBar: true);

    private void DocumentScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_pdfService.IsOpen) return;

        UpdateCurrentPageFromScroll();
        _renderDebounceTimer.Stop();
        _renderDebounceTimer.Start();
    }

    private void RenderDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _renderDebounceTimer.Stop();
        ScheduleVisiblePageRenders(forceRefresh: false);
    }

    private void DocumentScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_pdfService.IsOpen || _fitMode == FitMode.Custom)
        {
            return;
        }

        RecalculateFitZoom();
        ApplyPageLayoutMetrics();
        UpdateStatusBar();
        ScheduleVisiblePageRenders(forceRefresh: true);
    }

    private void DocumentScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_pdfService.IsOpen) return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Delta > 0) ZoomIn();
            else ZoomOut();
            e.Handled = true;
        }
        else if (_isSinglePageMode)
        {
            // At top/bottom edge in single-page mode, mouse wheel turns pages smoothly.
            if (e.Delta < 0 && DocumentScrollViewer.VerticalOffset >= DocumentScrollViewer.ScrollableHeight - 1)
            {
                if (_currentPageIndex + 1 < _pdfService.PageCount)
                {
                    ScrollToPage(_currentPageIndex + 1, recordHistory: false);
                    e.Handled = true;
                }
            }
            else if (e.Delta > 0 && DocumentScrollViewer.VerticalOffset <= 1)
            {
                if (_currentPageIndex > 0)
                {
                    ScrollToPage(_currentPageIndex - 1, recordHistory: false);
                    e.Handled = true;
                }
            }
        }
    }

    private void DocumentScrollViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            _isMiddlePanning = true;
            _panStartPoint = e.GetPosition(DocumentScrollViewer);
            _panStartHOffset = DocumentScrollViewer.HorizontalOffset;
            _panStartVOffset = DocumentScrollViewer.VerticalOffset;
            DocumentScrollViewer.CaptureMouse();
            Cursor = Cursors.ScrollAll;
            e.Handled = true;
        }
    }

    private void DocumentScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isMiddlePanning)
        {
            Point current = e.GetPosition(DocumentScrollViewer);
            DocumentScrollViewer.ScrollToHorizontalOffset(_panStartHOffset - (current.X - _panStartPoint.X));
            DocumentScrollViewer.ScrollToVerticalOffset(_panStartVOffset - (current.Y - _panStartPoint.Y));
            e.Handled = true;
        }
    }

    private void DocumentScrollViewer_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _isMiddlePanning)
        {
            _isMiddlePanning = false;
            DocumentScrollViewer.ReleaseMouseCapture();
            Cursor = Cursors.Arrow;
            e.Handled = true;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else if (GetDroppedUrl(e.Data) is not null)
        {
            e.Effects = DragDropEffects.Link;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            string? pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                          ?? files.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(pdf))
            {
                OpenPdfFile(pdf);
            }
        }
        else if (GetDroppedUrl(e.Data) is { } url)
        {
            // Opened after the drop completes, so the browser is not kept waiting on the dialog.
            Dispatcher.BeginInvoke(() => OpenPdfFromUrl(url, startImmediately: true));
        }
    }

    /// <summary>
    /// The http(s) address of a link dragged from a browser; null when the data holds none.
    /// </summary>
    private static string? GetDroppedUrl(IDataObject data)
    {
        // Browsers offer a dragged link as "UniformResourceLocatorW" and as plain text.
        foreach (string format in new[] { "UniformResourceLocatorW", DataFormats.UnicodeText, DataFormats.Text })
        {
            try
            {
                if (!data.GetDataPresent(format))
                {
                    continue;
                }

                string? text = data.GetData(format) switch
                {
                    string s => s,
                    MemoryStream stream => System.Text.Encoding.Unicode.GetString(stream.ToArray()),
                    _ => null,
                };

                // The URL format ends with a NUL; plain text may hold extra lines.
                string? firstLine = text?.Split('\0', '\r', '\n').FirstOrDefault(l => l.Trim().Length > 0);
                if (RemotePdfDownloader.TryParseUrl(firstLine) is { } url)
                {
                    return url.ToString();
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // A format the source advertised but could not deliver; try the next one.
            }
        }

        return null;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        bool typingInInput = Keyboard.FocusedElement is TextBox;

        if (ctrl && shift && e.Key == Key.O)
        {
            OpenUrlButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.O)
        {
            OpenButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F9)
        {
            SidebarToggleButton.IsChecked = !_isSidebarOpen;
            SidebarToggleButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F10 || (e.Key == Key.System && e.SystemKey == Key.F10))
        {
            AgentPanelToggleButton.IsChecked = !_isAgentPanelOpen;
            AgentPanelToggleButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (!_pdfService.IsOpen)
        {
            return;
        }

        if (ctrl && e.Key == Key.F)
        {
            OpenSearchBar();
            e.Handled = true;
        }
        else if (e.Key == Key.F3)
        {
            if (_searchMatches.Count > 0)
            {
                StepSearchMatch(shift ? -1 : 1);
            }
            else
            {
                OpenSearchBar();
            }

            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.P)
        {
            PrintDocument();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.G)
        {
            PageNumberTextBox.Focus();
            PageNumberTextBox.SelectAll();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.R)
        {
            RotatePages(shift ? -1 : 1);
            e.Handled = true;
        }
        else if (ctrl && (e.Key == Key.OemPlus || e.Key == Key.Add))
        {
            ZoomIn();
            e.Handled = true;
        }
        else if (ctrl && (e.Key == Key.OemMinus || e.Key == Key.Subtract))
        {
            ZoomOut();
            e.Handled = true;
        }
        else if (ctrl && (e.Key == Key.D0 || e.Key == Key.NumPad0))
        {
            SetZoom(1.0);
            e.Handled = true;
        }
        else if (ctrl && (e.Key == Key.D1 || e.Key == Key.NumPad1))
        {
            SetFitMode(FitMode.FitPage);
            e.Handled = true;
        }
        else if (ctrl && (e.Key == Key.D2 || e.Key == Key.NumPad2))
        {
            SetFitMode(FitMode.FitWidth);
            e.Handled = true;
        }
        else if (alt && e.SystemKey == Key.Left)
        {
            HistoryBackButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (alt && e.SystemKey == Key.Right)
        {
            HistoryForwardButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (alt && e.SystemKey == Key.Enter)
        {
            ShowPropertiesDialog();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.C && !typingInInput && _selectedPageControl?.HasSelection == true)
        {
            CopyTextToClipboard(_selectedPageControl.SelectedText);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.A && !typingInInput && _currentPageIndex < _pageControls.Count)
        {
            SelectAllOnPage(_pageControls[_currentPageIndex]);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (SearchBar.Visibility == Visibility.Visible)
            {
                ClearSearchState(closeBar: true);
                e.Handled = true;
            }
            else if (_selectedPageControl?.HasSelection == true)
            {
                ClearAllSelection();
                e.Handled = true;
            }
        }
        else if (!typingInInput && ctrl && e.Key == Key.Home)
        {
            ScrollToPage(0, recordHistory: true);
            e.Handled = true;
        }
        else if (!typingInInput && ctrl && e.Key == Key.End)
        {
            ScrollToPage(_pdfService.PageCount - 1, recordHistory: true);
            e.Handled = true;
        }
        else if (!typingInInput && _isSinglePageMode && (e.Key == Key.PageDown || e.Key == Key.Right))
        {
            if (_currentPageIndex + 1 < _pdfService.PageCount)
            {
                ScrollToPage(_currentPageIndex + 1, recordHistory: false);
                e.Handled = true;
            }
        }
        else if (!typingInInput && _isSinglePageMode && (e.Key == Key.PageUp || e.Key == Key.Left))
        {
            if (_currentPageIndex > 0)
            {
                ScrollToPage(_currentPageIndex - 1, recordHistory: false);
                e.Handled = true;
            }
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _viewModel.ChatMessageAdded -= OnChatMessageAdded;
        _viewModel.Shutdown();
        CancelPendingWork();
        SavePreferences();
        _readingContext.NotifyDocumentClosed();
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            T? nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
