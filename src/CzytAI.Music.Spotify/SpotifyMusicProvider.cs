using CzytAI.Contracts.Music;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Spotify music provider descriptor and startup initializer.
/// </summary>
public sealed class SpotifyMusicProvider : IMusicProvider {
    public const string Id = "spotify";

    private readonly ISpotifyAccessTokenProvider _tokenProvider;

    public SpotifyMusicProvider(ISpotifyAccessTokenProvider tokenProvider) {
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
    }

    public string ProviderId => Id;

    public string DisplayName => "Spotify";

    public string PromptAddendum =>
        """
        ACTIVE MUSIC PROVIDER: Spotify
        - Tracks are resolved and played on Spotify (track IDs are Spotify IDs or `spotify:track:` URIs).
        - If `search_local_catalog` does not return an ideal match for the scene or listener taste, you may choose real tracks directly and let the music tools resolve them on Spotify.
        """;

    public async Task InitializeAsync(CancellationToken cancellationToken = default) {
        _ = await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
    }
}
