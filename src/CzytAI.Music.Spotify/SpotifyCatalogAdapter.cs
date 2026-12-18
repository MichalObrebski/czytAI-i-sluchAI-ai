using CzytAI.Contracts.Music;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Adapts <see cref="SpotifyWebApiClient"/> to the provider-neutral <see cref="IMusicCatalog"/> port.
/// </summary>
public sealed class SpotifyCatalogAdapter : IMusicCatalog {
    private readonly SpotifyWebApiClient _api;

    public SpotifyCatalogAdapter(SpotifyWebApiClient api) {
        _api = api ?? throw new ArgumentNullException(nameof(api));
    }

    public string ProviderId => SpotifyMusicProvider.Id;

    public async Task<MusicTrack?> ResolveAsync(TrackRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);

        bool hasNativeHint = !string.IsNullOrWhiteSpace(request.NativeIdHint);
        bool providerMatches = string.Equals(request.ProviderHint, ProviderId, StringComparison.OrdinalIgnoreCase);
        bool looksLikeSpotifyId = hasNativeHint
            && string.IsNullOrWhiteSpace(request.ProviderHint)
            && IsSpotifyNativeIdOrUri(request.NativeIdHint!);

        if (hasNativeHint && (providerMatches || looksLikeSpotifyId)) {
            string nativeId = MusicTrack.StripProviderPrefix(request.NativeIdHint!);
            if (!string.IsNullOrWhiteSpace(nativeId)) {
                if (!string.IsNullOrWhiteSpace(request.Title) && !string.IsNullOrWhiteSpace(request.Artist)) {
                    return CreateTrack(nativeId, request.Title.Trim(), request.Artist.Trim());
                }

                SpotifyTrack? byId = await _api.TryGetTrackByIdAsync(nativeId, cancellationToken).ConfigureAwait(false);
                if (byId is not null) {
                    return byId.ToMusicTrack();
                }

                if (!string.IsNullOrWhiteSpace(request.Title)) {
                    return CreateTrack(nativeId, request.Title.Trim(), request.Artist?.Trim() ?? string.Empty);
                }
            }
        }

        string? searchQuery = BuildSearchQuery(request);
        if (string.IsNullOrWhiteSpace(searchQuery)) {
            return null;
        }

        SpotifyTrack? found = await _api.FindTrackAsync(searchQuery, cancellationToken).ConfigureAwait(false);
        return found?.ToMusicTrack();
    }

    public async Task<IReadOnlyList<MusicTrack>> SearchTracksAsync(string query, int limit, CancellationToken cancellationToken) {
        IReadOnlyList<SpotifyTrack> tracks = await _api.SearchTracksAsync(query, limit, cancellationToken).ConfigureAwait(false);
        if (tracks.Count == 0) {
            return [];
        }

        var result = new List<MusicTrack>(tracks.Count);
        foreach (SpotifyTrack track in tracks) {
            result.Add(track.ToMusicTrack());
        }

        return result;
    }

    public Task<string> SearchRawJsonAsync(string query, CancellationToken cancellationToken) {
        return _api.SearchTrackJsonAsync(query, cancellationToken);
    }

    private static MusicTrack CreateTrack(string nativeId, string name, string artist) =>
        new(SpotifyMusicProvider.Id, nativeId, name, artist, $"https://open.spotify.com/track/{nativeId}");

    private static bool IsSpotifyNativeIdOrUri(string value) {
        string trimmed = value.Trim();
        if (trimmed.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase)) {
            string stripped = MusicTrack.StripProviderPrefix(trimmed);
            return SpotifyWebApiClient.IsValidSpotifyId(stripped);
        }

        return !trimmed.Contains(':', StringComparison.Ordinal)
            && SpotifyWebApiClient.IsValidSpotifyId(trimmed);
    }

    private static string? BuildSearchQuery(TrackRequest request) {
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.IsNullOrWhiteSpace(request.Artist)) {
            string primaryArtist = MusicTrack.PrimaryArtistOf(request.Artist.Trim());
            return primaryArtist.Length > 0
                ? $"{request.Title.Trim()} {primaryArtist}"
                : request.Title.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.Query)) {
            return request.Query.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.Title)) {
            return request.Title.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.Artist)) {
            return request.Artist.Trim();
        }

        return null;
    }
}
