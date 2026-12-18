using CzytAI.Contracts.Music;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Adapts Spotify playlist extraction and track retrieval to <see cref="IPlaylistSource"/>.
/// </summary>
public sealed class SpotifyPlaylistSource : IPlaylistSource {
    private readonly SpotifyWebApiClient _api;

    public SpotifyPlaylistSource(SpotifyWebApiClient api) {
        _api = api ?? throw new ArgumentNullException(nameof(api));
    }

    public string? TryExtractPlaylistId(string? input) => SpotifyWebApiClient.TryExtractPlaylistId(input);

    public async Task<IReadOnlyList<MusicTrack>> GetPlaylistTracksAsync(
        string playlistId,
        int limit,
        CancellationToken cancellationToken) {
        IReadOnlyList<SpotifyTrack> tracks = await _api.GetPlaylistTracksAsync(playlistId, limit, cancellationToken).ConfigureAwait(false);
        if (tracks.Count == 0) {
            return [];
        }

        var mapped = new List<MusicTrack>(tracks.Count);
        foreach (SpotifyTrack track in tracks) {
            mapped.Add(track.ToMusicTrack());
        }

        return mapped;
    }
}
