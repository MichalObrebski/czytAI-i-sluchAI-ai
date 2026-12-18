using CzytAI.Contracts.Music;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Fetches the authenticated user's Spotify listening history (top artists, top tracks,
/// recently played tracks, saved library tracks, and playlist names) for taste profiling.
/// </summary>
public sealed class SpotifyHistorySource : IUserListeningHistorySource {
    private readonly SpotifyWebApiClient _api;
    private readonly ILogger<SpotifyHistorySource> _logger;

    public SpotifyHistorySource(SpotifyWebApiClient api, ILogger<SpotifyHistorySource>? logger = null) {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _logger = logger ?? NullLogger<SpotifyHistorySource>.Instance;
    }

    public async Task<UserListeningSnapshot?> FetchListeningHistoryAsync(CancellationToken cancellationToken) {
        Task<IReadOnlyList<SpotifyArtistProfile>> shortTopArtistsTask = SafeFetchAsync(
            () => _api.GetTopArtistsAsync("short_term", 20, cancellationToken),
            "me/top/artists (short_term)");
        Task<IReadOnlyList<SpotifyArtistProfile>> mediumTopArtistsTask = SafeFetchAsync(
            () => _api.GetTopArtistsAsync("medium_term", 20, cancellationToken),
            "me/top/artists (medium_term)");
        Task<IReadOnlyList<SpotifyTrack>> topTracksTask = SafeFetchAsync(
            () => _api.GetTopTracksAsync("short_term", 20, cancellationToken),
            "me/top/tracks");
        Task<IReadOnlyList<SpotifyTrack>> recentTracksTask = SafeFetchAsync(
            () => _api.GetRecentlyPlayedTracksAsync(30, cancellationToken),
            "me/player/recently-played");
        Task<IReadOnlyList<SpotifyTrack>> savedTracksTask = SafeFetchAsync(
            () => _api.GetSavedTracksAsync(25, cancellationToken),
            "me/tracks");
        Task<IReadOnlyList<SpotifyPlaylistSummary>> playlistsTask = SafeFetchAsync(
            () => _api.GetUserPlaylistsAsync(30, cancellationToken),
            "me/playlists");

        await Task.WhenAll(
            shortTopArtistsTask,
            mediumTopArtistsTask,
            topTracksTask,
            recentTracksTask,
            savedTracksTask,
            playlistsTask).ConfigureAwait(false);

        IReadOnlyList<SpotifyArtistProfile> shortTopArtists = await shortTopArtistsTask;
        IReadOnlyList<SpotifyArtistProfile> mediumTopArtists = await mediumTopArtistsTask;
        IReadOnlyList<SpotifyTrack> topTracks = await topTracksTask;
        IReadOnlyList<SpotifyTrack> recentTracks = await recentTracksTask;
        IReadOnlyList<SpotifyTrack> savedTracks = await savedTracksTask;
        IReadOnlyList<SpotifyPlaylistSummary> playlists = await playlistsTask;

        var mergedArtists = new List<ArtistProfile>(shortTopArtists.Count + mediumTopArtists.Count);
        var seenArtistIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (SpotifyArtistProfile artist in shortTopArtists.Concat(mediumTopArtists)) {
            if (seenArtistIds.Add(artist.Id)) {
                mergedArtists.Add(new ArtistProfile(artist.Id, artist.Name, artist.Genres));
            }
        }

        IReadOnlyList<MusicTrack> mappedTopTracks = MapTracks(topTracks);
        IReadOnlyList<MusicTrack> mappedRecentTracks = MapTracks(recentTracks);
        IReadOnlyList<MusicTrack> mappedSavedTracks = MapTracks(savedTracks);
        IReadOnlyList<string> playlistNames = [.. playlists.Select(p => p.Name)];

        return mergedArtists.Count == 0
            && mappedTopTracks.Count == 0
            && mappedRecentTracks.Count == 0
            && mappedSavedTracks.Count == 0
            && playlistNames.Count == 0
            ? null
            : new UserListeningSnapshot(
                mergedArtists,
                mappedTopTracks,
                mappedRecentTracks,
                mappedSavedTracks,
                playlistNames);
    }

    private static IReadOnlyList<MusicTrack> MapTracks(IReadOnlyList<SpotifyTrack> tracks) {
        if (tracks.Count == 0) {
            return [];
        }

        var mapped = new List<MusicTrack>(tracks.Count);
        foreach (SpotifyTrack track in tracks) {
            mapped.Add(track.ToMusicTrack());
        }

        return mapped;
    }

    private async Task<IReadOnlyList<T>> SafeFetchAsync<T>(Func<Task<IReadOnlyList<T>>> fetch, string endpointName) {
        try {
            return await fetch().ConfigureAwait(false);
        }
        catch (OperationCanceledException) {
            throw;
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Spotify history fetch failed for {Endpoint}.", endpointName);
            return [];
        }
    }
}
