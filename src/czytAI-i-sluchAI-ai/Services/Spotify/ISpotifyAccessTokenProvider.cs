namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Supplies a valid Spotify access token. Callers ask for a token before every request
/// instead of keeping one, so an expired token is renewed transparently.
/// </summary>
public interface ISpotifyAccessTokenProvider
{
    /// <param name="forceRefresh">
    /// Skips the cached token and gets a new one. Used after Spotify rejects a token
    /// (401) that looked valid, for example because it was revoked.
    /// </param>
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default, bool forceRefresh = false);
}
