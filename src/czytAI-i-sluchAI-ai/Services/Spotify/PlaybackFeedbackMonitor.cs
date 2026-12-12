using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Polls Spotify playback during active reading sessions to learn implicit preferences:
/// listening through a queued track strengthens the artist's reading score, while manually
/// skipping within 30 seconds demotes and excludes the track (ignoring app-initiated switches).
/// </summary>
public sealed class PlaybackFeedbackMonitor : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan AppChangeGracePeriod = TimeSpan.FromSeconds(12);
    private const int EarlySkipMaxProgressMs = 30_000;
    private const int PositiveListenMinMs = 120_000;

    private readonly SpotifyWebApiClient _spotify;
    private readonly SoundtrackQueue _queue;
    private readonly UserTasteProfileService _tasteProfile;
    private readonly ILogger<PlaybackFeedbackMonitor> _logger;
    private readonly object _lock = new();

    private CancellationTokenSource? _cts;
    private DateTimeOffset _lastAppChangeUtc = DateTimeOffset.MinValue;
    private SpotifyTrack? _trackedTrack;
    private int _maxProgressMs;
    private bool _recordedPositive;
    private bool _recordedNegative;
    private bool _disposed;

    public PlaybackFeedbackMonitor(
        SpotifyWebApiClient spotify,
        SoundtrackQueue queue,
        UserTasteProfileService tasteProfile,
        ILogger<PlaybackFeedbackMonitor>? logger = null)
    {
        _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
        _logger = logger ?? NullLogger<PlaybackFeedbackMonitor>.Instance;

        _queue.Changed += OnQueueChanged;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _cts is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            _ = PollLoopAsync(_cts.Token);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? toCancel;
        lock (_lock)
        {
            toCancel = _cts;
            _cts = null;
        }

        toCancel?.Cancel();
        toCancel?.Dispose();
    }

    public void ResetTracking() => ClearTrackingState();

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _queue.Changed -= OnQueueChanged;
        Stop();
    }

    private void OnQueueChanged()
    {
        lock (_lock)
        {
            _lastAppChangeUtc = DateTimeOffset.UtcNow;
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, ct);
                await PollOnceAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Spotify feedback monitor tick failed.");
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        IReadOnlyList<QueuedTrackItem> queueItems = _queue.GetItems();
        if (queueItems.Count == 0)
        {
            ClearTrackingState();
            return;
        }

        SpotifyPlaybackSnapshot? snapshot = await _spotify.GetCurrentPlaybackAsync(ct);
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.TrackId))
        {
            return;
        }

        SpotifyTrack? queuedMatch = queueItems
            .FirstOrDefault(item => string.Equals(item.Track.Id, snapshot.TrackId, StringComparison.Ordinal))
            ?.Track;

        SpotifyTrack? skippedTrackToRecord = null;
        SpotifyTrack? positiveTrackToRecord = null;

        lock (_lock)
        {
            bool outsideGracePeriod = DateTimeOffset.UtcNow - _lastAppChangeUtc > AppChangeGracePeriod;

            if (queuedMatch is not null)
            {
                if (_trackedTrack is null || !string.Equals(_trackedTrack.Id, queuedMatch.Id, StringComparison.Ordinal))
                {
                    if (_trackedTrack is not null
                        && _maxProgressMs < EarlySkipMaxProgressMs
                        && !_recordedPositive
                        && !_recordedNegative
                        && outsideGracePeriod)
                    {
                        skippedTrackToRecord = _trackedTrack;
                    }

                    _trackedTrack = queuedMatch;
                    _maxProgressMs = Math.Max(0, snapshot.ProgressMs);
                    _recordedPositive = false;
                    _recordedNegative = false;
                }
                else
                {
                    _maxProgressMs = Math.Max(_maxProgressMs, snapshot.ProgressMs);
                }

                if (!_recordedPositive
                    && snapshot.DurationMs >= EarlySkipMaxProgressMs
                    && (_maxProgressMs >= snapshot.DurationMs * 0.70 || _maxProgressMs >= PositiveListenMinMs))
                {
                    _recordedPositive = true;
                    positiveTrackToRecord = _trackedTrack;
                }
            }
            else if (_trackedTrack is not null)
            {
                if (_maxProgressMs < EarlySkipMaxProgressMs
                    && !_recordedPositive
                    && !_recordedNegative
                    && outsideGracePeriod)
                {
                    _recordedNegative = true;
                    skippedTrackToRecord = _trackedTrack;
                }

                _trackedTrack = null;
                _maxProgressMs = 0;
                _recordedPositive = false;
                _recordedNegative = false;
            }
        }

        if (skippedTrackToRecord is not null)
        {
            _tasteProfile.RecordEarlySkip(skippedTrackToRecord);
            _logger.LogInformation(
                "Spotify feedback: early skip detected for {Track} — adjusting reading taste profile.",
                skippedTrackToRecord.Label);
        }

        if (positiveTrackToRecord is not null)
        {
            _tasteProfile.RecordPositiveListen(positiveTrackToRecord);
            _logger.LogInformation(
                "Spotify feedback: positive reading listen for {Track}.",
                positiveTrackToRecord.Label);
        }
    }

    private void ClearTrackingState()
    {
        lock (_lock)
        {
            _trackedTrack = null;
            _maxProgressMs = 0;
            _recordedPositive = false;
            _recordedNegative = false;
        }
    }
}
