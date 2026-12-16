using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

public sealed record PdfNavigationEvent(
    string FilePath,
    int PageIndex,
    int PageCount,
    bool IsNewDocument,
    bool IsExplicitJump = false);

/// <summary>
/// Tracks the currently open PDF document, active page, and lookahead window size,
/// and extracts clean page-window text for the agent without screenshots or OCR.
/// </summary>
public sealed partial class PdfReadingContext
{
    public const int DefaultPageWindowSize = 3;
    public const int MinPageWindowSize = 1;
    public const int MaxPageWindowSize = 10;

    private const int MaxCharsPerPage = 2000;
    private const int MaxTotalChars = 8000;

    private readonly PdfDocumentService _pdfService;
    private readonly object _lock = new();

    private bool _isDocumentOpen;
    private string _filePath = string.Empty;
    private string _documentTitle = string.Empty;
    private string _documentAuthor = string.Empty;
    private int _pageCount;
    private int _currentPageIndex;
    private int _pageWindowSize;

    public PdfReadingContext(PdfDocumentService pdfService, int? initialWindowSize = null)
    {
        _pdfService = pdfService ?? throw new ArgumentNullException(nameof(pdfService));
        _pageWindowSize = Math.Clamp(initialWindowSize ?? DefaultPageWindowSize, MinPageWindowSize, MaxPageWindowSize);
    }

    public event Action<PdfNavigationEvent>? Navigated;
    public event Action? DocumentReset;
    public event Action? WindowSizeChanged;

    public bool IsDocumentOpen
    {
        get { lock (_lock) return _isDocumentOpen; }
    }

    public string FilePath
    {
        get { lock (_lock) return _filePath; }
    }

    public string DocumentTitle
    {
        get { lock (_lock) return _documentTitle; }
    }

    public string DocumentAuthor
    {
        get { lock (_lock) return _documentAuthor; }
    }

    public int PageCount
    {
        get { lock (_lock) return _pageCount; }
    }

    public int CurrentPageIndex
    {
        get { lock (_lock) return _currentPageIndex; }
    }

    public int PageWindowSize
    {
        get { lock (_lock) return _pageWindowSize; }
        set
        {
            int clamped = Math.Clamp(value, MinPageWindowSize, MaxPageWindowSize);
            bool changed;
            lock (_lock)
            {
                changed = _pageWindowSize != clamped;
                _pageWindowSize = clamped;
            }

            if (changed)
            {
                WindowSizeChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// Title for a document whose metadata has none: the file name without extension, also
    /// for a document opened from a URL (whose query string must not end up in the title).
    /// </summary>
    private static string TitleFromSource(string source)
    {
        string name = RemotePdfDownloader.TryParseUrl(source) is { } url
            ? Uri.UnescapeDataString(url.Segments.LastOrDefault()?.Trim('/') ?? string.Empty)
            : source;
        string title = Path.GetFileNameWithoutExtension(name);
        return title.Length > 0 ? title : source;
    }

    public void NotifyDocumentLoaded(string filePath, int pageCount, int currentPageIndex, string? title, string? author)
    {
        PdfNavigationEvent nav;
        lock (_lock)
        {
            _isDocumentOpen = !string.IsNullOrWhiteSpace(filePath) && pageCount > 0;
            _filePath = filePath ?? string.Empty;
            _pageCount = Math.Max(0, pageCount);
            _currentPageIndex = _pageCount > 0 ? Math.Clamp(currentPageIndex, 0, _pageCount - 1) : 0;
            _documentTitle = string.IsNullOrWhiteSpace(title)
                ? TitleFromSource(_filePath)
                : title.Trim();
            _documentAuthor = string.IsNullOrWhiteSpace(author) ? string.Empty : author.Trim();

            nav = new PdfNavigationEvent(_filePath, _currentPageIndex, _pageCount, IsNewDocument: true);
        }

        if (nav.PageCount > 0)
        {
            Navigated?.Invoke(nav);
        }
    }

    public void NotifyPageChanged(int pageIndex, bool isExplicitJump = false)
    {
        PdfNavigationEvent? nav = null;
        lock (_lock)
        {
            if (!_isDocumentOpen || _pageCount <= 0)
            {
                return;
            }

            int clamped = Math.Clamp(pageIndex, 0, _pageCount - 1);
            if (clamped == _currentPageIndex)
            {
                return;
            }

            _currentPageIndex = clamped;
            nav = new PdfNavigationEvent(_filePath, _currentPageIndex, _pageCount, IsNewDocument: false, IsExplicitJump: isExplicitJump);
        }

        Navigated?.Invoke(nav);
    }

    public void NotifyDocumentSwitching()
    {
        ClearDocumentState();
        DocumentReset?.Invoke();
    }

    public void NotifyDocumentClosed()
    {
        ClearDocumentState();
        DocumentReset?.Invoke();
    }

    private void ClearDocumentState()
    {
        lock (_lock)
        {
            _isDocumentOpen = false;
            _filePath = string.Empty;
            _documentTitle = string.Empty;
            _documentAuthor = string.Empty;
            _pageCount = 0;
            _currentPageIndex = 0;
        }
    }

    public IReadOnlyList<int> GetLookaheadPageIndices(int startPageIndex, int? windowSizeOverride = null)
    {
        int totalPages;
        int windowSize;
        lock (_lock)
        {
            if (!_isDocumentOpen || _pageCount <= 0)
            {
                return [];
            }

            totalPages = _pageCount;
            windowSize = windowSizeOverride.HasValue
                ? Math.Clamp(windowSizeOverride.Value, MinPageWindowSize, MaxPageWindowSize)
                : _pageWindowSize;
        }

        int start = Math.Clamp(startPageIndex, 0, totalPages - 1);
        int end = Math.Min(totalPages - 1, start + windowSize - 1);

        var indices = new List<int>(end - start + 1);
        for (int i = start; i <= end; i++)
        {
            indices.Add(i);
        }

        return indices;
    }

    public string ExtractPagesText(
        IReadOnlyList<int> pageIndices,
        out bool hasReadableText,
        IReadOnlySet<int>? markAsNew = null)
    {
        string title;
        string author;
        int currentPage;
        int pageCount;
        int windowSize;

        lock (_lock)
        {
            if (!_isDocumentOpen || _pageCount <= 0)
            {
                hasReadableText = false;
                return "No PDF document is currently open.";
            }

            title = _documentTitle;
            author = _documentAuthor;
            currentPage = _currentPageIndex;
            pageCount = _pageCount;
            windowSize = _pageWindowSize;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Document: {title}");
        if (author.Length > 0)
        {
            sb.AppendLine($"Author: {author}");
        }
        sb.AppendLine($"Current page: {currentPage + 1} / {pageCount}");
        sb.AppendLine($"Lookahead window size: {windowSize}");

        hasReadableText = false;
        foreach (int idx in pageIndices)
        {
            if (idx < 0 || idx >= pageCount)
            {
                continue;
            }

            if (sb.Length >= MaxTotalChars)
            {
                sb.AppendLine("\n...[Additional pages truncated for length]");
                break;
            }

            string raw = _pdfService.GetPageText(idx);
            string cleaned = CleanPageText(raw);

            string marker = markAsNew is not null && markAsNew.Contains(idx) ? " (NEW)" : string.Empty;
            sb.AppendLine();
            sb.AppendLine($"--- Page {idx + 1}{marker} ---");

            if (cleaned.Length == 0)
            {
                sb.AppendLine("[No selectable text on this page]");
                continue;
            }

            hasReadableText = true;
            if (cleaned.Length > MaxCharsPerPage)
            {
                cleaned = cleaned[..MaxCharsPerPage] + "\n...[Page truncated]";
            }

            int remaining = MaxTotalChars - sb.Length;
            if (cleaned.Length > remaining)
            {
                if (remaining > 40)
                {
                    sb.AppendLine(cleaned[..remaining] + "\n...[Truncated]");
                }
                break;
            }

            sb.AppendLine(cleaned);
        }

        return sb.ToString().TrimEnd();
    }

    private static string CleanPageText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string noNulls = raw.Replace("\0", string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        string collapsedSpaces = HorizontalWhitespaceRegex().Replace(noNulls, " ");
        string collapsedNewlines = MultiNewlineRegex().Replace(collapsedSpaces, "\n\n");
        return collapsedNewlines.Trim();
    }

    [GeneratedRegex(@"[^\S\n]+")]
    private static partial Regex HorizontalWhitespaceRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiNewlineRegex();
}
