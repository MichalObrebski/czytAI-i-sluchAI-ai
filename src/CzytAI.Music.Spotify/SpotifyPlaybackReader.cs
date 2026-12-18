using CzytAI.Contracts.Music;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Adapts <see cref="SpotifyWebApiClient.GetCurrentPlaybackAsync"/> to <see cref="IPlaybackStateReader"/>.
/// </summary>
public sealed class SpotifyPlaybackReader : IPlaybackStateReader {
    private readonly SpotifyWebApiClient _api;

    public SpotifyPlaybackReader(SpotifyWebApiClient api) {
        _api = api ?? throw new ArgumentNullException(nameof(api));
    }

    public async Task<PlaybackSnapshot?> GetCurrentPlaybackAsync(CancellationToken cancellationToken) {
        SpotifyPlaybackSnapshot? snapshot = await _api.GetCurrentPlaybackAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null) {
            return null;
        }

        string? nativeId = string.IsNullOrWhiteSpace(snapshot.TrackId) ? null : snapshot.TrackId;
        string? qualifiedId = nativeId is null ? null : $"{SpotifyMusicProvider.Id}:{nativeId}";
        return new PlaybackSnapshot(
            nativeId,
            qualifiedId,
            snapshot.TrackName,
            snapshot.Artist,
            snapshot.ProgressMs,
            snapshot.DurationMs,
            snapshot.IsPlaying);
    }
}
