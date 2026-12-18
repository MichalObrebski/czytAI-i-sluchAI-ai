namespace czytAI_i_sluchAI_ai.PdfReader.Services;

/// <summary>What the soundtrack should do after a navigation.</summary>
internal enum ReadingUpdateKind
{
    /// <summary>Nothing new entered the lookahead window.</summary>
    None,

    /// <summary>Build a new queue for the whole window (new PDF, jump, or manual re-score).</summary>
    FreshStart,

    /// <summary>New pages entered the window; the agent may add a track to the queue.</summary>
    Incremental
}

/// <param name="Kind">What to do.</param>
/// <param name="FreshStartReason">Why a fresh start happens, for the prompt; empty otherwise.</param>
/// <param name="IsJump">True when the reader moved two or more pages away from the last processed page.</param>
/// <param name="NewPages">Zero-based pages that entered the window, for an incremental update.</param>
internal sealed record ReadingUpdate(
    ReadingUpdateKind Kind,
    string FreshStartReason,
    bool IsJump,
    IReadOnlyList<int> NewPages)
{
    public static ReadingUpdate None { get; } = new(ReadingUpdateKind.None, string.Empty, false, []);
}

/// <summary>
/// Remembers where the reader is in the open PDF and which pages the soundtrack already
/// covers, and decides whether a navigation needs a fresh soundtrack, an incremental update,
/// or nothing.
/// </summary>
/// <remarks>Not thread-safe: the caller must serialize access.</remarks>
internal sealed class ReadingProgressTracker
{
    private const string NewPdfReason = "New PDF opened";
    private const string JumpReason = "Jumped to a new section";

    // A move of this many pages or more away from the last processed page counts as a jump.
    private const int JumpDistancePages = 2;

    private readonly HashSet<int> _seenPages = [];
    private string _activeFilePath = string.Empty;
    private string? _pendingFreshStartReason;
    private int _lastProcessedPage = -1;

    /// <summary>Forgets the document: the next processed navigation is a fresh start for a new PDF.</summary>
    public void Reset()
    {
        _seenPages.Clear();
        _activeFilePath = string.Empty;
        _lastProcessedPage = -1;
        _pendingFreshStartReason = NewPdfReason;
    }

    /// <summary>Drops the reason remembered for the next fresh start.</summary>
    public void ClearPendingFreshStartReason() => _pendingFreshStartReason = null;

    /// <summary>
    /// Records a navigation as soon as it happens, before any debounce. Returns true when it
    /// starts a new reading context (new PDF, another file, or an explicit jump of two or
    /// more pages), so the current soundtrack queue no longer fits and should be cleared.
    /// </summary>
    /// <param name="isExplicitJump">True when the new context comes from an explicit jump within the same file.</param>
    public bool BeginNavigation(PdfNavigationEvent nav, out bool isExplicitJump)
    {
        bool isDifferentFile = _activeFilePath.Length > 0 && !IsActiveFile(nav.FilePath);

        isExplicitJump = !nav.IsNewDocument
            && !isDifferentFile
            && nav.IsExplicitJump
            && IsFarFromLastProcessedPage(nav.PageIndex);

        if (!nav.IsNewDocument && !isDifferentFile && !isExplicitJump)
        {
            return false;
        }

        _seenPages.Clear();
        _lastProcessedPage = -1;
        _activeFilePath = nav.FilePath;
        _pendingFreshStartReason = isExplicitJump ? JumpReason : NewPdfReason;
        return true;
    }

    /// <summary>
    /// Decides what to do for a navigation once it is processed, and records the window
    /// pages as covered.
    /// </summary>
    /// <param name="windowIndices">Zero-based pages of the lookahead window, in order.</param>
    /// <param name="forceFreshStart">True to start fresh regardless of the reading state.</param>
    /// <param name="explicitReason">Fresh-start reason that overrides the remembered one.</param>
    public ReadingUpdate Decide(
        PdfNavigationEvent nav,
        IReadOnlyList<int> windowIndices,
        bool forceFreshStart,
        string? explicitReason)
    {
        bool isDifferentFile = !IsActiveFile(nav.FilePath);
        bool isJump = !nav.IsNewDocument
            && !isDifferentFile
            && IsFarFromLastProcessedPage(nav.PageIndex);

        bool isFreshStart = forceFreshStart
            || nav.IsNewDocument
            || isDifferentFile
            || _seenPages.Count == 0
            || isJump;

        if (isFreshStart)
        {
            string reason = explicitReason
                ?? _pendingFreshStartReason
                ?? (isJump ? JumpReason : NewPdfReason);
            _pendingFreshStartReason = null;

            _activeFilePath = nav.FilePath;
            _seenPages.Clear();
            _seenPages.UnionWith(windowIndices);
            _lastProcessedPage = nav.PageIndex;

            return new ReadingUpdate(ReadingUpdateKind.FreshStart, reason, isJump, []);
        }

        _pendingFreshStartReason = null;
        _lastProcessedPage = nav.PageIndex;

        List<int> newPages = [];
        foreach (int idx in windowIndices)
        {
            if (_seenPages.Add(idx))
            {
                newPages.Add(idx);
            }
        }

        return newPages.Count == 0
            ? ReadingUpdate.None
            : new ReadingUpdate(ReadingUpdateKind.Incremental, string.Empty, false, newPages);
    }

    private bool IsActiveFile(string filePath) =>
        string.Equals(_activeFilePath, filePath, StringComparison.OrdinalIgnoreCase);

    private bool IsFarFromLastProcessedPage(int pageIndex) =>
        _lastProcessedPage >= 0 && Math.Abs(pageIndex - _lastProcessedPage) >= JumpDistancePages;
}
