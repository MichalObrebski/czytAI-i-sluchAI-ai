using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>A Spotify track, identified by its Spotify id.</summary>
/// <param name="Artist">Artist name(s), comma-separated; empty when unknown.</param>
public sealed record SpotifyTrack(string Id, string Name, string Artist)
{
    /// <summary>Name for messages, such as "'Clair de Lune' by Claude Debussy".</summary>
    public string Label => Artist.Length > 0 ? $"'{Name}' by {Artist}" : $"'{Name}'";

    /// <summary>Link that opens the track in the desktop app.</summary>
    public string AppUri => $"spotify:track:{Id}";

    /// <summary>Link that opens the track in the web player.</summary>
    public string WebUrl => $"https://open.spotify.com/track/{Id}";

    /// <summary>First artist of a comma-separated list, such as "Artist A, Artist B".</summary>
    public string PrimaryArtist => PrimaryArtistOf(Artist);

    public static string PrimaryArtistOf(string artists)
    {
        int comma = artists.IndexOf(',');
        return (comma >= 0 ? artists[..comma] : artists).Trim();
    }

    /// <summary>Accepts both a bare id and a <c>spotify:track:</c> URI and returns the bare id.</summary>
    public static string NormalizeId(string trackIdOrUri)
    {
        const string prefix = "spotify:track:";
        string trimmed = trackIdOrUri.Trim();
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? trimmed[prefix.Length..] : trimmed;
    }
}

/// <summary>
/// Calls the Spotify Web API with a token from <see cref="ISpotifyAccessTokenProvider"/>.
/// </summary>
public sealed class SpotifyWebApiClient
{
    private const string ApiBase = "https://api.spotify.com/v1";

    private readonly HttpClient _httpClient;
    private readonly ISpotifyAccessTokenProvider _tokenProvider;

    public SpotifyWebApiClient(HttpClient httpClient, ISpotifyAccessTokenProvider tokenProvider)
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
        string url = $"{ApiBase}/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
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
            track.GetProperty("id").GetString()!,
            track.GetProperty("name").GetString() ?? query,
            track.GetProperty("artists")[0].GetProperty("name").GetString() ?? "unknown artist");
    }

    /// <summary>
    /// Sends an authorized request to the Web API and returns the response for the caller to
    /// inspect. If Spotify rejects the token (401), the request is retried once with a new one.
    /// </summary>
    /// <param name="createRequest">
    /// Builds the request; called again for the retry, because a request cannot be sent twice.
    /// </param>
    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        var response = await SendWithTokenAsync(createRequest, forceRefresh: false, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        return await SendWithTokenAsync(createRequest, forceRefresh: true, cancellationToken);
    }

    /// <summary>Full URL of a Web API endpoint, such as <c>me/player/play</c>.</summary>
    public static string Endpoint(string path) => $"{ApiBase}/{path}";

    private async Task<HttpResponseMessage> SendWithTokenAsync(Func<HttpRequestMessage> createRequest, bool forceRefresh, CancellationToken cancellationToken)
    {
        string token = await _tokenProvider.GetAccessTokenAsync(cancellationToken, forceRefresh);
        using var request = createRequest();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _httpClient.SendAsync(request, cancellationToken);
    }
}
