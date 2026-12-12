using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Starts playback through the Spotify Web API (Spotify Connect) on one of the user's devices,
/// such as a phone, a speaker or the desktop app, without opening anything on this computer.
/// </summary>
/// <remarks>
/// Requires a user token (<see cref="SpotifyUserAuthenticator"/>) and a Premium account.
/// </remarks>
public sealed class SpotifyConnectPlayer : ISpotifyPlayer
{
    private const int MaxFlushSkips = 25;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(350);
    private const int MaxPollsPerStep = 4;

    private readonly SpotifyWebApiClient _api;
    private readonly string? _deviceId;
    private readonly ILogger<SpotifyConnectPlayer> _logger;
    private readonly SemaphoreSlim _playbackLock = new(1, 1);
    private readonly HashSet<string> _queuedViaApiIds = new(StringComparer.Ordinal);

    private sealed record SpotifyQueueState(string? CurrentTrackId, List<string> QueueTrackIds);

    /// <param name="deviceId">
    /// Device to play on. When empty, Spotify uses the device that is currently active.
    /// </param>
    public SpotifyConnectPlayer(SpotifyWebApiClient api, string? deviceId = null, ILogger<SpotifyConnectPlayer>? logger = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _logger = logger ?? NullLogger<SpotifyConnectPlayer>.Instance;
    }

    public async Task<PlaybackResult> PlayAsync(SpotifyTrack track, CancellationToken cancellationToken)
    {
        await _playbackLock.WaitAsync(cancellationToken);
        try
        {
            return await PlayWithVerifiedQueueFlushLockedAsync([track], cancellationToken);
        }
        finally
        {
            _playbackLock.Release();
        }
    }

    public async Task<PlaybackResult> PlayQueueAsync(IReadOnlyList<SpotifyTrack> tracks, CancellationToken cancellationToken)
    {
        if (tracks.Count == 0)
        {
            return new PlaybackResult(false, "No tracks were provided to play.");
        }

        await _playbackLock.WaitAsync(cancellationToken);
        try
        {
            return await PlayWithVerifiedQueueFlushLockedAsync(tracks, cancellationToken);
        }
        finally
        {
            _playbackLock.Release();
        }
    }

    public async Task<PlaybackResult> QueueAsync(SpotifyTrack track, CancellationToken cancellationToken)
    {
        await _playbackLock.WaitAsync(cancellationToken);
        try
        {
            string url = SpotifyWebApiClient.Endpoint($"me/player/queue?uri={Uri.EscapeDataString(track.AppUri)}")
                + (_deviceId is null ? string.Empty : $"&device_id={Uri.EscapeDataString(_deviceId)}");

            using var response = await _api.SendAsync(
                () => new HttpRequestMessage(HttpMethod.Post, url),
                cancellationToken);

            string label = track.Label;
            if (response.IsSuccessStatusCode)
            {
                _queuedViaApiIds.Add(track.Id);
                _logger.LogInformation("Spotify: queued {Track} ({Uri}) via Web API.", label, track.AppUri);
                return new PlaybackResult(true, $"Queued {label} on Spotify.");
            }

            return await BuildErrorResultAsync(response, label, actionVerb: "queue", cancellationToken);
        }
        finally
        {
            _playbackLock.Release();
        }
    }

    public async Task ClearQueueAsync(CancellationToken cancellationToken)
    {
        await _playbackLock.WaitAsync(cancellationToken);
        try
        {
            if (_queuedViaApiIds.Count == 0)
            {
                return;
            }

            int flushed = 0;
            SpotifyQueueState? state = await GetSpotifyQueueStateAsync(cancellationToken);
            while (state is not null
                && state.QueueTrackIds.Count > 0
                && _queuedViaApiIds.Contains(state.QueueTrackIds[0])
                && flushed < MaxFlushSkips)
            {
                _queuedViaApiIds.Remove(state.QueueTrackIds[0]);
                SpotifyQueueState? updated = await SkipNextAndWaitAsync(state, cancellationToken);
                if (updated is null)
                {
                    break;
                }

                flushed++;
                state = updated;
            }

            _queuedViaApiIds.Clear();
            if (flushed > 0)
            {
                _logger.LogInformation("Spotify: flushed {Count} queued track(s) from Spotify queue.", flushed);
            }
        }
        finally
        {
            _playbackLock.Release();
        }
    }

    private async Task<PlaybackResult> PlayWithVerifiedQueueFlushLockedAsync(
        IReadOnlyList<SpotifyTrack> tracks,
        CancellationToken cancellationToken)
    {
        SpotifyTrack first = tracks[0];
        string[] finalUris = tracks.Select(t => t.AppUri).ToArray();
        string[] probeUris;
        HashSet<string> expectedContextIds;

        if (tracks.Count >= 2)
        {
            probeUris = finalUris;
            expectedContextIds = tracks.Skip(1).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        }
        else
        {
            probeUris = [first.AppUri, first.AppUri];
            expectedContextIds = new HashSet<string>(StringComparer.Ordinal) { first.Id };
        }

        using (var initialResponse = await SendPlayUrisAsync(probeUris, cancellationToken))
        {
            if (!initialResponse.IsSuccessStatusCode)
            {
                return await BuildErrorResultAsync(initialResponse, first.Label, actionVerb: "play", cancellationToken);
            }
        }

        SpotifyQueueState? state = null;
        for (int poll = 0; poll < MaxPollsPerStep; poll++)
        {
            await Task.Delay(PollInterval, cancellationToken);
            state = await GetSpotifyQueueStateAsync(cancellationToken);
            if (state is not null
                && (string.Equals(state.CurrentTrackId, first.Id, StringComparison.Ordinal)
                    || state.QueueTrackIds.Any(expectedContextIds.Contains)))
            {
                break;
            }
        }

        int flushed = 0;
        if (state is not null)
        {
            while (flushed < MaxFlushSkips)
            {
                int firstExpectedIdx = state.QueueTrackIds.FindIndex(expectedContextIds.Contains);
                if (firstExpectedIdx == 0
                    || (firstExpectedIdx < 0 && state.QueueTrackIds.Count == 0)
                    || (firstExpectedIdx < 0
                        && tracks.Count >= 2
                        && state.CurrentTrackId is not null
                        && expectedContextIds.Contains(state.CurrentTrackId)))
                {
                    break;
                }

                SpotifyQueueState? updated = await SkipNextAndWaitAsync(state, cancellationToken);
                if (updated is null)
                {
                    break;
                }

                flushed++;
                state = updated;
            }
        }

        _queuedViaApiIds.Clear();

        if (flushed > 0 || tracks.Count == 1)
        {
            using var finalResponse = await SendPlayUrisAsync(finalUris, cancellationToken);
            if (!finalResponse.IsSuccessStatusCode)
            {
                return await BuildErrorResultAsync(finalResponse, first.Label, actionVerb: "play", cancellationToken);
            }
        }

        int upcomingCount = tracks.Count - 1;
        if (flushed > 0)
        {
            _logger.LogInformation(
                "Spotify: flushed {Flushed} stale track(s) from Spotify's queue; now playing {FirstTrack} with {Upcoming} upcoming track(s).",
                flushed,
                first.Label,
                upcomingCount);
        }
        else
        {
            _logger.LogInformation(
                "Spotify: playing {FirstTrack} with {Upcoming} upcoming track(s) (queue verified clean).",
                first.Label,
                upcomingCount);
        }

        return upcomingCount > 0
            ? new PlaybackResult(true, $"Now playing {first.Label} with {upcomingCount} upcoming track(s) loaded in Spotify.")
            : new PlaybackResult(true, $"Now playing {first.Label} on Spotify.");
    }

    private Task<HttpResponseMessage> SendPlayUrisAsync(string[] uris, CancellationToken cancellationToken)
    {
        string url = SpotifyWebApiClient.Endpoint("me/player/play")
            + (_deviceId is null ? string.Empty : $"?device_id={Uri.EscapeDataString(_deviceId)}");

        return _api.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(new { uris }) },
            cancellationToken);
    }

    private async Task<SpotifyQueueState?> GetSpotifyQueueStateAsync(CancellationToken cancellationToken)
    {
        string url = SpotifyWebApiClient.Endpoint("me/player/queue");
        using var response = await _api.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, url),
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning(
                "Spotify: reading queue failed with {StatusCode} {Status}. {Body}",
                (int)response.StatusCode,
                response.StatusCode,
                errorBody);
            return null;
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        string? currentId = null;
        if (root.TryGetProperty("currently_playing", out var currentEl)
            && currentEl.ValueKind == JsonValueKind.Object
            && currentEl.TryGetProperty("id", out var currentIdEl)
            && currentIdEl.ValueKind == JsonValueKind.String)
        {
            currentId = currentIdEl.GetString();
        }

        var queueIds = new List<string>();
        if (root.TryGetProperty("queue", out var queueEl) && queueEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in queueEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("id", out var itemIdEl)
                    && itemIdEl.ValueKind == JsonValueKind.String)
                {
                    string? id = itemIdEl.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        queueIds.Add(id);
                    }
                }
            }
        }

        return new SpotifyQueueState(currentId, queueIds);
    }

    private async Task<SpotifyQueueState?> SkipNextAndWaitAsync(SpotifyQueueState before, CancellationToken cancellationToken)
    {
        string url = SpotifyWebApiClient.Endpoint("me/player/next")
            + (_deviceId is null ? string.Empty : $"?device_id={Uri.EscapeDataString(_deviceId)}");

        using var response = await _api.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, url),
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning(
                "Spotify: queue flush skip failed with {StatusCode} {Status}. {Body}",
                (int)response.StatusCode,
                response.StatusCode,
                errorBody);
            return null;
        }

        SpotifyQueueState? latest = null;
        for (int poll = 0; poll < MaxPollsPerStep; poll++)
        {
            await Task.Delay(PollInterval, cancellationToken);
            latest = await GetSpotifyQueueStateAsync(cancellationToken);
            if (latest is null)
            {
                return null;
            }

            if (!string.Equals(latest.CurrentTrackId, before.CurrentTrackId, StringComparison.Ordinal)
                || latest.QueueTrackIds.Count != before.QueueTrackIds.Count
                || !string.Equals(
                    latest.QueueTrackIds.FirstOrDefault(),
                    before.QueueTrackIds.FirstOrDefault(),
                    StringComparison.Ordinal))
            {
                return latest;
            }
        }

        return latest;
    }

    private async Task<PlaybackResult> BuildErrorResultAsync(
        HttpResponseMessage response,
        string label,
        string actionVerb,
        CancellationToken cancellationToken)
    {
        string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogWarning(
            "Spotify: {Action} request failed with {StatusCode} {Status}. {Body}",
            actionVerb,
            (int)response.StatusCode,
            response.StatusCode,
            errorBody);

        string message = response.StatusCode switch
        {
            HttpStatusCode.NotFound =>
                $"Could not {actionVerb} {label}: no active Spotify device found. Open Spotify on the device you want to play on (e.g. phone, speaker, or web player) and try again.",
            HttpStatusCode.Forbidden when errorBody.Contains("PREMIUM_REQUIRED", StringComparison.OrdinalIgnoreCase) =>
                $"Could not {actionVerb} {label}: Spotify Premium is required for remote API playback.",
            _ => $"Spotify {actionVerb} API call failed: {(int)response.StatusCode} {response.StatusCode}.",
        };
        return new PlaybackResult(false, message);
    }
}
