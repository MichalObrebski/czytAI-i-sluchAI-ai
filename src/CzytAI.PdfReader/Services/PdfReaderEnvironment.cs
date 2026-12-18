using System.Text;
using System.Text.Json;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Ipc;
using CzytAI.PdfReader.Tools;

namespace CzytAI.PdfReader.Services;

/// <summary>
/// Adapts <see cref="PdfReadingContext"/>, <see cref="ReadingProgressTracker"/>, and
/// <see cref="ReadPdfPagesTool"/> into an external soundtrack environment that communicates
/// lightweight signals and performs lazy page-window extraction on request.
/// </summary>
public sealed class PdfReaderEnvironment : IDisposable {
    public const string DefaultEnvironmentId = "pdf-reader";
    public const string DefaultDisplayName = "PDF Reader";
    public const int NewDocumentDebounceMs = 500;
    public const int PageTurnDebounceMs = 1500;

    public const string DefaultPromptInstructions = """
        The active environment is a standalone PDF Reader with a configurable lookahead page window.
        - Ignore PDF boilerplate such as running headers, footers, page numbers, copyright notices, ISBNs, URLs, and citation lists.
        - When a window is mostly a title page, table of contents, or preface, infer the work's subject, tone, and era from the title, author, and chapter headings to pick an atmospheric opening overture.
        - On fresh-start updates, build a cohesive queue scaled to the lookahead window (1 track for 1 page; 2-3 tracks forming a smooth arc for multi-page windows), include `segment_label` (e.g., "p. 1" or "p. 2-4"), and write your response in the same language as the PDF excerpt.
        - On incremental page-turn updates with `(NEW)` pages, inspect `CURRENT SOUNDTRACK QUEUE` first, never interrupt the currently playing track, and queue 1 track only when the `(NEW)` page(s) introduce a noticeable shift in mood/scene/pacing or advance past the covered range.
        - Use `read_pdf_pages` only when the user asks about PDF content and the excerpt is not already included in the prompt.
        """;

    public const string DefaultPromptEmptyHint =
        "Open a PDF in the PDF Reader to score your reading, or ask me anything.";

    private static readonly JsonSerializerOptions SchemaJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly PdfReadingContext _context;
    private readonly ReadingProgressTracker _progress = new();
    private readonly Dictionary<string, IAgentTool> _tools;
    private readonly IReadOnlyList<AgentToolDescriptor> _toolDescriptors;
    private readonly Lock _lock = new();
    private bool _disposed;

    public PdfReaderEnvironment(PdfReadingContext context, ReadPdfPagesTool readPagesTool)
        : this(context, [readPagesTool ?? throw new ArgumentNullException(nameof(readPagesTool))]) {
    }

    public PdfReaderEnvironment(PdfReadingContext context, IEnumerable<IAgentTool> tools) {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        ArgumentNullException.ThrowIfNull(tools);

        _tools = new Dictionary<string, IAgentTool>(StringComparer.OrdinalIgnoreCase);
        var descriptors = new List<AgentToolDescriptor>();
        foreach (IAgentTool tool in tools) {
            if (_tools.TryAdd(tool.Name, tool)) {
                JsonElement schema = JsonSerializer.SerializeToElement(tool.ParametersSchema, SchemaJsonOptions);
                descriptors.Add(new AgentToolDescriptor(tool.Name, tool.Description, schema));
            }
        }

        _toolDescriptors = descriptors;

        _context.Navigated += OnContextNavigated;
        _context.DocumentReset += OnContextDocumentReset;
        _context.WindowSizeChanged += OnContextWindowSizeChanged;
    }

    public event Action<EnvContextChangedParams>? ContextChanged;
    public event Action<EnvContextResetParams>? ContextReset;

    public PdfReadingContext Context => _context;

    public bool HasActiveContext => _context.IsDocumentOpen && _context.PageCount > 0;

    public EnvHelloParams BuildHelloParams() =>
        new(
            EnvId: DefaultEnvironmentId,
            DisplayName: DefaultDisplayName,
            PromptInstructions: DefaultPromptInstructions,
            PromptEmptyHint: DefaultPromptEmptyHint,
            HasActiveContext: HasActiveContext,
            Tools: _toolDescriptors);

    /// <summary>
    /// Resets reading progress tracking (for initial connect or reconnect) and returns a
    /// fresh-start <see cref="EnvContextChangedParams"/> signal if a PDF is currently open.
    /// </summary>
    public EnvContextChangedParams? ResetProgressAndGetActiveContextSignal() {
        lock (_lock) {
            _progress.Reset();
        }

        if (!_context.IsDocumentOpen || _context.PageCount <= 0) {
            return null;
        }

        int currentPage = _context.CurrentPageIndex;
        string filePath = _context.FilePath;
        return new EnvContextChangedParams(
            SourceId: filePath,
            LocationLabel: FormatPageLabel(currentPage),
            StartsNewContext: true,
            IsExplicitJump: false,
            DebounceMs: NewDocumentDebounceMs,
            FreshStartReason: "New PDF opened");
    }

    public async Task<EnvironmentUpdate> PrepareUpdateAsync(
        EnvPrepareUpdateParams request,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);

        if (!_context.IsDocumentOpen || _context.PageCount <= 0) {
            return CreateEmptyUpdate();
        }

        string filePath = _context.FilePath;
        int currentPageIndex = _context.CurrentPageIndex;
        int pageCount = _context.PageCount;
        IReadOnlyList<int> windowIndices = _context.GetLookaheadPageIndices(currentPageIndex);
        if (windowIndices.Count == 0) {
            return CreateEmptyUpdate();
        }

        var nav = new PdfNavigationEvent(filePath, currentPageIndex, pageCount, IsNewDocument: false);

        ReadingUpdate decision;
        lock (_lock) {
            decision = _progress.Decide(nav, windowIndices, request.ForceFreshStart, request.ExplicitReason);
        }

        string locationLabel = FormatPageLabel(currentPageIndex);
        string windowLabel = FormatPageRange(windowIndices);

        if (decision.Kind == ReadingUpdateKind.None) {
            return new EnvironmentUpdate(
                Kind: EnvironmentUpdateKind.None,
                FreshStartReason: string.Empty,
                CurrentLocationLabel: locationLabel,
                WindowLabel: windowLabel,
                NewSegmentLabel: null,
                WindowSize: windowIndices.Count,
                IsJump: false,
                HasReadableContent: false,
                ContentText: string.Empty);
        }

        if (decision.Kind == ReadingUpdateKind.FreshStart) {
            bool hasReadableText = false;
            string extracted = await Task.Run(() => {
                string text = _context.ExtractPagesText(windowIndices, out bool found);
                hasReadableText = found;
                return text;
            }, cancellationToken).ConfigureAwait(false);

            string? emptyNotice = hasReadableText
                ? null
                : $"No selectable text found in {windowLabel} (scanned PDF); skipping soundtrack sync.";

            return new EnvironmentUpdate(
                Kind: EnvironmentUpdateKind.FreshStart,
                FreshStartReason: decision.FreshStartReason,
                CurrentLocationLabel: locationLabel,
                WindowLabel: windowLabel,
                NewSegmentLabel: windowLabel,
                WindowSize: windowIndices.Count,
                IsJump: decision.IsJump,
                HasReadableContent: hasReadableText,
                ContentText: extracted,
                EmptyContentNotice: emptyNotice);
        }

        // Incremental update
        var extractSet = new SortedSet<int>(decision.NewPages) { currentPageIndex };
        var newSet = decision.NewPages.ToHashSet();

        string incrementalText = await Task.Run(
            () => _context.ExtractPagesText([.. extractSet], out _, markAsNew: newSet),
            cancellationToken).ConfigureAwait(false);

        if (!HasNewPagesBody(incrementalText, decision.NewPages)) {
            return new EnvironmentUpdate(
                Kind: EnvironmentUpdateKind.None,
                FreshStartReason: string.Empty,
                CurrentLocationLabel: locationLabel,
                WindowLabel: windowLabel,
                NewSegmentLabel: null,
                WindowSize: windowIndices.Count,
                IsJump: false,
                HasReadableContent: false,
                ContentText: string.Empty);
        }

        string newRange = FormatPageRange(decision.NewPages);
        return new EnvironmentUpdate(
            Kind: EnvironmentUpdateKind.Incremental,
            FreshStartReason: string.Empty,
            CurrentLocationLabel: locationLabel,
            WindowLabel: windowLabel,
            NewSegmentLabel: newRange,
            WindowSize: windowIndices.Count,
            IsJump: false,
            HasReadableContent: true,
            ContentText: incrementalText);
    }

    public async Task<EnvInvokeToolResult> InvokeToolAsync(
        EnvInvokeToolParams request,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Name) || !_tools.TryGetValue(request.Name, out IAgentTool? tool)) {
            throw new KeyNotFoundException($"Tool '{request.Name}' is not registered in {DefaultDisplayName}.");
        }

        string output = await tool.ExecuteAsync(request.Arguments, cancellationToken).ConfigureAwait(false);
        return new EnvInvokeToolResult(output);
    }

    public static string FormatPageRange(IReadOnlyList<int> zeroBasedPages) {
        if (zeroBasedPages.Count == 0) {
            return "none";
        }

        if (zeroBasedPages.Count == 1) {
            return $"p. {zeroBasedPages[0] + 1}";
        }

        int first = zeroBasedPages[0] + 1;
        int last = zeroBasedPages[^1] + 1;
        return $"p. {first}-{last}";
    }

    public static bool HasNewPagesBody(string extracted, IReadOnlyList<int> newPages) {
        var newHeaders = newPages.Select(p => $"--- Page {p + 1} (NEW) ---").ToHashSet(StringComparer.Ordinal);
        bool inNewSection = false;

        foreach (string rawLine in extracted.Split('\n')) {
            string line = rawLine.Trim();
            if (line.StartsWith("--- Page ", StringComparison.Ordinal)) {
                inNewSection = newHeaders.Contains(line);
                continue;
            }

            if (inNewSection && line.Length > 0 && line != "[No selectable text on this page]") {
                return true;
            }
        }

        return false;
    }

    private void OnContextNavigated(PdfNavigationEvent nav) {
        bool isNewContext;
        bool isExplicitJump;
        lock (_lock) {
            isNewContext = _progress.BeginNavigation(nav, out isExplicitJump);
        }

        bool startsNewContext = nav.IsNewDocument || isNewContext;
        int debounceMs = (nav.IsNewDocument || isExplicitJump) ? NewDocumentDebounceMs : PageTurnDebounceMs;
        string? reason = startsNewContext
            ? (isExplicitJump ? "Jumped to a new section" : "New PDF opened")
            : null;

        ContextChanged?.Invoke(new EnvContextChangedParams(
            SourceId: nav.FilePath,
            LocationLabel: FormatPageLabel(nav.PageIndex),
            StartsNewContext: startsNewContext,
            IsExplicitJump: isExplicitJump,
            DebounceMs: debounceMs,
            FreshStartReason: reason));
    }

    private void OnContextDocumentReset() {
        lock (_lock) {
            _progress.Reset();
        }

        ContextReset?.Invoke(new EnvContextResetParams("PDF document closed or switched"));
    }

    private void OnContextWindowSizeChanged() {
        if (!_context.IsDocumentOpen || _context.PageCount <= 0) {
            return;
        }

        ContextChanged?.Invoke(new EnvContextChangedParams(
            SourceId: _context.FilePath,
            LocationLabel: FormatPageLabel(_context.CurrentPageIndex),
            StartsNewContext: false,
            IsExplicitJump: false,
            DebounceMs: NewDocumentDebounceMs));
    }

    private EnvironmentUpdate CreateEmptyUpdate() =>
        new(
            Kind: EnvironmentUpdateKind.None,
            FreshStartReason: string.Empty,
            CurrentLocationLabel: string.Empty,
            WindowLabel: string.Empty,
            NewSegmentLabel: null,
            WindowSize: _context.PageWindowSize,
            IsJump: false,
            HasReadableContent: false,
            ContentText: string.Empty);

    private static string FormatPageLabel(int zeroBasedPageIndex) => $"p. {zeroBasedPageIndex + 1}";

    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        _context.Navigated -= OnContextNavigated;
        _context.DocumentReset -= OnContextDocumentReset;
        _context.WindowSizeChanged -= OnContextWindowSizeChanged;
    }
}
