using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using czytAI_i_sluchAI_ai.Services.Spotify;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Finds a song on Spotify and opens it on this computer: in the Spotify desktop app when it
/// is installed, otherwise in the Spotify web player in the default browser.
/// </summary>
/// <remarks>
/// The song is opened through a link, not started through the Web API. Starting playback on a
/// chosen device (such as a phone) would need a user sign-in and a Premium account, which the
/// app-only token used here does not provide.
/// </remarks>
public sealed class PlaySpotifySongTool : IAgentTool
{
    private readonly HttpClient _httpClient;
    private readonly ISpotifyAccessTokenProvider _tokenProvider;
    private readonly ILogger<PlaySpotifySongTool> _logger;

    public PlaySpotifySongTool(HttpClient httpClient, ISpotifyAccessTokenProvider tokenProvider, ILogger<PlaySpotifySongTool>? logger = null)
    {
        _logger = logger ?? NullLogger<PlaySpotifySongTool>.Instance;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
    }

    public string Name => "play_spotify_song";

    public string Description => "Searches for a song by title and opens it in Spotify on this computer (the desktop app, or the web player if the app is not installed).";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            song_title = new
            {
                type = "string",
                description = "The title of the song to play. If the user only asked for a mood or genre, make up a fitting, popular song title yourself and put it here."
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
            string url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _tokenProvider.GetAccessTokenAsync(cancellationToken));

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return $"Spotify API call failed: {response.StatusCode}";

            string jsonResponse = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(jsonResponse);

            var items = doc.RootElement.GetProperty("tracks").GetProperty("items");
            if (items.GetArrayLength() == 0) return $"No song found for '{query}'.";

            var track = items[0];
            string name = track.GetProperty("name").GetString()!;
            string artist = track.GetProperty("artists")[0].GetProperty("name").GetString()!;

            // spotify:track:... opens the desktop app; https://open.spotify.com/track/... opens
            // the web player, which works without the app.
            bool useDesktopApp = SpotifyDesktopApp.IsInstalled();
            string link = useDesktopApp
                ? track.GetProperty("uri").GetString()!
                : track.GetProperty("external_urls").GetProperty("spotify").GetString()!;

            _logger.LogInformation(
                "Spotify: opening '{Name}' by {Artist} in the {Target}.",
                name,
                artist,
                useDesktopApp ? "desktop app" : "web player (desktop app not installed)");

            Process.Start(new ProcessStartInfo
            {
                FileName = link,
                UseShellExecute = true
            });

            return useDesktopApp
                ? $"Successfully launched Spotify and playing '{name}' by {artist}."
                : $"Opened '{name}' by {artist} in the Spotify web player in the browser (the Spotify desktop app is not installed).";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"An error occurred while trying to play the song: {ex.Message}";
        }
    }
}
