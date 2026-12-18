using CzytAI.Contracts.Music;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Core.Music;

/// <summary>
/// Polls playback state (when supported by the music provider) during active sessions to learn
/// implicit preferences: listening through a queued track strengthens the artist's score, while
/// manually skipping within 30 seconds demotes and excludes the track (ignoring app-initiated switches).
/// </summary>
public sealed class PlaybackFeedbackMonitor : IDisposable {
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan AppChangeGracePeriod = TimeSpan.FromSeconds(12);
    private const int EarlySkipMaxProgressMs = 30_000;
    private const int PositiveListenMinMs = 120_000;

    private readonly IPlaybackStateReader? _playbackReader;
    private readonly SoundtrackQueue _queue;
    private readonly UserTasteProfileService _tasteProfile;
    private readonly ILogger<PlaybackFeedbackMonitor> _logger;
    private readonly Lock _lock = new();

    private CancellationTokenSource? _cts;
    private DateTimeOffset _lastAppChangeUtc = DateTimeOffset.MinValue;
    private MusicTrack? _trackedTrack;
    private int _maxProgressMs;
    private bool _recordedPositive;
    private bool _recordedNegative;
    private bool _disposed;

    public PlaybackFeedbackMonitor(
        IPlaybackStateReader? playbackReader,
        SoundtrackQueue queue,
        UserTasteProfileService tasteProfile,
        ILogger<PlaybackFeedbackMonitor>? logger = null) {
        _playbackReader = playbackReader;
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
        _logger = logger ?? NullLogger<PlaybackFeedbackMonitor>.Instance;

        _queue.Changed += OnQueueChanged;
    }

    public void Start() {
        if (_playbackReader is null) {
            return;
        }

        lock (_lock) {
            if (_disposed || _cts is not null) {
                return;
            }

            _cts = new CancellationTokenSource();
            _ = PollLoopAsync(_cts.Token);
        }
    }

    public void Stop() {
        CancellationTokenSource? toCancel;
        lock (_lock) {
            toCancel = _cts;
            _cts = null;
        }

        toCancel?.Cancel();
        toCancel?.Dispose();
    }

    public void ResetTracking() => ClearTrackingState();

    public void Dispose() {
        lock (_lock) {
            if (_disposed) {
                return;
            }

            _disposed = true;
        }

        _queue.Changed -= OnQueueChanged;
        Stop();
    }

    private void OnQueueChanged() {
        lock (_lock) {
            _lastAppChangeUtc = DateTimeOffset.UtcNow;
        }
    }

    private async Task PollLoopAsync(CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            try {
                await Task.Delay(PollInterval, ct);
                await PollOnceAsync(ct);
            }
            catch (OperationCanceledException) {
                break;
            }
            catch (Exception ex) {
                _logger.LogDebug(ex, "Playback feedback monitor tick failed.");
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct) {
        if (_playbackReader is null) {
            return;
        }

        IReadOnlyList<QueuedTrackItem> queueItems = _queue.GetItems();
        if (queueItems.Count == 0) {
            ClearTrackingState();
            return;
        }

        PlaybackSnapshot? snapshot = await _playbackReader.GetCurrentPlaybackAsync(ct);
        if (snapshot is null || (string.IsNullOrWhiteSpace(snapshot.QualifiedId) && string.IsNullOrWhiteSpace(snapshot.NativeId))) {
            return;
        }

        MusicTrack? queuedMatch = queueItems
            .FirstOrDefault(item => MatchesSnapshot(item.Track, snapshot))
            ?.Track;

        MusicTrack? skippedTrackToRecord = null;
        MusicTrack? positiveTrackToRecord = null;

        lock (_lock) {
            bool outsideGracePeriod = DateTimeOffset.UtcNow - _lastAppChangeUtc > AppChangeGracePeriod;

            if (queuedMatch is not null) {
                if (_trackedTrack is null || !string.Equals(_trackedTrack.QualifiedId, queuedMatch.QualifiedId, StringComparison.Ordinal)) {
                    if (_trackedTrack is not null
                        && _maxProgressMs < EarlySkipMaxProgressMs
                        && !_recordedPositive
                        && !_recordedNegative
                        && outsideGracePeriod) {
                        skippedTrackToRecord = _trackedTrack;
                    }

                    _trackedTrack = queuedMatch;
                    _maxProgressMs = Math.Max(0, snapshot.ProgressMs);
                    _recordedPositive = false;
                    _recordedNegative = false;
                }
                else {
                    _maxProgressMs = Math.Max(_maxProgressMs, snapshot.ProgressMs);
                }

                if (!_recordedPositive
                    && snapshot.DurationMs >= EarlySkipMaxProgressMs
                    && (_maxProgressMs >= snapshot.DurationMs * 0.70 || _maxProgressMs >= PositiveListenMinMs)) {
                    _recordedPositive = true;
                    positiveTrackToRecord = _trackedTrack;
                }
            }
            else if (_trackedTrack is not null) {
                if (_maxProgressMs < EarlySkipMaxProgressMs
                    && !_recordedPositive
                    && !_recordedNegative
                    && outsideGracePeriod) {
                    _recordedNegative = true;
                    skippedTrackToRecord = _trackedTrack;
                }

                _trackedTrack = null;
                _maxProgressMs = 0;
                _recordedPositive = false;
                _recordedNegative = false;
            }
        }

        if (skippedTrackToRecord is not null) {
            _tasteProfile.RecordEarlySkip(skippedTrackToRecord);
            _logger.LogInformation(
                "Playback feedback: early skip detected for {Track} — adjusting taste profile.",
                skippedTrackToRecord.Label);
        }

        if (positiveTrackToRecord is not null) {
            _tasteProfile.RecordPositiveListen(positiveTrackToRecord);
            _logger.LogInformation(
                "Playback feedback: positive listen for {Track}.",
                positiveTrackToRecord.Label);
        }
    }

    private static bool MatchesSnapshot(MusicTrack track, PlaybackSnapshot snapshot) {
        if (!string.IsNullOrWhiteSpace(snapshot.QualifiedId)
            && string.Equals(track.QualifiedId, snapshot.QualifiedId, StringComparison.Ordinal)) {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.NativeId)) {
            string snapshotNative = MusicTrack.StripProviderPrefix(snapshot.NativeId);
            string trackNative = MusicTrack.StripProviderPrefix(track.NativeId);
            if (snapshotNative.Length > 0 && string.Equals(trackNative, snapshotNative, StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }

    private void ClearTrackingState() {
        lock (_lock) {
            _trackedTrack = null;
            _maxProgressMs = 0;
            _recordedPositive = false;
            _recordedNegative = false;
        }
    }
}
