using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using czytAI_i_sluchAI_ai.PdfReader.Models;
using czytAI_i_sluchAI_ai.PdfReader.Services;

namespace czytAI_i_sluchAI_ai.PdfReader.Controls;

/// <summary>
/// High-performance WPF page surface that draws the rendered PDF bitmap,
/// search highlight overlays, and interactive text selection / clickable links.
/// </summary>
public sealed class PdfPageControl : FrameworkElement
{
    private static readonly Brush LightPaperBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 255, 255)));
    private static readonly Brush DarkPaperBrush = Freeze(new SolidColorBrush(Color.FromRgb(28, 30, 34)));
    private static readonly Brush PlaceholderTextLight = Freeze(new SolidColorBrush(Color.FromRgb(140, 146, 156)));
    private static readonly Brush PlaceholderTextDark = Freeze(new SolidColorBrush(Color.FromRgb(120, 128, 140)));

    private static readonly Brush SearchMatchBrush = Freeze(new SolidColorBrush(Color.FromArgb(105, 255, 212, 59)));
    private static readonly Brush ActiveSearchMatchBrush = Freeze(new SolidColorBrush(Color.FromArgb(150, 255, 146, 20)));
    private static readonly Pen ActiveSearchBorderPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(217, 107, 0))), 1.5));

    private static readonly Brush SelectionBrush = Freeze(new SolidColorBrush(Color.FromArgb(92, 38, 132, 255)));
    private static readonly Pen PageBorderLightPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(40, 0, 0, 0))), 1.0));
    private static readonly Pen PageBorderDarkPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(65, 255, 255, 255))), 1.0));

    private readonly PdfDocumentService _documentService;

    private BitmapSource? _bitmap;
    private string _renderedKey = string.Empty;

    private IReadOnlyList<PdfSearchMatch> _searchMatches = [];
    private PdfSearchMatch? _activeSearchMatch;

    private IReadOnlyList<NormalizedRect> _selectionRects = [];
    private string _selectedText = string.Empty;

    private bool _isDraggingSelection;
    private Point _mouseDownPoint;
    private int _selectionAnchorChar = -1;
    private int _lastSelectionEndChar = -1;
    private PdfLinkInfo? _hoveredLink;
    private DateTime _lastHoverCheckUtc = DateTime.MinValue;

    public int PageIndex { get; }
    public PageMetrics Metrics { get; }
    public int RotationQuarterTurns { get; private set; }
    public bool NightReadingMode { get; private set; }
    public string SelectedText => _selectedText;
    public bool HasSelection => _selectionRects.Count > 0 && !string.IsNullOrEmpty(_selectedText);
    public string RenderedKey => _renderedKey;
    public bool HasBitmap => _bitmap is not null;

    public event Action<PdfPageControl, string>? SelectionChanged;
    public event Action<PdfLinkInfo>? LinkClicked;
    public event Action<PdfLinkInfo?>? LinkHovered;
    public event Action<PdfPageControl>? CopyRequested;
    public event Action<PdfPageControl>? CopyPageTextRequested;
    public event Action<PdfPageControl>? SelectAllRequested;
    public event Action? ZoomInRequested;
    public event Action? ZoomOutRequested;
    public event Action? FitWidthRequested;
    public event Action? FitPageRequested;
    public event Action? RotateClockwiseRequested;

    public PdfPageControl(PdfDocumentService documentService, PageMetrics metrics)
    {
        _documentService = documentService;
        PageIndex = metrics.PageIndex;
        Metrics = metrics;

        Focusable = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

        Width = Math.Max(16, Math.Round(metrics.GetDisplayWidth(1.0, 0)));
        Height = Math.Max(16, Math.Round(metrics.GetDisplayHeight(1.0, 0)));

        BuildContextMenu();
    }

    public void UpdateLayoutMetrics(double zoom, int rotationQuarterTurns, bool nightReadingMode)
    {
        RotationQuarterTurns = ((rotationQuarterTurns % 4) + 4) % 4;
        NightReadingMode = nightReadingMode;

        double newW = Math.Max(16, Math.Round(Metrics.GetDisplayWidth(zoom, RotationQuarterTurns)));
        double newH = Math.Max(16, Math.Round(Metrics.GetDisplayHeight(zoom, RotationQuarterTurns)));

        if (double.IsNaN(Width) || double.IsNaN(Height) ||
            Math.Abs(Width - newW) > 0.5 || Math.Abs(Height - newH) > 0.5)
        {
            Width = newW;
            Height = newH;
            InvalidateMeasure();
        }

        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsNaN(Width) ? 0 : Width;
        double h = double.IsNaN(Height) ? 0 : Height;
        return new Size(w, h);
    }

    public void SetRenderedBitmap(BitmapSource bitmap, string renderKey)
    {
        _bitmap = bitmap;
        _renderedKey = renderKey;
        InvalidateVisual();
    }

    public void ClearBitmap()
    {
        if (_bitmap is not null)
        {
            _bitmap = null;
            _renderedKey = string.Empty;
            InvalidateVisual();
        }
    }

    public void SetSearchHighlights(IReadOnlyList<PdfSearchMatch> pageMatches, PdfSearchMatch? activeMatch)
    {
        _searchMatches = pageMatches;
        _activeSearchMatch = activeMatch;
        InvalidateVisual();
    }

    public void SetSelection(IReadOnlyList<NormalizedRect> rects, string text)
    {
        _selectionRects = rects;
        _selectedText = text;
        InvalidateVisual();
        SelectionChanged?.Invoke(this, _selectedText);
    }

    public void ClearSelection(bool notify = true)
    {
        if (_selectionRects.Count == 0 && string.IsNullOrEmpty(_selectedText))
        {
            return;
        }

        _selectionRects = [];
        _selectedText = string.Empty;
        _selectionAnchorChar = -1;
        _lastSelectionEndChar = -1;
        InvalidateVisual();

        if (notify)
        {
            SelectionChanged?.Invoke(this, string.Empty);
        }
    }

    public void SelectAllText()
    {
        var (rects, text) = _documentService.GetSelectAllPage(PageIndex);
        SetSelection(rects, text);
    }

    public Rect? GetMatchDisplayRect(PdfSearchMatch match)
    {
        if (match.Rects.Count == 0 || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return null;
        }

        return match.Rects[0].ToDisplayRect(ActualWidth, ActualHeight, RotationQuarterTurns);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var bounds = new Rect(0, 0, w, h);

        // Background paper
        dc.DrawRectangle(NightReadingMode ? DarkPaperBrush : LightPaperBrush, null, bounds);

        if (_bitmap is not null)
        {
            dc.DrawImage(_bitmap, bounds);
        }
        else
        {
            // Clean lightweight placeholder while async rendering completes
            var ft = new FormattedText(
                $"Page {Metrics.Label}",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                13,
                NightReadingMode ? PlaceholderTextDark : PlaceholderTextLight,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            dc.DrawText(ft, new Point((w - ft.Width) / 2.0, (h - ft.Height) / 2.0));
        }

        // Search highlights
        if (_searchMatches.Count > 0)
        {
            foreach (PdfSearchMatch match in _searchMatches)
            {
                bool isActive = _activeSearchMatch is not null &&
                                ReferenceEquals(match, _activeSearchMatch);

                Brush fill = isActive ? ActiveSearchMatchBrush : SearchMatchBrush;
                Pen? pen = isActive ? ActiveSearchBorderPen : null;

                foreach (NormalizedRect nr in match.Rects)
                {
                    Rect r = nr.ToDisplayRect(w, h, RotationQuarterTurns);
                    r.Inflate(1.5, 1.0);
                    dc.DrawRoundedRectangle(fill, pen, r, 2.0, 2.0);
                }
            }
        }

        // Text selection overlay
        if (_selectionRects.Count > 0)
        {
            foreach (NormalizedRect nr in _selectionRects)
            {
                Rect r = nr.ToDisplayRect(w, h, RotationQuarterTurns);
                r.Inflate(0.5, 0.5);
                dc.DrawRectangle(SelectionBrush, null, r);
            }
        }

        // Subtle crisp page border
        dc.DrawRectangle(null, NightReadingMode ? PageBorderDarkPen : PageBorderLightPen, bounds);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        Point pos = e.GetPosition(this);
        _mouseDownPoint = pos;

        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;

        if (e.ClickCount == 2)
        {
            int charIdx = _documentService.GetCharIndexAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
            if (charIdx >= 0)
            {
                var word = _documentService.GetWordRangeAtChar(PageIndex, charIdx);
                if (word.HasValue)
                {
                    var (rects, text) = _documentService.GetSelection(PageIndex, word.Value.Start, word.Value.End);
                    SetSelection(rects, text);
                    e.Handled = true;
                    return;
                }
            }
        }
        else if (e.ClickCount == 3)
        {
            int charIdx = _documentService.GetCharIndexAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
            if (charIdx >= 0)
            {
                var line = _documentService.GetLineRangeAtChar(PageIndex, charIdx);
                if (line.HasValue)
                {
                    var (rects, text) = _documentService.GetSelection(PageIndex, line.Value.Start, line.Value.End);
                    SetSelection(rects, text);
                    e.Handled = true;
                    return;
                }
            }
        }

        // Start potential drag selection
        int anchor = _documentService.GetCharIndexAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
        _selectionAnchorChar = anchor;
        _lastSelectionEndChar = anchor;
        _isDraggingSelection = true;
        ClearSelection();
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        Point pos = e.GetPosition(this);
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;

        if (_isDraggingSelection && e.LeftButton == MouseButtonState.Pressed)
        {
            double dx = pos.X - _mouseDownPoint.X;
            double dy = pos.Y - _mouseDownPoint.Y;
            if ((dx * dx) + (dy * dy) < 9.0)
            {
                return;
            }

            if (_selectionAnchorChar < 0)
            {
                _selectionAnchorChar = _documentService.GetCharIndexAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
                if (_selectionAnchorChar < 0)
                {
                    return;
                }
            }

            int currentChar = _documentService.GetCharIndexAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
            if (currentChar >= 0 && currentChar != _lastSelectionEndChar)
            {
                _lastSelectionEndChar = currentChar;
                var (rects, text) = _documentService.GetSelection(PageIndex, _selectionAnchorChar, currentChar);
                SetSelection(rects, text);
            }

            return;
        }

        // Throttle hover hit-testing so mouse movement stays silky smooth.
        DateTime now = DateTime.UtcNow;
        if ((now - _lastHoverCheckUtc).TotalMilliseconds < 45)
        {
            return;
        }

        _lastHoverCheckUtc = now;

        PdfLinkInfo? link = _documentService.GetLinkAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
        if (!Equals(link, _hoveredLink))
        {
            _hoveredLink = link;
            ToolTip = link is not null ? link.TooltipText : null;
            LinkHovered?.Invoke(link);
        }

        if (link is not null)
        {
            Cursor = Cursors.Hand;
        }
        else
        {
            int charIdx = _documentService.GetCharIndexAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
            Cursor = charIdx >= 0 ? Cursors.IBeam : Cursors.Arrow;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        Point pos = e.GetPosition(this);
        bool wasDragging = _isDraggingSelection;
        _isDraggingSelection = false;

        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        if (wasDragging)
        {
            double dx = pos.X - _mouseDownPoint.X;
            double dy = pos.Y - _mouseDownPoint.Y;
            if ((dx * dx) + (dy * dy) < 16.0 && !HasSelection)
            {
                double w = ActualWidth > 0 ? ActualWidth : Width;
                double h = ActualHeight > 0 ? ActualHeight : Height;
                PdfLinkInfo? link = _documentService.GetLinkAtPoint(PageIndex, pos.X, pos.Y, w, h, RotationQuarterTurns);
                if (link is not null)
                {
                    LinkClicked?.Invoke(link);
                }
            }
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);

        if (_hoveredLink is not null)
        {
            _hoveredLink = null;
            ToolTip = null;
            LinkHovered?.Invoke(null);
        }
    }

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        var copyItem = new MenuItem { Header = "Copy Selected Text", InputGestureText = "Ctrl+C" };
        copyItem.Click += (_, _) => CopyRequested?.Invoke(this);

        var copyPageItem = new MenuItem { Header = "Copy All Text on Page" };
        copyPageItem.Click += (_, _) => CopyPageTextRequested?.Invoke(this);

        var selectAllItem = new MenuItem { Header = "Select All on Page", InputGestureText = "Ctrl+A" };
        selectAllItem.Click += (_, _) => SelectAllRequested?.Invoke(this);

        var zoomInItem = new MenuItem { Header = "Zoom In", InputGestureText = "Ctrl++" };
        zoomInItem.Click += (_, _) => ZoomInRequested?.Invoke();

        var zoomOutItem = new MenuItem { Header = "Zoom Out", InputGestureText = "Ctrl+-" };
        zoomOutItem.Click += (_, _) => ZoomOutRequested?.Invoke();

        var fitWidthItem = new MenuItem { Header = "Fit Width" };
        fitWidthItem.Click += (_, _) => FitWidthRequested?.Invoke();

        var fitPageItem = new MenuItem { Header = "Fit Page" };
        fitPageItem.Click += (_, _) => FitPageRequested?.Invoke();

        var rotateItem = new MenuItem { Header = "Rotate Clockwise", InputGestureText = "Ctrl+R" };
        rotateItem.Click += (_, _) => RotateClockwiseRequested?.Invoke();

        menu.Items.Add(copyItem);
        menu.Items.Add(selectAllItem);
        menu.Items.Add(copyPageItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(zoomInItem);
        menu.Items.Add(zoomOutItem);
        menu.Items.Add(fitWidthItem);
        menu.Items.Add(fitPageItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(rotateItem);

        menu.Opened += (_, _) => copyItem.IsEnabled = HasSelection;
        ContextMenu = menu;
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }
}
