using System.Windows;

using CzytAI.AgentApp.Models;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Music;
using CzytAI.Core.Agents;
using CzytAI.Core.Coordination;
using CzytAI.Core.Music;
using CzytAI.Ui.Shared.Mvvm;

namespace CzytAI.AgentApp.ViewModels;

/// <summary>
/// State and actions for the standalone AI soundtrack companion: structured chat messages,
/// technical logs, prompt input, live queue mirror, environment connection status, and serialized agent calls.
/// </summary>
public sealed class MainViewModel : ObservableObject {
    public sealed record AiStyleOption(AiMusicStyle Value, string Label) {
        public override string ToString() => Label;
    }

    private readonly ConversationLog _log;
    private readonly SoundtrackQueue _queue;
    private readonly ISoundtrackEnvironment _environment;
    private readonly SoundtrackCoordinator _coordinator;
    private readonly IMusicProvider _musicProvider;
    private readonly IMusicPlayer _musicPlayer;
    private readonly UserTasteProfileService _tasteProfile;
    private readonly AiMusicCatalogService _aiCatalog;
    private readonly Func<CancellationToken, Task<Agent>> _agentFactory;
    private readonly PlaybackFeedbackMonitor? _feedbackMonitor;
    private readonly SemaphoreSlim _agentGate = new(1, 1);
    private readonly Lock _chatLock = new();
    private readonly List<ChatMessage> _chatMessages = [];

    private Agent? _agent;
    private bool _isDisposed;

    public MainViewModel(
        ConversationLog log,
        SoundtrackQueue queue,
        ISoundtrackEnvironment environment,
        SoundtrackCoordinator coordinator,
        IMusicProvider musicProvider,
        IMusicPlayer musicPlayer,
        UserTasteProfileService tasteProfile,
        AiMusicCatalogService aiCatalog,
        Func<CancellationToken, Task<Agent>> agentFactory,
        PlaybackFeedbackMonitor? feedbackMonitor = null) {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _musicProvider = musicProvider ?? throw new ArgumentNullException(nameof(musicProvider));
        _musicPlayer = musicPlayer ?? throw new ArgumentNullException(nameof(musicPlayer));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
        _aiCatalog = aiCatalog ?? throw new ArgumentNullException(nameof(aiCatalog));
        _agentFactory = agentFactory ?? throw new ArgumentNullException(nameof(agentFactory));
        _feedbackMonitor = feedbackMonitor;

        _log.Changed += () => OnPropertyChanged(nameof(LogsText));
        _queue.Changed += () => {
            OnPropertyChanged(nameof(QueueItems));
            OnPropertyChanged(nameof(HasQueueItems));
            OnPropertyChanged(nameof(QueueCount));
        };

        _environment.StateChanged += OnEnvironmentStateChanged;
        _environment.ContextChanged += OnEnvironmentContextChanged;
        _environment.ContextReset += OnEnvironmentContextReset;

        _coordinator.AutoSyncChanged += () => OnPropertyChanged(nameof(IsAutoSyncEnabled));
        _tasteProfile.StrengthChanged += () => {
            OnPropertyChanged(nameof(PersonalizationStrength));
            OnPropertyChanged(nameof(TasteChipText));
            OnPropertyChanged(nameof(IsTasteActive));
        };
        _tasteProfile.InstrumentalOnlyChanged += () => OnPropertyChanged(nameof(IsInstrumentalOnly));
        _tasteProfile.ProfileUpdated += () => OnPropertyChanged(nameof(TasteSyncStatus));
        _aiCatalog.StateChanged += () => {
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
            () => {
                _coordinator.TriggerManualScoreCurrentWindow();
                return Task.CompletedTask;
            },
            () => IsReady && IsEnvironmentConnected && HasActiveEnvironmentContext);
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

    public IReadOnlyList<PersonalizationStrength> AvailablePersonalizationStrengths { get; } =
    [
        PersonalizationStrength.Off,
        PersonalizationStrength.Subtle,
        PersonalizationStrength.Balanced,
        PersonalizationStrength.Strong
    ];

    public IReadOnlyList<AiStyleOption> AvailableAiStyles { get; } =
        [.. Enum.GetValues<AiMusicStyle>().Select(style => new AiStyleOption(style, AiMusicCatalogService.GetStyleDisplayName(style)))];

    public string MusicProviderName => _musicProvider.DisplayName;

    public bool IsEnvironmentConnected => _environment.IsConnected;

    public bool HasActiveEnvironmentContext => _environment.IsConnected && _environment.HasActiveContext;

    public string EnvironmentStatusText {
        get {
            if (!_environment.IsConnected) {
                return "Waiting for environment...";
            }

            string name = !string.IsNullOrWhiteSpace(_environment.DisplayName)
                ? _environment.DisplayName!
                : (_environment.EnvironmentId ?? "Environment");
            return $"Connected: {name}";
        }
    }

    public string LogsText => _log.Text;

    public IReadOnlyList<ChatMessage> ChatMessages {
        get {
            lock (_chatLock) {
                return [.. _chatMessages];
            }
        }
    }

    public bool HasChatMessages {
        get {
            lock (_chatLock) {
                return _chatMessages.Count > 0;
            }
        }
    }

    public IReadOnlyList<QueuedTrackItem> QueueItems => _queue.GetItems();

    public bool HasQueueItems => QueueItems.Count > 0;

    public int QueueCount => QueueItems.Count;

    public bool IsSettingsOpen {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsQueueExpanded {
        get;
        set => SetProperty(ref field, value);
    } = true;

    public bool IsAlwaysOnTop {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsBusy {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsResyncingTaste {
        get;
        private set {
            if (SetProperty(ref field, value)) {
                RaiseCanExecuteOnUiThread();
            }
        }
    }

    public bool IsRefreshingAiPool {
        get;
        private set {
            if (SetProperty(ref field, value)) {
                RaiseCanExecuteOnUiThread();
            }
        }
    }

    public string PromptText {
        get;
        set => SetProperty(ref field, value);
    } = string.Empty;

    public string StatusText {
        get;
        private set => SetProperty(ref field, value);
    } = "Starting...";

    public bool IsReady => _agent is not null;

    public bool IsAutoSyncEnabled {
        get => _coordinator.IsAutoSyncEnabled;
        set {
            if (_coordinator.IsAutoSyncEnabled != value) {
                _coordinator.IsAutoSyncEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public PersonalizationStrength PersonalizationStrength {
        get => _tasteProfile.Strength;
        set {
            if (_tasteProfile.Strength != value) {
                _tasteProfile.Strength = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TasteChipText));
                OnPropertyChanged(nameof(IsTasteActive));
                _log.AppendLine($"System: Personalization strength set to {value}.");
            }
        }
    }

    public bool IsInstrumentalOnly {
        get => _tasteProfile.InstrumentalOnly;
        set {
            if (_tasteProfile.InstrumentalOnly != value) {
                _tasteProfile.InstrumentalOnly = value;
                OnPropertyChanged();
                _log.AppendLine($"System: Instrumental-only mode {(value ? "enabled" : "disabled")}.");
            }
        }
    }

    public string TasteChipText => $"Taste: {PersonalizationStrength}";

    public bool IsTasteActive => PersonalizationStrength != PersonalizationStrength.Off;

    public string TasteSyncStatus => _tasteProfile.GetSyncStatusSummary();

    public bool IsAiModeEnabled {
        get => _aiCatalog.IsEnabled;
        set {
            if (_aiCatalog.IsEnabled != value) {
                _aiCatalog.IsEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AiModeChipText));
                _log.AppendLine($"System: Overdrive mode (AI-mode) {(value ? "enabled" : "disabled")} ({SelectedAiStyle.Label}).");
                if (value && IsReady) {
                    _ = WarmAiCatalogAsync();
                }
            }
        }
    }

    public void TriggerRescoreIfEnvironmentReady() {
        if (IsReady && _environment.IsConnected && _environment.HasActiveContext) {
            _coordinator.TriggerManualScoreCurrentWindow();
        }
    }

    public AiStyleOption SelectedAiStyle {
        get => AvailableAiStyles.FirstOrDefault(o => o.Value == _aiCatalog.SelectedStyle) ?? AvailableAiStyles[0];
        set {
            if (value is not null && _aiCatalog.SelectedStyle != value.Value) {
                _aiCatalog.SelectedStyle = value.Value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AiModeChipText));
                _log.AppendLine($"System: AI-mode style set to {value.Label}.");
            }
        }
    }

    public void SetAiStyle(AiMusicStyle style) {
        _aiCatalog.SelectedStyle = style;
    }

    public string AiPlaylistUrls {
        get => _aiCatalog.CustomPlaylistsRaw;
        set {
            if (!string.Equals(_aiCatalog.CustomPlaylistsRaw, value?.Trim() ?? string.Empty, StringComparison.Ordinal)) {
                _aiCatalog.CustomPlaylistsRaw = value ?? string.Empty;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AiPoolStatus));
            }
        }
    }

    public string AiModeChipText => _aiCatalog.GetChipLabel();

    public string AiPoolStatus => _aiCatalog.GetPoolStatusSummary();

    public async Task InitializeAsync(CancellationToken cancellationToken = default) {
        try {
            StatusText = "Starting agent...";
            _log.AppendLine("System: Starting the agent.");
            Agent agent = await _agentFactory(cancellationToken);
            agent.ToolCalled += toolName => _log.AppendLine($"Tool used: {toolName}");

            _agent = agent;
            OnPropertyChanged(nameof(IsReady));
            RaiseCanExecuteOnUiThread();
            StatusText = "Ready";

            _log.AppendLine($"System: Ready, using {agent.Description} ({_musicProvider.DisplayName}).");
            _log.AppendLine();
            AppendChatMessage(
                ChatMessageRole.System,
                $"Ready ({_musicProvider.DisplayName}) — connect an environment to auto-score, or ask me anything.");

            _coordinator.OnAgentReady();

            if (_aiCatalog.IsEnabled) {
                _ = WarmAiCatalogAsync();
            }
        }
        catch (Exception ex) {
            StatusText = "Init failed";
            ShowSystemError($"Could not initialize the agent. {ex.Message}");
        }
    }

    public void ShowSystemError(string message) {
        _log.AppendLine($"System Error: {message}");
        _log.AppendLine();
        AppendChatMessage(ChatMessageRole.Error, message);
    }

    public void Shutdown() {
        if (_isDisposed) {
            return;
        }

        _isDisposed = true;
        _environment.StateChanged -= OnEnvironmentStateChanged;
        _environment.ContextChanged -= OnEnvironmentContextChanged;
        _environment.ContextReset -= OnEnvironmentContextReset;

        _feedbackMonitor?.Stop();
        _coordinator.Shutdown();
    }

    private void OnEnvironmentStateChanged() {
        OnPropertyChanged(nameof(IsEnvironmentConnected));
        OnPropertyChanged(nameof(HasActiveEnvironmentContext));
        OnPropertyChanged(nameof(EnvironmentStatusText));
        RaiseCanExecuteOnUiThread();
    }

    private void OnEnvironmentContextChanged(EnvironmentSignal _) {
        OnPropertyChanged(nameof(HasActiveEnvironmentContext));
        RaiseCanExecuteOnUiThread();
    }

    private void OnEnvironmentContextReset() {
        OnPropertyChanged(nameof(HasActiveEnvironmentContext));
        RaiseCanExecuteOnUiThread();
    }

    private static void RaiseCanExecuteOnUiThread() {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) {
            AsyncRelayCommand.RaiseCanExecuteChanged();
        }
        else {
            _ = dispatcher.BeginInvoke(AsyncRelayCommand.RaiseCanExecuteChanged);
        }
    }

    private void AppendChatMessage(ChatMessageRole role, string content, string? subtitle = null) {
        lock (_chatLock) {
            _chatMessages.Add(new ChatMessage(role, content, DateTime.Now, subtitle));
        }

        OnPropertyChanged(nameof(ChatMessages));
        OnPropertyChanged(nameof(HasChatMessages));
        ChatMessageAdded?.Invoke();
    }

    private Task SendTypedPromptAsync() {
        string prompt = PromptText;
        PromptText = string.Empty;
        return SendManualPromptAsync(prompt);
    }

    private async Task SendManualPromptAsync(string prompt) {
        prompt = prompt.Trim();
        if (prompt.Length == 0 || _agent is null) {
            return;
        }

        await _agentGate.WaitAsync();
        try {
            IsBusy = true;
            StatusText = "Thinking...";
            _log.AppendLine($"You: {prompt}");
            AppendChatMessage(ChatMessageRole.User, prompt);

            string answer = await _agent.SendAsync(prompt);
            _log.AppendLine($"Curator: {answer}");
            AppendChatMessage(ChatMessageRole.Assistant, answer, subtitle: "Curator");
        }
        catch (Exception ex) {
            _log.AppendLine($"Error: {ex.Message}");
            AppendChatMessage(ChatMessageRole.Error, ex.Message);
        }
        finally {
            _log.AppendLine();
            IsBusy = false;
            StatusText = "Ready";
            _agentGate.Release();
        }
    }

    private Task ClearTasteFeedbackAsync() {
        _feedbackMonitor?.ResetTracking();
        var (skipped, artists) = _tasteProfile.ClearSessionFeedback();

        string notice = skipped == 0 && artists == 0
            ? "No saved skips or feedback to clear."
            : $"Cleared {skipped} skipped track(s) and {artists} artist score(s).";

        _log.AppendLine($"System: {notice}");
        AppendChatMessage(ChatMessageRole.System, notice);
        return Task.CompletedTask;
    }

    private async Task ResyncSpotifyTasteAsync() {
        if (IsResyncingTaste) {
            return;
        }

        try {
            IsResyncingTaste = true;
            IsBusy = true;
            StatusText = $"Syncing {_musicProvider.DisplayName} taste...";
            _log.AppendLine($"System: Re-syncing {_musicProvider.DisplayName} taste profile...");

            bool refreshed = await _tasteProfile.RefreshIfStaleAsync(CancellationToken.None, force: true);
            string notice = refreshed
                ? $"{_musicProvider.DisplayName} taste profile refreshed."
                : $"Could not refresh {_musicProvider.DisplayName} taste profile — see Logs.";

            _log.AppendLine($"System: {notice}");
            AppendChatMessage(ChatMessageRole.System, notice);
        }
        catch (Exception ex) {
            _log.AppendLine($"System Error: {_musicProvider.DisplayName} taste re-sync failed. {ex.Message}");
            AppendChatMessage(ChatMessageRole.Error, $"{_musicProvider.DisplayName} taste re-sync failed. {ex.Message}");
        }
        finally {
            IsResyncingTaste = false;
            IsBusy = false;
            StatusText = IsReady ? "Ready" : StatusText;
            OnPropertyChanged(nameof(TasteSyncStatus));
        }
    }

    private async Task WarmAiCatalogAsync() {
        try {
            await _aiCatalog.EnsurePoolLoadedAsync(CancellationToken.None);
            OnPropertyChanged(nameof(AiPoolStatus));
        }
        catch (Exception ex) {
            _log.AppendLine($"System Warning: Failed to warm AI music catalog. {ex.Message}");
        }
    }

    private async Task RefreshAiCatalogAsync() {
        if (IsRefreshingAiPool) {
            return;
        }

        try {
            IsRefreshingAiPool = true;
            IsBusy = true;
            StatusText = "Refreshing AI pool...";
            _log.AppendLine($"System: Refreshing verified AI music catalog from {_musicProvider.DisplayName}...");

            int count = await _aiCatalog.EnsurePoolLoadedAsync(CancellationToken.None, forceRefresh: true);
            string summary = _aiCatalog.GetPoolStatusSummary();
            string notice = count > 0
                ? $"Refreshed {summary}."
                : $"No AI tracks loaded — check your {_musicProvider.DisplayName} connection or playlist URLs in Logs.";

            _log.AppendLine($"System: {notice}");
            AppendChatMessage(ChatMessageRole.System, notice);
        }
        catch (Exception ex) {
            _log.AppendLine($"System Error: AI catalog refresh failed. {ex.Message}");
            AppendChatMessage(ChatMessageRole.Error, $"AI catalog refresh failed. {ex.Message}");
        }
        finally {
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
        CancellationToken cancellationToken) {
        if (_agent is null) {
            return;
        }

        await _agentGate.WaitAsync(cancellationToken);
        try {
            cancellationToken.ThrowIfCancellationRequested();
            IsBusy = true;
            StatusText = statusLabel;
            _log.AppendLine($"Auto: {statusLabel}");

            string answer = await _agent.SendAsync(prompt, cancellationToken);
            _log.AppendLine($"Curator ({bubbleSubtitle}): {answer}");
            _log.AppendLine();
            AppendChatMessage(ChatMessageRole.Assistant, answer, subtitle: bubbleSubtitle);
        }
        catch (OperationCanceledException) {
            // Superseded by a newer navigation, context switch, or shutdown.
        }
        catch (Exception ex) {
            _log.AppendLine($"Auto-sync Error: {ex.Message}");
            _log.AppendLine();
            AppendChatMessage(ChatMessageRole.Error, ex.Message, subtitle: "Auto-sync error");
        }
        finally {
            IsBusy = false;
            StatusText = "Ready";
            _agentGate.Release();
        }
    }
}
