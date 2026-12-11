namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Supplies a valid Spotify access token. Callers ask for a token before every request
/// instead of keeping one, so an expired token is renewed transparently.
/// </summary>
public interface ISpotifyAccessTokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}
