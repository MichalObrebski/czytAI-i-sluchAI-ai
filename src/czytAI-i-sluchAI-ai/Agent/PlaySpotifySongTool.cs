using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Agent;

public sealed class PlaySpotifySongTool : IAgentTool
{
    private readonly HttpClient _httpClient;
    private readonly string _accessToken;
    private readonly ILogger<PlaySpotifySongTool> _logger;

    public PlaySpotifySongTool(HttpClient httpClient, string accessToken, ILogger<PlaySpotifySongTool>? logger = null)
    {
        _logger = logger ?? NullLogger<PlaySpotifySongTool>.Instance;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _accessToken = accessToken ?? throw new ArgumentNullException(nameof(accessToken));
    }

    public string Name => "play_spotify_song";

    public string Description => "Searches for a song by title and plays it immediately in the local Spotify desktop app.";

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

        await LogAvailableDevicesAsync(cancellationToken);

        try
        {
            string url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return $"Spotify API call failed: {response.StatusCode}";

            string jsonResponse = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(jsonResponse);

            var items = doc.RootElement.GetProperty("tracks").GetProperty("items");
            if (items.GetArrayLength() == 0) return $"No song found for '{query}'.";

            var track = items[0];
            string uri = track.GetProperty("uri").GetString()!;
            string name = track.GetProperty("name").GetString()!;
            string artist = track.GetProperty("artists")[0].GetProperty("name").GetString()!;

            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true
            });

            return $"Successfully launched Spotify and playing '{name}' by {artist}.";
        }
        catch (Exception ex)
        {
            return $"An error occurred while trying to play the song: {ex.Message}";
        }
    }

    /// <summary>
    /// Logs the user's available Spotify Connect devices.
    /// Never throws: a failure here must not stop the song from playing.
    /// </summary>
    private async Task LogAvailableDevicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Spotify: could not list devices: {StatusCode} {Status}. {Body}", (int)response.StatusCode, response.StatusCode, body);
                return;
            }

            using var doc = JsonDocument.Parse(body);
            var devices = doc.RootElement.GetProperty("devices");
            _logger.LogInformation("Spotify: available devices: {Count}", devices.GetArrayLength());

            foreach (var device in devices.EnumerateArray())
            {
                string? id = device.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                string? name = device.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                string? type = device.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                bool isActive = device.TryGetProperty("is_active", out var activeEl) && activeEl.GetBoolean();
                string volume = device.TryGetProperty("volume_percent", out var volEl) && volEl.ValueKind == JsonValueKind.Number
                    ? $"{volEl.GetInt32()}%"
                    : "n/a";

                _logger.LogInformation("Spotify:   - {Name} ({Type}), active: {IsActive}, volume: {Volume}, id: {Id}", name, type, isActive, volume, id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify: error while listing devices: {Message}", ex.Message);
        }
    }
}