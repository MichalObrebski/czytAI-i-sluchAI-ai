using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using czytAI_i_sluchAI_ai.Spotify;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Agent;

public sealed class PlaySpotifySongTool : IAgentTool
{
    private readonly HttpClient _httpClient;
    private readonly SpotifyAuthService _authService;
    private readonly string? _deviceId;
    private readonly ILogger<PlaySpotifySongTool> _logger;

    public PlaySpotifySongTool(
        HttpClient httpClient,
        SpotifyAuthService authService,
        string? deviceId = null,
        ILogger<PlaySpotifySongTool>? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _logger = logger ?? NullLogger<PlaySpotifySongTool>.Instance;
    }

    public string Name => "play_spotify_song";

    public string Description => "Searches for a song by title and starts playback via the Spotify Web API on the active Spotify Connect device without opening the local desktop app.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            song_title = new
            {
                type = "string",
                description = "The track title and artist/composer to search and play on Spotify (e.g. 'Clair de Lune Claude Debussy' or 'Time Hans Zimmer')."
            }
        },
        required = new[] { "song_title" }
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (!arguments.TryGetProperty("song_title", out var queryElement) || string.IsNullOrWhiteSpace(queryElement.GetString()))
        {
            return "Error: Missing 'song_title' parameter.";
        }

        string query = queryElement.GetString()!;

        try
        {
            string searchUrl = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
            using var searchResponse = await SendAuthorizedAsync(
                () => new HttpRequestMessage(HttpMethod.Get, searchUrl),
                cancellationToken);

            if (!searchResponse.IsSuccessStatusCode)
            {
                return $"Spotify search API call failed: {(int)searchResponse.StatusCode} {searchResponse.StatusCode}";
            }

            string jsonResponse = await searchResponse.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(jsonResponse);

            var items = doc.RootElement.GetProperty("tracks").GetProperty("items");
            if (items.GetArrayLength() == 0)
            {
                return $"No song found for '{query}'.";
            }

            var track = items[0];
            string uri = track.GetProperty("uri").GetString()!;
            string name = track.GetProperty("name").GetString()!;
            string artist = track.GetProperty("artists")[0].GetProperty("name").GetString()!;

            string playUrl = _deviceId is null
                ? "https://api.spotify.com/v1/me/player/play"
                : $"https://api.spotify.com/v1/me/player/play?device_id={Uri.EscapeDataString(_deviceId)}";
            string playPayload = JsonSerializer.Serialize(new { uris = new[] { uri } });

            using var playResponse = await SendAuthorizedAsync(
                () => new HttpRequestMessage(HttpMethod.Put, playUrl)
                {
                    Content = new StringContent(playPayload, Encoding.UTF8, "application/json")
                },
                cancellationToken);

            if (playResponse.IsSuccessStatusCode)
            {
                _logger.LogInformation("Spotify: playing '{Name}' by {Artist} via Web API.", name, artist);
                return $"Now playing '{name}' by {artist} on Spotify.";
            }

            string errorBody = await playResponse.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning(
                "Spotify: playback request failed with {StatusCode} {Status}. {Body}",
                (int)playResponse.StatusCode,
                playResponse.StatusCode,
                errorBody);

            if (playResponse.StatusCode == HttpStatusCode.NotFound)
            {
                return $"Could not play '{name}' by {artist}: no active Spotify device found. Open Spotify on the device you want to play on (e.g. phone, speaker, or web player) and try again.";
            }

            if (playResponse.StatusCode == HttpStatusCode.Forbidden &&
                errorBody.Contains("PREMIUM_REQUIRED", StringComparison.OrdinalIgnoreCase))
            {
                return $"Could not play '{name}' by {artist}: Spotify Premium is required for remote API playback.";
            }

            return $"Spotify playback API call failed: {(int)playResponse.StatusCode} {playResponse.StatusCode}.";
        }
        catch (Exception ex)
        {
            return $"An error occurred while trying to play the song: {ex.Message}";
        }
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        string accessToken = await _authService.GetAccessTokenAsync(cancellationToken);
        using var request = requestFactory();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();

        string refreshedToken = await _authService.GetAccessTokenAsync(cancellationToken, forceRefresh: true);
        using var retryRequest = requestFactory();
        retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
        return await _httpClient.SendAsync(retryRequest, cancellationToken);
    }
}
