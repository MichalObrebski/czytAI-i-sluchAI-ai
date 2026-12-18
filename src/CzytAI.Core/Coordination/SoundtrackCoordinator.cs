using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Music;
using CzytAI.Core.Music;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Core.Coordination;

/// <summary>
/// Coordinates automatic, debounced soundtrack scoring and lookahead queueing whenever the connected
/// <see cref="ISoundtrackEnvironment"/> signals context changes or resets.
/// </summary>
public sealed class SoundtrackCoordinator : IDisposable {
    private static readonly TimeSpan DefaultReadySyncDebounce = TimeSpan.FromMilliseconds(500);

    private readonly ISoundtrackEnvironment _environment;
    private readonly IMusicPlayer _player;
    private readonly SoundtrackQueue _queue;
    private readonly ILogger<SoundtrackCoordinator> _logger;
    private readonly Lock _lock = new();
    private readonly HashSet<CancellationTokenSource> _activeRuns = [];

    private Func<string, string, string, CancellationToken, Task>? _runPromptAsync;
    private Action<string>? _logInfo;
    private Action<string>? _notifyChatSystem;
    private CancellationTokenSource? _debounceCts;
    private EnvironmentSignal? _pendingSignal;
    private bool _isAutoSyncEnabled = true;
    private bool _isAgentReady;
    private bool _disposed;

    public SoundtrackCoordinator(
        ISoundtrackEnvironment environment,
        IMusicPlayer player,
        SoundtrackQueue queue,
        ILogger<SoundtrackCoordinator>? logger = null) {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _logger = logger ?? NullLogger<SoundtrackCoordinator>.Instance;

        _environment.ContextChanged += OnContextChanged;
        _environment.ContextReset += OnContextReset;
    }

    public event Action? AutoSyncChanged;

    public bool IsAutoSyncEnabled {
        get { lock (_lock) return _isAutoSyncEnabled; }
        set {
            bool changed;
            CancellationTokenSource? debounceToCancel = null;
            lock (_lock) {
                changed = _isAutoSyncEnabled != value;
                _isAutoSyncEnabled = value;
                if (!value) {
                    debounceToCancel = _debounceCts;
                    _debounceCts = null;
                }
            }

            debounceToCancel?.Cancel();
            debounceToCancel?.Dispose();

            if (changed) {
                AutoSyncChanged?.Invoke();
            }
        }
    }

    public void AttachCallbacks(
        Func<string, string, string, CancellationToken, Task> runPromptAsync,
        Action<string> logInfo,
        Action<string>? notifyChatSystem = null) {
        lock (_lock) {
            _runPromptAsync = runPromptAsync ?? throw new ArgumentNullException(nameof(runPromptAsync));
            _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
            _notifyChatSystem = notifyChatSystem;
        }
    }

    public void OnAgentReady() {
        EnvironmentSignal? pending;
        bool autoSync;
        lock (_lock) {
            _isAgentReady = true;
            pending = _pendingSignal;
            autoSync = _isAutoSyncEnabled;
        }

        if (autoSync && pending is not null) {
            ScheduleDebounced(pending);
        }
        else if (autoSync && _environment.IsConnected && _environment.HasActiveContext) {
            ScheduleDebounced(new EnvironmentSignal(
                _environment.EnvironmentId ?? "env",
                "current",
                StartsNewContext: true,
                IsExplicitJump: false,
                DebounceMs: (int)DefaultReadySyncDebounce.TotalMilliseconds,
                FreshStartReason: "Connected to active environment"));
        }
    }

    public void TriggerManualScoreCurrentWindow() {
        if (!_environment.IsConnected || !_environment.HasActiveContext) {
            Action<string>? log;
            lock (_lock) { log = _logInfo; }
            log?.Invoke("System: Connect an environment with active content first to score it.");
            return;
        }

        CancellationTokenSource? debounceToCancel;
        lock (_lock) {
            if (_disposed || !_isAgentReady) {
                return;
            }

            debounceToCancel = _debounceCts;
            _debounceCts = null;
            _pendingSignal = null;
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();

        var signal = new EnvironmentSignal(
            _environment.EnvironmentId ?? "env",
            "current",
            StartsNewContext: true,
            IsExplicitJump: false,
            DebounceMs: 0,
            FreshStartReason: "Manual re-score");

        _ = ProcessSignalAsync(signal, forceFreshStart: true, explicitReason: "Manual re-score");
    }

    public void Shutdown() {
        CancellationTokenSource? debounceToCancel;
        List<CancellationTokenSource> runsToCancel;
        lock (_lock) {
            if (_disposed) {
                return;
            }

            _disposed = true;
            _pendingSignal = null;
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            runsToCancel = TakeActiveRunsLocked();
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();
        CancelRuns(runsToCancel);
    }

    public void Dispose() {
        _environment.ContextChanged -= OnContextChanged;
        _environment.ContextReset -= OnContextReset;
        Shutdown();
    }

    private void OnContextReset() {
        CancellationTokenSource? debounceToCancel;
        List<CancellationTokenSource> runsToCancel;
        Action<string>? log;

        lock (_lock) {
            if (_disposed) {
                return;
            }

            debounceToCancel = _debounceCts;
            _debounceCts = null;
            runsToCancel = TakeActiveRunsLocked();
            _pendingSignal = null;
            log = _logInfo;
        }

        debounceToCancel?.Cancel();
        debounceToCancel?.Dispose();
        CancelRuns(runsToCancel);

        if (_queue.Clear()) {
            log?.Invoke("System: Context reset — cleared soundtrack queue.");
        }

        _ = FlushMusicQueueSafeAsync();
    }

    private void OnContextChanged(EnvironmentSignal signal) {
        EnvironmentSignal? toSchedule = null;
        bool shouldResetQueue = false;
        List<CancellationTokenSource> runsToCancel = [];
        Action<string>? log;

        lock (_lock) {
            if (_disposed) {
                return;
            }

            log = _logInfo;

            if (signal.StartsNewContext) {
                runsToCancel = TakeActiveRunsLocked();
                shouldResetQueue = _isAutoSyncEnabled || !signal.IsExplicitJump;
            }

            bool samePendingSource = _pendingSignal is not null
                && string.Equals(_pendingSignal.SourceId, signal.SourceId, StringComparison.OrdinalIgnoreCase);
            bool preserveNewContext = samePendingSource && _pendingSignal!.StartsNewContext;
            bool preserveJump = samePendingSource && _pendingSignal!.IsExplicitJump;
            string? preservedReason = signal.FreshStartReason
                ?? (samePendingSource ? _pendingSignal!.FreshStartReason : null);

            _pendingSignal = signal with {
                StartsNewContext = signal.StartsNewContext || preserveNewContext,
                IsExplicitJump = signal.IsExplicitJump || preserveJump,
                FreshStartReason = preservedReason
            };

            if (_isAgentReady && _isAutoSyncEnabled) {
                toSchedule = _pendingSignal;
            }
        }

        CancelRuns(runsToCancel);

        if (shouldResetQueue) {
            if (_queue.Clear()) {
                log?.Invoke(signal.IsExplicitJump
                    ? $"System: Jumped to {signal.LocationLabel} — cleared soundtrack queue."
                    : "System: Context changed — cleared soundtrack queue.");
            }

            _ = FlushMusicQueueSafeAsync();
        }

        if (toSchedule is not null) {
            ScheduleDebounced(toSchedule);
        }
    }

    private void ScheduleDebounced(EnvironmentSignal signal) {
        CancellationTokenSource? previous;
        CancellationTokenSource next;
        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Max(0, signal.DebounceMs));

        lock (_lock) {
            if (_disposed) {
                return;
            }

            previous = _debounceCts;
            next = new CancellationTokenSource();
            _debounceCts = next;
        }

        previous?.Cancel();
        previous?.Dispose();

        _ = RunDebouncedAsync(signal, delay, next.Token);
    }

    private async Task RunDebouncedAsync(EnvironmentSignal signal, TimeSpan delay, CancellationToken ct) {
        try {
            if (delay > TimeSpan.Zero) {
                await Task.Delay(delay, ct);
            }
        }
        catch (OperationCanceledException) {
            return;
        }

        await ProcessSignalAsync(signal, forceFreshStart: signal.StartsNewContext, explicitReason: signal.FreshStartReason);
    }

    private async Task ProcessSignalAsync(
        EnvironmentSignal signal,
        bool forceFreshStart,
        string? explicitReason = null) {
        try {
            await ProcessSignalCoreAsync(signal, forceFreshStart, explicitReason);
        }
        catch (OperationCanceledException) {
            // Superseded by a newer signal, context reset, or shutdown.
        }
        catch (Exception ex) {
            _logger.LogError(ex, "Soundtrack sync failed for {Location}.", signal.LocationLabel);

            Action<string>? notifyChat;
            lock (_lock) { notifyChat = _notifyChatSystem; }
            notifyChat?.Invoke($"Soundtrack sync failed for {signal.LocationLabel}: {ex.Message}");
        }
    }

    private async Task ProcessSignalCoreAsync(
        EnvironmentSignal signal,
        bool forceFreshStart,
        string? explicitReason) {
        Func<string, string, string, CancellationToken, Task>? runner;
        Action<string>? log;
        Action<string>? notifyChat;
        CancellationTokenSource runCts;
        List<CancellationTokenSource> previousRuns = [];

        lock (_lock) {
            if (_disposed || !_isAgentReady || (!forceFreshStart && !_isAutoSyncEnabled)) {
                return;
            }

            _pendingSignal = null;
            runner = _runPromptAsync;
            log = _logInfo;
            notifyChat = _notifyChatSystem;
            if (runner is null) {
                return;
            }

            if (forceFreshStart) {
                previousRuns = TakeActiveRunsLocked();
            }

            runCts = new CancellationTokenSource();
            _activeRuns.Add(runCts);
        }

        CancelRuns(previousRuns);
        CancellationToken ct = runCts.Token;

        try {
            EnvironmentUpdate? update = await _environment.PrepareUpdateAsync(forceFreshStart, explicitReason, ct);
            if (update is null || update.Kind == EnvironmentUpdateKind.None) {
                return;
            }

            if (update.Kind == EnvironmentUpdateKind.FreshStart) {
                if (!forceFreshStart) {
                    List<CancellationTokenSource> otherRuns;
                    lock (_lock) {
                        otherRuns = [.. _activeRuns.Where(r => !ReferenceEquals(r, runCts))];
                        foreach (CancellationTokenSource r in otherRuns) {
                            _activeRuns.Remove(r);
                        }
                    }

                    CancelRuns(otherRuns);
                }

                if (_queue.Clear() && update.IsJump) {
                    log?.Invoke($"System: Jumped to {update.CurrentLocationLabel} — cleared soundtrack queue.");
                }

                await FlushMusicQueueSafeAsync(ct);

                if (!update.HasReadableContent) {
                    string notice = update.EmptyContentNotice
                        ?? $"No selectable text found in {update.WindowLabel}; skipping soundtrack sync.";
                    log?.Invoke($"System: {notice}");
                    notifyChat?.Invoke(notice);
                    return;
                }

                string status = $"Scoring {update.WindowLabel}...";
                string bubbleSubtitle = string.Equals(explicitReason, "Manual re-score", StringComparison.Ordinal)
                    ? $"Score Now • {update.WindowLabel}"
                    : $"Auto • {update.WindowLabel}";
                string prompt = SoundtrackPromptBuilder.BuildFreshStartPrompt(update);
                await runner(status, bubbleSubtitle, prompt, ct);
            }
            else {
                if (!update.HasReadableContent || string.IsNullOrWhiteSpace(update.ContentText)) {
                    return;
                }

                string label = string.IsNullOrWhiteSpace(update.NewSegmentLabel)
                    ? update.WindowLabel
                    : update.NewSegmentLabel;
                string status = $"Checking {label}...";
                string bubbleSubtitle = $"Auto • {label}";
                string prompt = SoundtrackPromptBuilder.BuildIncrementalPrompt(update);
                await runner(status, bubbleSubtitle, prompt, ct);
            }
        }
        finally {
            FinishRun(runCts);
        }
    }

    private List<CancellationTokenSource> TakeActiveRunsLocked() {
        List<CancellationTokenSource> runs = [.. _activeRuns];
        _activeRuns.Clear();
        return runs;
    }

    private static void CancelRuns(List<CancellationTokenSource> runs) {
        foreach (CancellationTokenSource run in runs) {
            run.Cancel();
            run.Dispose();
        }
    }

    private void FinishRun(CancellationTokenSource run) {
        bool owned;
        lock (_lock) {
            owned = _activeRuns.Remove(run);
        }

        if (owned) {
            run.Dispose();
        }
    }

    private async Task FlushMusicQueueSafeAsync(CancellationToken ct = default) {
        try {
            await _player.ClearQueueAsync(ct);
        }
        catch (OperationCanceledException) {
            // Expected when superseded or shutting down.
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Failed to flush playback queue.");
        }
    }
}
