using System.Text;
using czytAI_i_sluchAI_ai.Services.Spotify;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

/// <summary>
/// Coordinates automatic, debounced soundtrack scoring and lookahead queueing whenever the user
/// opens a PDF, turns pages, or skips to another section.
/// </summary>
public sealed class ReadingSoundtrackCoordinator : IDisposable
{
    private static readonly TimeSpan NewDocumentDebounce = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PageTurnDebounce = TimeSpan.FromMilliseconds(1500);

    private readonly PdfReadingContext _context;
    private readonly SoundtrackQueue _queue;
    private readonly ISpotifyPlayer _player;
    private readonly ILogger<ReadingSoundtrackCoordinator> _logger;
    private readonly object _lock = new();
    private readonly HashSet<int> _seenPages = [];

    private Func<string, string, string, CancellationToken, Task>? _runPromptAsync;
    private Action<string>? _logInfo;
    private Action<string>? _notifyChatSystem;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _activeRunCts;
    private PdfNavigationEvent? _pendingNavigation;
    private string _activeFilePath = string.Empty;
    private string? _pendingFreshStartReason;
    private int _lastProcessedPage = -1;
    private bool _isAutoSyncEnabled = true;
    private bool _isAgentReady;
    private bool _disposed;

    public ReadingSoundtrackCoordinator(
        PdfReadingContext context,
        SoundtrackQueue queue,
        ISpotifyPlayer player,
        ILogger<ReadingSoundtrackCoordinator>? logger = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _logger = logger ?? NullLogger<ReadingSoundtrackCoordinator>.Instance;

        _context.Navigated += OnNavigated;
        _context.DocumentReset += OnDocumentReset;
    }

    public event Action? AutoSyncChanged;

    public bool IsAutoSyncEnabled
    {
        get { lock (_lock) return _isAutoSyncEnabled; }
        set
        {
            bool changed;
            CancellationTokenSource? debounceToCancel = null;
            lock (_lock)
            {
                changed = _isAutoSyncEnabled != value;
                _isAutoSyncEnabled = value;
                if (!value)
                {
                    debounceToCancel = _debounceCts;
                    _debounceCts = null;
                }
            }

            debounceToCancel?.Cancel();
            debounceToCancel?.Dispose();

            if (changed)
            {
                AutoSyncChanged?.Invoke();
            }
        }
    }

    public void AttachCallbacks(
        Func<string, string, string, CancellationToken, Task> runPromptAsync,
        Action<string> logInfo,
        Action<string>? notifyChatSystem = null)
    {
        lock (_lock)
        {
            _runPromptAsync = runPromptAsync ?? throw new ArgumentNullException(nameof(runPromptAsync));
            _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
            _notifyChatSystem = notifyChatSystem;
        }
    }

    public void OnAgentReady()
    {
        PdfNavigationEvent? pending;
        bool autoSync;
        lock (_lock)
        {
            _isAgentReady = true;
            pending = _pendingNavigation;
            autoSync = _isAutoSyncEnabled;
        }

        if (autoSync && pending is not null)
        {
            ScheduleDebounced(pending);
        }
        else if (autoSync && _context.IsDocumentOpen && _context.PageCount > 0)
        {
            ScheduleDebounced(new PdfNavigationEvent(
                _context.FilePath,
                _context.CurrentPageIndex,
                _context.PageCount,
                IsNewDocument: true));
        }
    }

    public void TriggerManualScoreCurrentWindow()
    {
        if (!_context.IsDocumentOpen || _context.PageCount <= 0)
        {
            Action<string>? log;
            lock (_lock) { log = _logInfo; }
            log?.Invoke("System: Open a PDF document first to score its pages.");
            return;
        }

        CancellationTokenSource? debounceToCancel;
        lock (_lock)
        {
            if (_disposed || !_isAgentReady)
            {
                return;
            }

            debounceToCancel = _debounceCts;
            _debounceCts = null;
            _pendingNavigation = null;
            _pendingFreshStartReason = null;
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();

        var nav = new PdfNavigationEvent(
            _context.FilePath,
            _context.CurrentPageIndex,
            _context.PageCount,
            IsNewDocument: true);

        _ = ProcessNavigationAsync(nav, forceFreshStart: true, explicitReason: "Manual re-score");
    }

    public void Shutdown()
    {
        CancellationTokenSource? debounceToCancel;
        CancellationTokenSource? activeToCancel;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingNavigation = null;
            _pendingFreshStartReason = null;
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            activeToCancel = _activeRunCts;
            _activeRunCts = null;
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();
        activeToCancel?.Cancel();
        activeToCancel?.Dispose();
    }

    public void Dispose()
    {
        _context.Navigated -= OnNavigated;
        _context.DocumentReset -= OnDocumentReset;
        Shutdown();
    }

    private void OnDocumentReset()
    {
        CancellationTokenSource? debounceToCancel;
        CancellationTokenSource? activeToCancel;
        Action<string>? log;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            debounceToCancel = _debounceCts;
            _debounceCts = null;
            activeToCancel = _activeRunCts;
            _activeRunCts = null;

            _seenPages.Clear();
            _activeFilePath = string.Empty;
            _lastProcessedPage = -1;
            _pendingNavigation = null;
            _pendingFreshStartReason = "New PDF opened";
            log = _logInfo;
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();
        activeToCancel?.Cancel();
        activeToCancel?.Dispose();

        if (_queue.Clear())
        {
            log?.Invoke("System: Switched PDF — cleared soundtrack queue.");
        }

        _ = FlushSpotifyQueueSafeAsync();
    }

    private void OnNavigated(PdfNavigationEvent nav)
    {
        bool shouldSchedule;
        bool shouldResetQueue = false;
        bool isExplicitFragmentSkip = false;
        CancellationTokenSource? activeToCancel = null;
        Action<string>? log;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            log = _logInfo;

            bool isDifferentFile = _activeFilePath.Length > 0
                && !string.Equals(_activeFilePath, nav.FilePath, StringComparison.OrdinalIgnoreCase);

            isExplicitFragmentSkip = !nav.IsNewDocument
                && !isDifferentFile
                && nav.IsExplicitJump
                && _lastProcessedPage >= 0
                && Math.Abs(nav.PageIndex - _lastProcessedPage) >= 2;

            if (nav.IsNewDocument || isDifferentFile || isExplicitFragmentSkip)
            {
                activeToCancel = _activeRunCts;
                _activeRunCts = null;
                _seenPages.Clear();
                _lastProcessedPage = -1;
                _activeFilePath = nav.FilePath;
                _pendingFreshStartReason = isExplicitFragmentSkip ? "Jumped to a new section" : "New PDF opened";
                shouldResetQueue = true;
            }

            // Preserve IsNewDocument / IsExplicitJump flags if a scroll event fires before debounce completes.
            bool samePendingFile = _pendingNavigation is not null
                && string.Equals(_pendingNavigation.FilePath, nav.FilePath, StringComparison.OrdinalIgnoreCase);
            bool preserveNewDoc = samePendingFile && _pendingNavigation!.IsNewDocument;
            bool preserveJump = samePendingFile && _pendingNavigation!.IsExplicitJump;

            _pendingNavigation = nav with
            {
                IsNewDocument = nav.IsNewDocument || preserveNewDoc,
                IsExplicitJump = nav.IsExplicitJump || preserveJump
            };
            shouldSchedule = _isAgentReady && _isAutoSyncEnabled;
        }

        if (activeToCancel is not null)
        {
            activeToCancel.Cancel();
            activeToCancel.Dispose();
        }

        if (shouldResetQueue)
        {
            if (_queue.Clear())
            {
                log?.Invoke(isExplicitFragmentSkip
                    ? $"System: Skipped to p. {nav.PageIndex + 1} — cleared soundtrack queue."
                    : "System: Switched PDF — cleared soundtrack queue.");
            }

            _ = FlushSpotifyQueueSafeAsync();
        }

        if (shouldSchedule)
        {
            ScheduleDebounced(_pendingNavigation!);
        }
    }

    private void ScheduleDebounced(PdfNavigationEvent nav)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource next;
        TimeSpan delay = (nav.IsNewDocument || nav.IsExplicitJump) ? NewDocumentDebounce : PageTurnDebounce;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            previous = _debounceCts;
            next = new CancellationTokenSource();
            _debounceCts = next;
        }

        previous?.Cancel();
        previous?.Dispose();

        _ = RunDebouncedAsync(nav, delay, next.Token);
    }

    private async Task RunDebouncedAsync(PdfNavigationEvent nav, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await ProcessNavigationAsync(nav, forceFreshStart: false);
    }

    private async Task ProcessNavigationAsync(
        PdfNavigationEvent nav,
        bool forceFreshStart,
        string? explicitReason = null)
    {
        Func<string, string, string, CancellationToken, Task>? runner;
        Action<string>? log;
        Action<string>? notifyChat;
        bool isFreshStart;
        bool isJump = false;
        string freshStartReason;
        List<int> windowIndices = [.. _context.GetLookaheadPageIndices(nav.PageIndex)];
        if (windowIndices.Count == 0)
        {
            return;
        }

        List<int> newPages = [];
        CancellationTokenSource runCts;
        CancellationTokenSource? previousRunCts = null;

        lock (_lock)
        {
            if (_disposed || !_isAgentReady || (!forceFreshStart && !_isAutoSyncEnabled))
            {
                return;
            }

            _pendingNavigation = null;
            runner = _runPromptAsync;
            log = _logInfo;
            notifyChat = _notifyChatSystem;
            if (runner is null)
            {
                return;
            }

            bool isDifferentFile = !string.Equals(_activeFilePath, nav.FilePath, StringComparison.OrdinalIgnoreCase);
            isJump = !nav.IsNewDocument
                && !isDifferentFile
                && _lastProcessedPage >= 0
                && Math.Abs(nav.PageIndex - _lastProcessedPage) >= 2;

            isFreshStart = forceFreshStart
                || nav.IsNewDocument
                || isDifferentFile
                || _seenPages.Count == 0
                || isJump;

            if (isFreshStart)
            {
                freshStartReason = explicitReason
                    ?? _pendingFreshStartReason
                    ?? (isJump ? "Jumped to a new section" : "New PDF opened");
                _pendingFreshStartReason = null;

                _activeFilePath = nav.FilePath;
                _seenPages.Clear();
                foreach (int idx in windowIndices)
                {
                    _seenPages.Add(idx);
                }
                _lastProcessedPage = nav.PageIndex;

                previousRunCts = _activeRunCts;
                runCts = new CancellationTokenSource();
                _activeRunCts = runCts;
            }
            else
            {
                freshStartReason = string.Empty;
                _pendingFreshStartReason = null;
                _lastProcessedPage = nav.PageIndex;

                foreach (int idx in windowIndices)
                {
                    if (_seenPages.Add(idx))
                    {
                        newPages.Add(idx);
                    }
                }

                if (newPages.Count == 0)
                {
                    return;
                }

                runCts = new CancellationTokenSource();
                _activeRunCts?.Dispose();
                _activeRunCts = runCts;
            }
        }

        if (isFreshStart)
        {
            previousRunCts?.Cancel();
            previousRunCts?.Dispose();

            if (_queue.Clear() && isJump)
            {
                log?.Invoke($"System: Skipped to p. {nav.PageIndex + 1} — cleared soundtrack queue.");
            }
        }

        CancellationToken ct = runCts.Token;

        try
        {
            if (isFreshStart)
            {
                await FlushSpotifyQueueSafeAsync(ct);

                bool hasReadableText = false;
                string extracted = await Task.Run(() =>
                {
                    string text = _context.ExtractPagesText(windowIndices, out bool found);
                    hasReadableText = found;
                    return text;
                }, ct);

                if (!hasReadableText)
                {
                    string notice = $"No selectable text found in {FormatPageRange(windowIndices)} (scanned PDF); skipping soundtrack sync.";
                    log?.Invoke($"System: {notice}");
                    notifyChat?.Invoke(notice);
                    return;
                }

                string pageRange = FormatPageRange(windowIndices);
                string status = $"Scoring {pageRange}...";
                string bubbleSubtitle = explicitReason == "Manual re-score"
                    ? $"Score Now • {pageRange}"
                    : $"Auto • {pageRange}";
                string prompt = BuildFreshStartPrompt(freshStartReason, nav.PageIndex, windowIndices, extracted);
                await runner(status, bubbleSubtitle, prompt, ct);
            }
            else
            {
                var extractSet = new SortedSet<int>(newPages) { nav.PageIndex };
                var newSet = newPages.ToHashSet();

                string extracted = await Task.Run(
                    () => _context.ExtractPagesText([.. extractSet], out _, markAsNew: newSet),
                    ct);

                if (!HasNewPagesBody(extracted, newPages))
                {
                    return;
                }

                string newRange = FormatPageRange(newPages);
                string status = $"Checking {newRange}...";
                string bubbleSubtitle = $"Auto • {newRange}";
                string prompt = BuildIncrementalPrompt(nav.PageIndex, windowIndices, newPages, extracted);
                await runner(status, bubbleSubtitle, prompt, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer navigation, PDF switch, or shutdown.
        }
    }

    private async Task FlushSpotifyQueueSafeAsync(CancellationToken ct = default)
    {
        try
        {
            await _player.ClearQueueAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Expected when superseded or shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush Spotify playback queue.");
        }
    }

    private static bool HasNewPagesBody(string extracted, IReadOnlyList<int> newPages)
    {
        var newHeaders = newPages.Select(p => $"--- Page {p + 1} (NEW) ---").ToHashSet(StringComparer.Ordinal);
        bool inNewSection = false;

        foreach (string rawLine in extracted.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("--- Page ", StringComparison.Ordinal))
            {
                inNewSection = newHeaders.Contains(line);
                continue;
            }

            if (inNewSection && line.Length > 0 && line != "[No selectable text on this page]")
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildFreshStartPrompt(
        string triggerReason,
        int currentPageIndex,
        IReadOnlyList<int> windowIndices,
        string extractedText)
    {
        string targetCountGuidance = windowIndices.Count switch
        {
            <= 1 => "1 fitting track",
            2 => "2 complementary tracks forming a smooth arc",
            _ => "2 to 3 complementary tracks forming a cohesive soundtrack arc"
        };

        var sb = new StringBuilder();
        sb.AppendLine($"Trigger: {triggerReason}. Current page: {currentPageIndex + 1}. Lookahead window: {FormatPageRange(windowIndices)} ({windowIndices.Count} page(s)).");
        sb.AppendLine($"The full text for {FormatPageRange(windowIndices)} is included below — do NOT call `read_pdf_pages`.");
        sb.AppendLine($"Build a fresh soundtrack of {targetCountGuidance}:");
        sb.AppendLine("1. Optionally call `search_local_catalog` (with `limit: 10`, omitting `keywords` unless a specific world/culture/theme applies) to discover grounded candidates.");
        sb.AppendLine("2. Call `start_soundtrack_queue` ONCE with the ordered `tracks` array (each with `page_range` and a crisp, atmospheric 6–12 word `reason` in the PDF's language) so track 1 plays immediately and the remaining tracks replace the previous Spotify context cleanly.");
        sb.AppendLine("3. Write your reply in the same language as the PDF excerpt below, formatted as: 1 vivid italicized scene-mood sentence (`*...*`), followed by `- **Track** — Artist *(page)*: 1-sentence reason` bullets.");
        sb.AppendLine();
        sb.AppendLine(extractedText);
        return sb.ToString();
    }

    private static string BuildIncrementalPrompt(
        int currentPageIndex,
        IReadOnlyList<int> windowIndices,
        IReadOnlyList<int> newPages,
        string extractedText)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Page turn update: reader is now on page {currentPageIndex + 1}; lookahead window covers {FormatPageRange(windowIndices)}; newly entered page(s): {FormatPageRange(newPages)}.");
        sb.AppendLine("The full text for the current page and the `(NEW)` page(s) is included below — do NOT call `read_pdf_pages`.");
        sb.AppendLine("Inspect `CURRENT READING QUEUE` in your system context first.");
        sb.AppendLine("NEVER call `play_spotify_song` or `start_soundtrack_queue` (do not interrupt the track currently playing).");
        sb.AppendLine("If the `(NEW)` page(s) introduce a noticeable mood/scene/pacing shift OR advance beyond the pages covered by the queue, append 1 fitting track with `queue_spotify_song` (with `page_range` and a crisp 6–12 word `reason` in the PDF's language) and reply in the PDF's language with `*1-line mood*` + `- **Track** — Artist *(page)*: 1-sentence reason`.");
        sb.AppendLine("If the existing queue already fits the `(NEW)` page(s) well or the new page is mostly boilerplate/toc/references, do not queue a song and reply in the PDF's language with 1 concise sentence explaining why the current queue still fits.");
        sb.AppendLine();
        sb.AppendLine(extractedText);
        return sb.ToString();
    }

    private static string FormatPageRange(IReadOnlyList<int> zeroBasedPages)
    {
        if (zeroBasedPages.Count == 0)
        {
            return "none";
        }

        if (zeroBasedPages.Count == 1)
        {
            return $"p. {zeroBasedPages[0] + 1}";
        }

        int first = zeroBasedPages[0] + 1;
        int last = zeroBasedPages[^1] + 1;
        return $"p. {first}-{last}";
    }
}
