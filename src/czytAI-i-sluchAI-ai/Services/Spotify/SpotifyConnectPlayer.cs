using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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
    private readonly SpotifyWebApiClient _api;
    private readonly string? _deviceId;
    private readonly ILogger<SpotifyConnectPlayer> _logger;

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
        string url = SpotifyWebApiClient.Endpoint("me/player/play")
            + (_deviceId is null ? string.Empty : $"?device_id={Uri.EscapeDataString(_deviceId)}");

        using var response = await _api.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(new { uris = new[] { track.AppUri } }) },
            cancellationToken);

        string label = track.Label;
        if (response.IsSuccessStatusCode)
        {
            _logger.LogInformation("Spotify: playing {Track} ({Uri}) via Web API.", label, track.AppUri);
            return new PlaybackResult(true, $"Now playing {label} on Spotify.");
        }

        string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogWarning(
            "Spotify: playback request failed with {StatusCode} {Status}. {Body}",
            (int)response.StatusCode,
            response.StatusCode,
            errorBody);

        string message = response.StatusCode switch
        {
            HttpStatusCode.NotFound =>
                $"Could not play {label}: no active Spotify device found. Open Spotify on the device you want to play on (e.g. phone, speaker, or web player) and try again.",
            HttpStatusCode.Forbidden when errorBody.Contains("PREMIUM_REQUIRED", StringComparison.OrdinalIgnoreCase) =>
                $"Could not play {label}: Spotify Premium is required for remote API playback.",
            _ => $"Spotify playback API call failed: {(int)response.StatusCode} {response.StatusCode}.",
        };
        return new PlaybackResult(false, message);
    }
}
