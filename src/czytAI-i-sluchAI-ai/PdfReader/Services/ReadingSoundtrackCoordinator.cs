using czytAI_i_sluchAI_ai.Services.Spotify;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

/// <summary>
/// Coordinates automatic, debounced soundtrack scoring and lookahead queueing whenever the user
/// opens a PDF, turns pages, or skips to another section.
/// </summary>
/// <remarks>
/// What a navigation means is decided by <see cref="ReadingProgressTracker"/>, and the prompts
/// come from <see cref="SoundtrackPromptBuilder"/>. This class handles the events, the debounce,
/// cancellation of superseded runs, and the calls to the agent.
/// </remarks>
public sealed class ReadingSoundtrackCoordinator : IDisposable
{
    private static readonly TimeSpan NewDocumentDebounce = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PageTurnDebounce = TimeSpan.FromMilliseconds(1500);

    private readonly PdfReadingContext _context;
    private readonly SoundtrackQueue _queue;
    private readonly ISpotifyPlayer _player;
    private readonly ILogger<ReadingSoundtrackCoordinator> _logger;
    private readonly object _lock = new();

    // Guarded by _lock.
    private readonly ReadingProgressTracker _progress = new();

    // Runs still in progress, guarded by _lock. Several can be active at once: a page turn adds
    // a run without cancelling the one building the queue, while a fresh start, a new reading
    // context or shutdown cancels them all. Whoever removes a run from the set disposes it.
    private readonly HashSet<CancellationTokenSource> _activeRuns = [];

    private Func<string, string, string, CancellationToken, Task>? _runPromptAsync;
    private Action<string>? _logInfo;
    private Action<string>? _notifyChatSystem;
    private CancellationTokenSource? _debounceCts;
    private PdfNavigationEvent? _pendingNavigation;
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
            _progress.ClearPendingFreshStartReason();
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
        List<CancellationTokenSource> runsToCancel;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingNavigation = null;
            _progress.ClearPendingFreshStartReason();
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            runsToCancel = TakeActiveRunsLocked();
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();
        CancelRuns(runsToCancel);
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
        List<CancellationTokenSource> runsToCancel;
        Action<string>? log;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            debounceToCancel = _debounceCts;
            _debounceCts = null;
            runsToCancel = TakeActiveRunsLocked();

            _progress.Reset();
            _pendingNavigation = null;
            log = _logInfo;
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();
        CancelRuns(runsToCancel);

        if (_queue.Clear())
        {
            log?.Invoke("System: Switched PDF — cleared soundtrack queue.");
        }

        _ = FlushSpotifyQueueSafeAsync();
    }

    private void OnNavigated(PdfNavigationEvent nav)
    {
        PdfNavigationEvent? toSchedule = null;
        bool shouldResetQueue;
        bool isExplicitFragmentSkip;
        List<CancellationTokenSource> runsToCancel = [];
        Action<string>? log;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            log = _logInfo;

            bool isNewContext = _progress.BeginNavigation(nav, out isExplicitFragmentSkip);
            if (isNewContext)
            {
                runsToCancel = TakeActiveRunsLocked();
            }

            // With auto-sync off nothing would replace the queue after a jump within the same
            // book, so the music keeps playing. A new PDF still clears it.
            shouldResetQueue = isNewContext && (_isAutoSyncEnabled || !isExplicitFragmentSkip);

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
            if (_isAgentReady && _isAutoSyncEnabled)
            {
                toSchedule = _pendingNavigation;
            }
        }

        CancelRuns(runsToCancel);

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

        if (toSchedule is not null)
        {
            ScheduleDebounced(toSchedule);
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

    /// <summary>
    /// Runs one navigation in the background. Nothing awaits this task, so every failure ends
    /// here and is reported instead of being lost.
    /// </summary>
    private async Task ProcessNavigationAsync(
        PdfNavigationEvent nav,
        bool forceFreshStart,
        string? explicitReason = null)
    {
        try
        {
            await ProcessNavigationCoreAsync(nav, forceFreshStart, explicitReason);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer navigation, PDF switch, or shutdown.
        }
        catch (Exception ex)
        {
            // Goes to the technical log in the window through the logger provider.
            _logger.LogError(ex, "Soundtrack sync failed for p. {Page}.", nav.PageIndex + 1);

            Action<string>? notifyChat;
            lock (_lock) { notifyChat = _notifyChatSystem; }
            notifyChat?.Invoke($"Soundtrack sync failed for p. {nav.PageIndex + 1}: {ex.Message}");
        }
    }

    private async Task ProcessNavigationCoreAsync(
        PdfNavigationEvent nav,
        bool forceFreshStart,
        string? explicitReason)
    {
        Func<string, string, string, CancellationToken, Task>? runner;
        Action<string>? log;
        Action<string>? notifyChat;
        ReadingUpdate update;
        List<int> windowIndices = [.. _context.GetLookaheadPageIndices(nav.PageIndex)];
        if (windowIndices.Count == 0)
        {
            return;
        }

        CancellationTokenSource runCts;
        List<CancellationTokenSource> previousRuns = [];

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

            update = _progress.Decide(nav, windowIndices, forceFreshStart, explicitReason);
            if (update.Kind == ReadingUpdateKind.None)
            {
                return;
            }

            // A fresh start replaces everything still running; a page turn only adds a run,
            // so the queue being built for the window is not interrupted.
            if (update.Kind == ReadingUpdateKind.FreshStart)
            {
                previousRuns = TakeActiveRunsLocked();
            }

            runCts = new CancellationTokenSource();
            _activeRuns.Add(runCts);
        }

        bool isFreshStart = update.Kind == ReadingUpdateKind.FreshStart;
        if (isFreshStart)
        {
            CancelRuns(previousRuns);

            if (_queue.Clear() && update.IsJump)
            {
                log?.Invoke($"System: Skipped to p. {nav.PageIndex + 1} — cleared soundtrack queue.");
            }
        }

        CancellationToken ct = runCts.Token;

        try
        {
            if (isFreshStart)
            {
                await RunFreshStartAsync(nav, windowIndices, update.FreshStartReason, explicitReason, runner, log, notifyChat, ct);
            }
            else
            {
                await RunIncrementalAsync(nav, windowIndices, update.NewPages, runner, ct);
            }
        }
        finally
        {
            FinishRun(runCts);
        }
    }

    /// <summary>Removes every active run from the set; the caller must cancel them with <see cref="CancelRuns"/>.</summary>
    /// <remarks>The caller holds <see cref="_lock"/>.</remarks>
    private List<CancellationTokenSource> TakeActiveRunsLocked()
    {
        List<CancellationTokenSource> runs = [.. _activeRuns];
        _activeRuns.Clear();
        return runs;
    }

    private static void CancelRuns(List<CancellationTokenSource> runs)
    {
        foreach (CancellationTokenSource run in runs)
        {
            run.Cancel();
            run.Dispose();
        }
    }

    /// <summary>
    /// Disposes a finished run unless it was already taken for cancellation, in which case
    /// the canceller disposes it.
    /// </summary>
    private void FinishRun(CancellationTokenSource run)
    {
        bool owned;
        lock (_lock)
        {
            owned = _activeRuns.Remove(run);
        }

        if (owned)
        {
            run.Dispose();
        }
    }

    private async Task RunFreshStartAsync(
        PdfNavigationEvent nav,
        IReadOnlyList<int> windowIndices,
        string freshStartReason,
        string? explicitReason,
        Func<string, string, string, CancellationToken, Task> runner,
        Action<string>? log,
        Action<string>? notifyChat,
        CancellationToken ct)
    {
        await FlushSpotifyQueueSafeAsync(ct);

        bool hasReadableText = false;
        string extracted = await Task.Run(() =>
        {
            string text = _context.ExtractPagesText(windowIndices, out bool found);
            hasReadableText = found;
            return text;
        }, ct);

        string pageRange = SoundtrackPromptBuilder.FormatPageRange(windowIndices);
        if (!hasReadableText)
        {
            string notice = $"No selectable text found in {pageRange} (scanned PDF); skipping soundtrack sync.";
            log?.Invoke($"System: {notice}");
            notifyChat?.Invoke(notice);
            return;
        }

        string status = $"Scoring {pageRange}...";
        string bubbleSubtitle = explicitReason == "Manual re-score"
            ? $"Score Now • {pageRange}"
            : $"Auto • {pageRange}";
        string prompt = SoundtrackPromptBuilder.BuildFreshStartPrompt(freshStartReason, nav.PageIndex, windowIndices, extracted);
        await runner(status, bubbleSubtitle, prompt, ct);
    }

    private async Task RunIncrementalAsync(
        PdfNavigationEvent nav,
        IReadOnlyList<int> windowIndices,
        IReadOnlyList<int> newPages,
        Func<string, string, string, CancellationToken, Task> runner,
        CancellationToken ct)
    {
        var extractSet = new SortedSet<int>(newPages) { nav.PageIndex };
        var newSet = newPages.ToHashSet();

        string extracted = await Task.Run(
            () => _context.ExtractPagesText([.. extractSet], out _, markAsNew: newSet),
            ct);

        if (!SoundtrackPromptBuilder.HasNewPagesBody(extracted, newPages))
        {
            return;
        }

        string newRange = SoundtrackPromptBuilder.FormatPageRange(newPages);
        string status = $"Checking {newRange}...";
        string bubbleSubtitle = $"Auto • {newRange}";
        string prompt = SoundtrackPromptBuilder.BuildIncrementalPrompt(nav.PageIndex, windowIndices, newPages, extracted);
        await runner(status, bubbleSubtitle, prompt, ct);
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
}
