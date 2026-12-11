using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>A track found in the Spotify catalog.</summary>
/// <param name="AppUri">Link that opens the track in the desktop app (<c>spotify:track:…</c>).</param>
/// <param name="WebUrl">Link that opens the track in the web player (<c>https://open.spotify.com/track/…</c>).</param>
public sealed record SpotifyTrack(string Name, string Artist, string AppUri, string WebUrl);

/// <summary>
/// Searches the public Spotify catalog through the Web API.
/// </summary>
public sealed class SpotifyCatalog
{
    private readonly HttpClient _httpClient;
    private readonly ISpotifyAccessTokenProvider _tokenProvider;

    public SpotifyCatalog(HttpClient httpClient, ISpotifyAccessTokenProvider tokenProvider)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
    }

    /// <summary>
    /// Returns Spotify's search response for the best matching track, as raw JSON.
    /// Throws <see cref="HttpRequestException"/> when the API call fails.
    /// </summary>
    public async Task<string> SearchTrackJsonAsync(string query, CancellationToken cancellationToken)
    {
        // A single result keeps the response small; only the best match is ever used.
        string url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _tokenProvider.GetAccessTokenAsync(cancellationToken));

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Spotify search failed ({(int)response.StatusCode}): {body}");
        }

        return body;
    }

    /// <summary>
    /// Returns the best matching track, or null when nothing matches.
    /// Throws <see cref="HttpRequestException"/> when the API call fails.
    /// </summary>
    public async Task<SpotifyTrack?> FindTrackAsync(string query, CancellationToken cancellationToken)
    {
        using var json = JsonDocument.Parse(await SearchTrackJsonAsync(query, cancellationToken));
        var items = json.RootElement.GetProperty("tracks").GetProperty("items");
        if (items.GetArrayLength() == 0)
        {
            return null;
        }

        var track = items[0];
        return new SpotifyTrack(
            track.GetProperty("name").GetString() ?? query,
            track.GetProperty("artists")[0].GetProperty("name").GetString() ?? "unknown artist",
            track.GetProperty("uri").GetString()!,
            track.GetProperty("external_urls").GetProperty("spotify").GetString()!);
    }
}
