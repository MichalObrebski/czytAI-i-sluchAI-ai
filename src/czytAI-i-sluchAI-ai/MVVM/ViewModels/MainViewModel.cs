using czytAI_i_sluchAI_ai.Agents;
using czytAI_i_sluchAI_ai.Core;
using czytAI_i_sluchAI_ai.MVVM.Models;
using czytAI_i_sluchAI_ai.PdfReader.Services;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.MVVM.ViewModels;

/// <summary>
/// State and actions for the AI soundtrack panel: structured chat messages, separate technical
/// logs, prompt input, live queue mirror, lookahead window size, and serialized agent calls.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    public sealed record AiStyleOption(AiMusicStyle Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly ConversationLog _log;
    private readonly SoundtrackQueue _queue;
    private readonly PdfReadingContext _readingContext;
    private readonly ReadingSoundtrackCoordinator _coordinator;
    private readonly UserTasteProfileService _tasteProfile;
    private readonly AiMusicCatalogService _aiCatalog;
    private readonly Func<CancellationToken, Task<Agent>> _agentFactory;
    private readonly PlaybackFeedbackMonitor? _feedbackMonitor;
    private readonly SemaphoreSlim _agentGate = new(1, 1);
    private readonly object _chatLock = new();
    private readonly List<ChatMessage> _chatMessages = [];

    private Agent? _agent;
    private string _promptText = string.Empty;
    private string _statusText = "Starting...";
    private bool _isSettingsOpen;
    private bool _isQueueExpanded = true;
    private bool _isBusy;
    private bool _isResyncingTaste;
    private bool _isRefreshingAiPool;

    public MainViewModel(
        ConversationLog log,
        SoundtrackQueue queue,
        PdfReadingContext readingContext,
        ReadingSoundtrackCoordinator coordinator,
        UserTasteProfileService tasteProfile,
        AiMusicCatalogService aiCatalog,
        Func<CancellationToken, Task<Agent>> agentFactory,
        PlaybackFeedbackMonitor? feedbackMonitor = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _readingContext = readingContext ?? throw new ArgumentNullException(nameof(readingContext));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
        _aiCatalog = aiCatalog ?? throw new ArgumentNullException(nameof(aiCatalog));
        _agentFactory = agentFactory ?? throw new ArgumentNullException(nameof(agentFactory));
        _feedbackMonitor = feedbackMonitor;

        // WPF marshals simple PropertyChanged notifications to the UI thread, so updating
        // immutable snapshots from background threads stays safe.
        _log.Changed += () => OnPropertyChanged(nameof(LogsText));
        _queue.Changed += () =>
        {
            OnPropertyChanged(nameof(QueueItems));
            OnPropertyChanged(nameof(HasQueueItems));
            OnPropertyChanged(nameof(QueueCount));
        };
        _readingContext.WindowSizeChanged += () =>
        {
            OnPropertyChanged(nameof(PageWindowSize));
            OnPropertyChanged(nameof(WindowChipText));
        };
        _coordinator.AutoSyncChanged += () => OnPropertyChanged(nameof(IsAutoSyncEnabled));
        _tasteProfile.StrengthChanged += () =>
        {
            OnPropertyChanged(nameof(PersonalizationStrength));
            OnPropertyChanged(nameof(TasteChipText));
            OnPropertyChanged(nameof(IsTasteActive));
        };
        _tasteProfile.InstrumentalOnlyChanged += () => OnPropertyChanged(nameof(IsInstrumentalOnly));
        _tasteProfile.ProfileUpdated += () => OnPropertyChanged(nameof(TasteSyncStatus));
        _aiCatalog.StateChanged += () =>
        {
            OnPropertyChanged(nameof(IsAiModeEnabled));
            OnPropertyChanged(nameof(SelectedAiStyle));
            OnPropertyChanged(nameof(AiPlaylistUrls));
            OnPropertyChanged(nameof(AiModeChipText));
            OnPropertyChanged(nameof(AiPoolStatus));
        };
        _aiCatalog.PoolUpdated += () => OnPropertyChanged(nameof(AiPoolStatus));

        _coordinator.AttachCallbacks(
            RunAutoPromptAsync,
            line => _log.AppendLine(line),
            notice => AppendChatMessage(ChatMessageRole.System, notice));

        SendPromptCommand = new AsyncRelayCommand(SendTypedPromptAsync, () => IsReady);
        ScoreCurrentWindowCommand = new AsyncRelayCommand(
            () =>
            {
                _coordinator.TriggerManualScoreCurrentWindow();
                return Task.CompletedTask;
            },
            () => IsReady);
        ClearTasteFeedbackCommand = new AsyncRelayCommand(ClearTasteFeedbackAsync);
        ResyncSpotifyTasteCommand = new AsyncRelayCommand(ResyncSpotifyTasteAsync, () => IsReady && !IsResyncingTaste);
        RefreshAiCatalogCommand = new AsyncRelayCommand(RefreshAiCatalogAsync, () => IsReady && !IsRefreshingAiPool);
    }

    public event Action? ChatMessageAdded;

    public AsyncRelayCommand SendPromptCommand { get; }

    public AsyncRelayCommand ScoreCurrentWindowCommand { get; }

    public AsyncRelayCommand ClearTasteFeedbackCommand { get; }

    public AsyncRelayCommand ResyncSpotifyTasteCommand { get; }

    public AsyncRelayCommand RefreshAiCatalogCommand { get; }

    public IReadOnlyList<int> AvailableWindowSizes { get; } = [1, 2, 3, 4, 5, 6, 8, 10];

    public IReadOnlyList<PersonalizationStrength> AvailablePersonalizationStrengths { get; } =
    [
        PersonalizationStrength.Off,
        PersonalizationStrength.Subtle,
        PersonalizationStrength.Balanced,
        PersonalizationStrength.Strong
    ];

    public IReadOnlyList<AiStyleOption> AvailableAiStyles { get; } =
        Enum.GetValues<AiMusicStyle>()
            .Select(style => new AiStyleOption(style, AiMusicCatalogService.GetStyleDisplayName(style)))
            .ToArray();

    public string LogsText => _log.Text;

    public IReadOnlyList<ChatMessage> ChatMessages
    {
        get
        {
            lock (_chatLock)
            {
                return [.. _chatMessages];
            }
        }
    }

    public bool HasChatMessages
    {
        get
        {
            lock (_chatLock)
            {
                return _chatMessages.Count > 0;
            }
        }
    }

    public IReadOnlyList<QueuedTrackItem> QueueItems => _queue.GetItems();

    public bool HasQueueItems => QueueItems.Count > 0;

    public int QueueCount => QueueItems.Count;

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set => SetProperty(ref _isSettingsOpen, value);
    }

    public bool IsQueueExpanded
    {
        get => _isQueueExpanded;
        set => SetProperty(ref _isQueueExpanded, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public bool IsResyncingTaste
    {
        get => _isResyncingTaste;
        private set
        {
            if (SetProperty(ref _isResyncingTaste, value))
            {
                AsyncRelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsRefreshingAiPool
    {
        get => _isRefreshingAiPool;
        private set
        {
            if (SetProperty(ref _isRefreshingAiPool, value))
            {
                AsyncRelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string PromptText
    {
        get => _promptText;
        set => SetProperty(ref _promptText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsReady => _agent is not null;

    public bool IsAutoSyncEnabled
    {
        get => _coordinator.IsAutoSyncEnabled;
        set
        {
            if (_coordinator.IsAutoSyncEnabled != value)
            {
                _coordinator.IsAutoSyncEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public int PageWindowSize
    {
        get => _readingContext.PageWindowSize;
        set
        {
            if (_readingContext.PageWindowSize != value)
            {
                _readingContext.PageWindowSize = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WindowChipText));
            }
        }
    }

    public PersonalizationStrength PersonalizationStrength
    {
        get => _tasteProfile.Strength;
        set
        {
            if (_tasteProfile.Strength != value)
            {
                _tasteProfile.Strength = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TasteChipText));
                OnPropertyChanged(nameof(IsTasteActive));
                _log.AppendLine($"System: Personalization strength set to {value}.");
            }
        }
    }

    public bool IsInstrumentalOnly
    {
        get => _tasteProfile.InstrumentalOnly;
        set
        {
            if (_tasteProfile.InstrumentalOnly != value)
            {
                _tasteProfile.InstrumentalOnly = value;
                OnPropertyChanged();
                _log.AppendLine($"System: Instrumental-only mode {(value ? "enabled" : "disabled")}.");
            }
        }
    }

    public string WindowChipText => $"{PageWindowSize}p";

    public string TasteChipText => $"Taste: {PersonalizationStrength}";

    public bool IsTasteActive => PersonalizationStrength != PersonalizationStrength.Off;

    public string TasteSyncStatus => _tasteProfile.GetSyncStatusSummary();

    public bool IsAiModeEnabled
    {
        get => _aiCatalog.IsEnabled;
        set
        {
            if (_aiCatalog.IsEnabled != value)
            {
                _aiCatalog.IsEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AiModeChipText));
                _log.AppendLine($"System: Overdrive mode (AI-mode) {(value ? "enabled" : "disabled")} ({SelectedAiStyle.Label}).");
                if (value && IsReady)
                {
                    _ = WarmAiCatalogAsync();
                }
            }
        }
    }

    public void TriggerRescoreIfDocumentOpen()
    {
        if (IsReady && _readingContext.IsDocumentOpen)
        {
            _coordinator.TriggerManualScoreCurrentWindow();
        }
    }

    public AiStyleOption SelectedAiStyle
    {
        get => AvailableAiStyles.FirstOrDefault(o => o.Value == _aiCatalog.SelectedStyle) ?? AvailableAiStyles[0];
        set
        {
            if (value is not null && _aiCatalog.SelectedStyle != value.Value)
            {
                _aiCatalog.SelectedStyle = value.Value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AiModeChipText));
                _log.AppendLine($"System: AI-mode style set to {value.Label}.");
            }
        }
    }

    public void SetAiStyle(AiMusicStyle style)
    {
        _aiCatalog.SelectedStyle = style;
    }

    public string AiPlaylistUrls
    {
        get => _aiCatalog.CustomPlaylistsRaw;
        set
        {
            if (!string.Equals(_aiCatalog.CustomPlaylistsRaw, value?.Trim() ?? string.Empty, StringComparison.Ordinal))
            {
                _aiCatalog.CustomPlaylistsRaw = value ?? string.Empty;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AiPoolStatus));
            }
        }
    }

    public string AiModeChipText => _aiCatalog.GetChipLabel();

    public string AiPoolStatus => _aiCatalog.GetPoolStatusSummary();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            StatusText = "Starting agent...";
            _log.AppendLine("System: Starting the agent.");
            var agent = await _agentFactory(cancellationToken);
            agent.ToolCalled += toolName => _log.AppendLine($"Tool used: {toolName}");

            _agent = agent;
            OnPropertyChanged(nameof(IsReady));
            AsyncRelayCommand.RaiseCanExecuteChanged();
            StatusText = "Ready";

            _log.AppendLine($"System: Ready, using {agent.Description}.");
            _log.AppendLine();
            AppendChatMessage(ChatMessageRole.System, "Ready — open a PDF to score your reading, or ask me anything.");

            _coordinator.OnAgentReady();

            if (_aiCatalog.IsEnabled)
            {
                _ = WarmAiCatalogAsync();
            }
        }
        catch (Exception ex)
        {
            StatusText = "Init failed";
            ShowSystemError($"Could not initialize the agent. {ex.Message}");
        }
    }

    public void ShowSystemError(string message)
    {
        _log.AppendLine($"System Error: {message}");
        _log.AppendLine();
        AppendChatMessage(ChatMessageRole.Error, message);
    }

    public void Shutdown()
    {
        _feedbackMonitor?.Stop();
        _coordinator.Shutdown();
    }

    private void AppendChatMessage(ChatMessageRole role, string content, string? subtitle = null)
    {
        lock (_chatLock)
        {
            _chatMessages.Add(new ChatMessage(role, content, DateTime.Now, subtitle));
        }

        OnPropertyChanged(nameof(ChatMessages));
        OnPropertyChanged(nameof(HasChatMessages));
        ChatMessageAdded?.Invoke();
    }

    private Task SendTypedPromptAsync()
    {
        var prompt = PromptText;
        PromptText = string.Empty;
        return SendManualPromptAsync(prompt);
    }

    private async Task SendManualPromptAsync(string prompt)
    {
        prompt = prompt.Trim();
        if (prompt.Length == 0 || _agent is null)
        {
            return;
        }

        await _agentGate.WaitAsync();
        try
        {
            IsBusy = true;
            StatusText = "Thinking...";
            _log.AppendLine($"You: {prompt}");
            AppendChatMessage(ChatMessageRole.User, prompt);

            var answer = await _agent.SendAsync(prompt);
            _log.AppendLine($"Curator: {answer}");
            AppendChatMessage(ChatMessageRole.Assistant, answer, subtitle: "Curator");
        }
        catch (Exception ex)
        {
            _log.AppendLine($"Error: {ex.Message}");
            AppendChatMessage(ChatMessageRole.Error, ex.Message);
        }
        finally
        {
            _log.AppendLine();
            IsBusy = false;
            StatusText = "Ready";
            _agentGate.Release();
        }
    }

    private Task ClearTasteFeedbackAsync()
    {
        _feedbackMonitor?.ResetTracking();
        var (skipped, artists) = _tasteProfile.ClearSessionFeedback();

        string notice = skipped == 0 && artists == 0
            ? "No saved skips or feedback to clear."
            : $"Cleared {skipped} skipped track(s) and {artists} artist score(s).";

        _log.AppendLine($"System: {notice}");
        AppendChatMessage(ChatMessageRole.System, notice);
        return Task.CompletedTask;
    }

    private async Task ResyncSpotifyTasteAsync()
    {
        if (IsResyncingTaste)
        {
            return;
        }

        try
        {
            IsResyncingTaste = true;
            IsBusy = true;
            StatusText = "Syncing Spotify taste...";
            _log.AppendLine("System: Re-syncing Spotify taste profile...");

            bool refreshed = await _tasteProfile.RefreshIfStaleAsync(CancellationToken.None, force: true);
            string notice = refreshed
                ? "Spotify taste profile refreshed."
                : "Could not refresh Spotify taste profile — see Logs.";

            _log.AppendLine($"System: {notice}");
            AppendChatMessage(ChatMessageRole.System, notice);
        }
        catch (Exception ex)
        {
            _log.AppendLine($"System Error: Spotify taste re-sync failed. {ex.Message}");
            AppendChatMessage(ChatMessageRole.Error, $"Spotify taste re-sync failed. {ex.Message}");
        }
        finally
        {
            IsResyncingTaste = false;
            IsBusy = false;
            StatusText = IsReady ? "Ready" : StatusText;
            OnPropertyChanged(nameof(TasteSyncStatus));
        }
    }

    private async Task WarmAiCatalogAsync()
    {
        try
        {
            await _aiCatalog.EnsurePoolLoadedAsync(CancellationToken.None);
            OnPropertyChanged(nameof(AiPoolStatus));
        }
        catch (Exception ex)
        {
            _log.AppendLine($"System Warning: Failed to warm AI music catalog. {ex.Message}");
        }
    }

    private async Task RefreshAiCatalogAsync()
    {
        if (IsRefreshingAiPool)
        {
            return;
        }

        try
        {
            IsRefreshingAiPool = true;
            IsBusy = true;
            StatusText = "Refreshing AI pool...";
            _log.AppendLine("System: Refreshing verified AI music catalog from Spotify...");

            int count = await _aiCatalog.EnsurePoolLoadedAsync(CancellationToken.None, forceRefresh: true);
            string summary = _aiCatalog.GetPoolStatusSummary();
            string notice = count > 0
                ? $"Refreshed {summary}."
                : "No AI tracks loaded — check your Spotify connection or playlist URLs in Logs.";

            _log.AppendLine($"System: {notice}");
            AppendChatMessage(ChatMessageRole.System, notice);
        }
        catch (Exception ex)
        {
            _log.AppendLine($"System Error: AI catalog refresh failed. {ex.Message}");
            AppendChatMessage(ChatMessageRole.Error, $"AI catalog refresh failed. {ex.Message}");
        }
        finally
        {
            IsRefreshingAiPool = false;
            IsBusy = false;
            StatusText = IsReady ? "Ready" : StatusText;
            OnPropertyChanged(nameof(AiPoolStatus));
        }
    }

    private async Task RunAutoPromptAsync(
        string statusLabel,
        string bubbleSubtitle,
        string prompt,
        CancellationToken cancellationToken)
    {
        if (_agent is null)
        {
            return;
        }

        await _agentGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            IsBusy = true;
            StatusText = statusLabel;
            _log.AppendLine($"Auto: {statusLabel}");

            var answer = await _agent.SendAsync(prompt, cancellationToken);
            _log.AppendLine($"Curator ({bubbleSubtitle}): {answer}");
            _log.AppendLine();
            AppendChatMessage(ChatMessageRole.Assistant, answer, subtitle: bubbleSubtitle);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer navigation, PDF switch, or shutdown.
        }
        catch (Exception ex)
        {
            _log.AppendLine($"Auto-sync Error: {ex.Message}");
            _log.AppendLine();
            AppendChatMessage(ChatMessageRole.Error, ex.Message, subtitle: "Auto-sync error");
        }
        finally
        {
            IsBusy = false;
            StatusText = "Ready";
            _agentGate.Release();
        }
    }
}
