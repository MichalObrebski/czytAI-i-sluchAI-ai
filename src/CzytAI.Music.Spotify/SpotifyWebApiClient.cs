using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

using CzytAI.Contracts.Music;

namespace CzytAI.Music.Spotify;

/// <summary>A Spotify track, identified by its Spotify id.</summary>
/// <param name="Artist">Artist name(s), comma-separated; empty when unknown.</param>
public sealed record SpotifyTrack(string Id, string Name, string Artist) {
    /// <summary>Name for messages, such as "'Clair de Lune' by Claude Debussy".</summary>
    public string Label => Artist.Length > 0 ? $"'{Name}' by {Artist}" : $"'{Name}'";

    /// <summary>Link that opens the track in the desktop app.</summary>
    public string AppUri => $"spotify:track:{Id}";

    /// <summary>Link that opens the track in the web player.</summary>
    public string WebUrl => $"https://open.spotify.com/track/{Id}";

    /// <summary>First artist of a comma-separated list, such as "Artist A, Artist B".</summary>
    public string PrimaryArtist => PrimaryArtistOf(Artist);

    public MusicTrack ToMusicTrack() => new(SpotifyMusicProvider.Id, Id, Name, Artist, WebUrl);

    public static string PrimaryArtistOf(string artists) {
        int comma = artists.IndexOf(',');
        return (comma >= 0 ? artists[..comma] : artists).Trim();
    }

    /// <summary>Accepts both a bare id and a <c>spotify:track:</c> URI and returns the bare id.</summary>
    public static string NormalizeId(string trackIdOrUri) {
        const string prefix = "spotify:track:";
        string trimmed = trackIdOrUri.Trim();
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? trimmed[prefix.Length..] : trimmed;
    }
}

public sealed record SpotifyArtistProfile(string Id, string Name, IReadOnlyList<string> Genres);

public sealed record SpotifyPlaylistSummary(string Id, string Name);

public sealed record SpotifyPlaybackSnapshot(
    string? TrackId,
    string? TrackName,
    string? Artist,
    int ProgressMs,
    int DurationMs,
    bool IsPlaying);

/// <summary>
/// Calls the Spotify Web API with a token from <see cref="ISpotifyAccessTokenProvider"/>.
/// </summary>
public sealed class SpotifyWebApiClient {
    private const string ApiBase = "https://api.spotify.com/v1";

    private readonly HttpClient _httpClient;
    private readonly ISpotifyAccessTokenProvider _tokenProvider;

    public SpotifyWebApiClient(HttpClient httpClient, ISpotifyAccessTokenProvider tokenProvider) {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
    }

    /// <summary>
    /// Returns Spotify's search response for the best matching track, as raw JSON.
    /// Throws <see cref="HttpRequestException"/> when the API call fails.
    /// </summary>
    public async Task<string> SearchTrackJsonAsync(string query, CancellationToken cancellationToken) {
        // A single result keeps the response small; only the best match is ever used.
        string url = $"{ApiBase}/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        return !response.IsSuccessStatusCode
            ? throw new HttpRequestException($"Spotify search failed ({(int)response.StatusCode}): {body}")
            : body;
    }

    /// <summary>
    /// Returns the best matching track, or null when nothing matches.
    /// Throws <see cref="HttpRequestException"/> when the API call fails.
    /// </summary>
    public async Task<SpotifyTrack?> FindTrackAsync(string query, CancellationToken cancellationToken) {
        using var json = JsonDocument.Parse(await SearchTrackJsonAsync(query, cancellationToken));
        var items = json.RootElement.GetProperty("tracks").GetProperty("items");
        if (items.GetArrayLength() == 0) {
            return null;
        }

        var track = items[0];
        return TryParseTrack(track) ?? new SpotifyTrack(
            track.GetProperty("id").GetString()!,
            track.GetProperty("name").GetString() ?? query,
            "unknown artist");
    }

    /// <summary>
    /// Fetches track metadata by its Spotify track ID, or null if not found or unavailable.
    /// </summary>
    public async Task<SpotifyTrack?> TryGetTrackByIdAsync(string trackId, CancellationToken cancellationToken) {
        string normalized = SpotifyTrack.NormalizeId(trackId);
        if (string.IsNullOrWhiteSpace(normalized)) {
            return null;
        }

        string url = $"{ApiBase}/tracks/{Uri.EscapeDataString(normalized)}";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        return json is null ? null : TryParseTrack(json.RootElement);
    }

    /// <summary>
    /// Sends an authorized request to the Web API and returns the response for the caller to
    /// inspect. If Spotify rejects the token (401), the request is retried once with a new one.
    /// </summary>
    /// <param name="createRequest">
    /// Builds the request; called again for the retry, because a request cannot be sent twice.
    /// </param>
    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken) {
        var response = await SendWithTokenAsync(createRequest, forceRefresh: false, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized) {
            return response;
        }

        response.Dispose();
        return await SendWithTokenAsync(createRequest, forceRefresh: true, cancellationToken);
    }

    /// <summary>
    /// Fetches the user's top artists for a time range (<c>short_term</c>, <c>medium_term</c>, <c>long_term</c>).
    /// Returns an empty list if the endpoint is unavailable or restricted.
    /// </summary>
    public async Task<IReadOnlyList<SpotifyArtistProfile>> GetTopArtistsAsync(
        string timeRange,
        int limit,
        CancellationToken cancellationToken) {
        int clampedLimit = Math.Clamp(limit, 1, 50);
        string url = $"{ApiBase}/me/top/artists?time_range={Uri.EscapeDataString(timeRange)}&limit={clampedLimit}";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        if (json is null
            || !json.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) {
            return [];
        }

        var artists = new List<SpotifyArtistProfile>();
        foreach (JsonElement item in items.EnumerateArray()) {
            if (item.ValueKind != JsonValueKind.Object) {
                continue;
            }

            string? id = TryGetString(item, "id");
            string? name = TryGetString(item, "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) {
                continue;
            }

            var genres = new List<string>();
            if (item.TryGetProperty("genres", out var genresEl) && genresEl.ValueKind == JsonValueKind.Array) {
                foreach (JsonElement g in genresEl.EnumerateArray()) {
                    if (g.ValueKind == JsonValueKind.String && g.GetString() is { Length: > 0 } genre) {
                        genres.Add(genre);
                    }
                }
            }

            artists.Add(new SpotifyArtistProfile(id, name, genres));
        }

        return artists;
    }

    /// <summary>
    /// Fetches the user's top tracks for a time range. Returns an empty list if unavailable.
    /// </summary>
    public async Task<IReadOnlyList<SpotifyTrack>> GetTopTracksAsync(
        string timeRange,
        int limit,
        CancellationToken cancellationToken) {
        int clampedLimit = Math.Clamp(limit, 1, 50);
        string url = $"{ApiBase}/me/top/tracks?time_range={Uri.EscapeDataString(timeRange)}&limit={clampedLimit}";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        if (json is null
            || !json.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) {
            return [];
        }

        var tracks = new List<SpotifyTrack>();
        foreach (JsonElement item in items.EnumerateArray()) {
            if (TryParseTrack(item) is { } track) {
                tracks.Add(track);
            }
        }

        return tracks;
    }

    /// <summary>
    /// Fetches the user's recently played tracks. Returns an empty list if unavailable.
    /// </summary>
    public async Task<IReadOnlyList<SpotifyTrack>> GetRecentlyPlayedTracksAsync(
        int limit,
        CancellationToken cancellationToken) {
        int clampedLimit = Math.Clamp(limit, 1, 50);
        string url = $"{ApiBase}/me/player/recently-played?limit={clampedLimit}";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        return ParseWrappedTrackItems(json);
    }

    /// <summary>
    /// Fetches the user's saved library tracks. Returns an empty list if unavailable.
    /// </summary>
    public async Task<IReadOnlyList<SpotifyTrack>> GetSavedTracksAsync(
        int limit,
        CancellationToken cancellationToken) {
        int clampedLimit = Math.Clamp(limit, 1, 50);
        string url = $"{ApiBase}/me/tracks?limit={clampedLimit}";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        return ParseWrappedTrackItems(json);
    }

    /// <summary>
    /// Fetches the user's playlists (id and name). Returns an empty list if unavailable.
    /// </summary>
    public async Task<IReadOnlyList<SpotifyPlaylistSummary>> GetUserPlaylistsAsync(
        int limit,
        CancellationToken cancellationToken) {
        int clampedLimit = Math.Clamp(limit, 1, 50);
        string url = $"{ApiBase}/me/playlists?limit={clampedLimit}";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        if (json is null
            || !json.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) {
            return [];
        }

        var playlists = new List<SpotifyPlaylistSummary>();
        foreach (JsonElement item in items.EnumerateArray()) {
            if (item.ValueKind != JsonValueKind.Object) {
                continue;
            }

            string? id = TryGetString(item, "id");
            string? name = TryGetString(item, "name");
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name)) {
                playlists.Add(new SpotifyPlaylistSummary(id, name));
            }
        }

        return playlists;
    }

    /// <summary>
    /// Fetches the current playback state, or null when nothing is playing (204), non-track, or unavailable.
    /// </summary>
    public async Task<SpotifyPlaybackSnapshot?> GetCurrentPlaybackAsync(CancellationToken cancellationToken) {
        string url = $"{ApiBase}/me/player";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        if (json is null) {
            return null;
        }

        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) {
            return null;
        }

        bool isPlaying = root.TryGetProperty("is_playing", out var playingEl)
            && playingEl.ValueKind is JsonValueKind.True or JsonValueKind.False
            && playingEl.GetBoolean();
        int progressMs = root.TryGetProperty("progress_ms", out var progressEl) && progressEl.TryGetInt32(out int prog)
            ? prog
            : 0;

        if (!root.TryGetProperty("item", out var itemEl) || itemEl.ValueKind != JsonValueKind.Object) {
            return null;
        }

        int durationMs = itemEl.TryGetProperty("duration_ms", out var durEl) && durEl.TryGetInt32(out int dur)
            ? dur
            : 0;

        return TryParseTrack(itemEl) is not { } track
            ? null
            : new SpotifyPlaybackSnapshot(track.Id, track.Name, track.Artist, progressMs, durationMs, isPlaying);
    }

    private async Task<JsonDocument?> TryGetJsonAsync(string url, CancellationToken cancellationToken) {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent || !response.IsSuccessStatusCode) {
            return null;
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(body) ? null : JsonDocument.Parse(body);
    }

    private static IReadOnlyList<SpotifyTrack> ParseWrappedTrackItems(JsonDocument? json) {
        if (json is null
            || !json.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) {
            return [];
        }

        var tracks = new List<SpotifyTrack>();
        foreach (JsonElement entry in items.EnumerateArray()) {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("track", out var trackEl)
                || trackEl.ValueKind != JsonValueKind.Object) {
                continue;
            }

            if (TryParseTrack(trackEl) is { } track) {
                tracks.Add(track);
            }
        }

        return tracks;
    }

    private static SpotifyTrack? TryParseTrack(JsonElement trackEl) {
        if (trackEl.ValueKind != JsonValueKind.Object) {
            return null;
        }

        string? id = TryGetString(trackEl, "id");
        string? name = TryGetString(trackEl, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) {
            return null;
        }

        var artistNames = new List<string>();
        if (trackEl.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement artistEl in artistsEl.EnumerateArray()) {
                if (artistEl.ValueKind == JsonValueKind.Object && TryGetString(artistEl, "name") is { } artistName) {
                    artistNames.Add(artistName);
                }
            }
        }

        return new SpotifyTrack(id, name, string.Join(", ", artistNames));
    }

    /// <summary>
    /// Searches Spotify for up to <paramref name="limit"/> tracks (clamped to 1..10 for Dev Mode).
    /// Returns an empty list if nothing matches or the endpoint fails.
    /// </summary>
    public async Task<IReadOnlyList<SpotifyTrack>> SearchTracksAsync(
        string query,
        int limit,
        CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(query)) {
            return [];
        }

        int clampedLimit = Math.Clamp(limit, 1, 10);
        string url = $"{ApiBase}/search?q={Uri.EscapeDataString(query.Trim())}&type=track&limit={clampedLimit}";
        using var json = await TryGetJsonAsync(url, cancellationToken);
        if (json is null
            || !json.RootElement.TryGetProperty("tracks", out var tracksObj)
            || tracksObj.ValueKind != JsonValueKind.Object
            || !tracksObj.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) {
            return [];
        }

        var tracks = new List<SpotifyTrack>();
        foreach (JsonElement item in items.EnumerateArray()) {
            if (TryParseTrack(item) is { } track) {
                tracks.Add(track);
            }
        }

        return tracks;
    }

    /// <summary>
    /// Fetches tracks from a Spotify playlist (supports both 2026 <c>/items</c> and legacy <c>/tracks</c> endpoints).
    /// </summary>
    public async Task<IReadOnlyList<SpotifyTrack>> GetPlaylistTracksAsync(
        string playlistId,
        int limit,
        CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(playlistId)) {
            return [];
        }

        int clampedLimit = Math.Clamp(limit, 1, 50);
        string encodedId = Uri.EscapeDataString(playlistId.Trim());

        using var itemsJson = await TryGetJsonAsync($"{ApiBase}/playlists/{encodedId}/items?limit={clampedLimit}", cancellationToken);
        JsonDocument? doc = itemsJson;
        using var fallbackJson = doc is null
            ? await TryGetJsonAsync($"{ApiBase}/playlists/{encodedId}/tracks?limit={clampedLimit}", cancellationToken)
            : null;
        doc ??= fallbackJson;

        if (doc is null
            || !doc.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) {
            return [];
        }

        var tracks = new List<SpotifyTrack>();
        foreach (JsonElement entry in items.EnumerateArray()) {
            if (entry.ValueKind != JsonValueKind.Object) {
                continue;
            }

            bool hasTrack = (entry.TryGetProperty("item", out JsonElement trackEl) && trackEl.ValueKind == JsonValueKind.Object)
                || (entry.TryGetProperty("track", out trackEl) && trackEl.ValueKind == JsonValueKind.Object);
            if (!hasTrack) {
                continue;
            }

            if (TryParseTrack(trackEl) is { } track) {
                tracks.Add(track);
            }
        }

        return tracks;
    }

    /// <summary>
    /// Extracts a Spotify playlist id from an open.spotify.com URL, <c>spotify:playlist:</c> URI, or bare id.
    /// </summary>
    public static string? TryExtractPlaylistId(string? input) {
        if (string.IsNullOrWhiteSpace(input)) {
            return null;
        }

        string trimmed = input.Trim();
        const string uriPrefix = "spotify:playlist:";
        if (trimmed.StartsWith(uriPrefix, StringComparison.OrdinalIgnoreCase)) {
            string idPart = trimmed[uriPrefix.Length..].Split('?', '&', '#')[0].Trim();
            return IsValidSpotifyId(idPart) ? idPart : null;
        }

        var urlMatch = Regex.Match(trimmed, @"open\.spotify\.com/(?:intl-[a-z-]+/)?playlist/([A-Za-z0-9]{16,32})", RegexOptions.IgnoreCase);
        return urlMatch.Success ? urlMatch.Groups[1].Value : IsValidSpotifyId(trimmed) ? trimmed : null;
    }

    internal static bool IsValidSpotifyId(string value) =>
        value.Length is >= 16 and <= 32 && value.All(char.IsLetterOrDigit);

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;

    /// <summary>Full URL of a Web API endpoint, such as <c>me/player/play</c>.</summary>
    public static string Endpoint(string path) => $"{ApiBase}/{path}";

    private async Task<HttpResponseMessage> SendWithTokenAsync(Func<HttpRequestMessage> createRequest, bool forceRefresh, CancellationToken cancellationToken) {
        string token = await _tokenProvider.GetAccessTokenAsync(cancellationToken, forceRefresh);
        using var request = createRequest();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _httpClient.SendAsync(request, cancellationToken);
    }
}
