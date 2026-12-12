namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Creates the real token provider only when the first token is needed.
/// </summary>
/// <remarks>
/// Creating a provider reads the Spotify keys and fails when they are missing. Deferring that
/// keeps every class that only holds the provider constructible without keys, so a missing
/// key fails the Spotify call that needs it rather than every tool. The MCP server, for
/// example, still lists all its tools and serves the ones that do not use Spotify.
/// </remarks>
public sealed class DeferredSpotifyAccessTokenProvider : ISpotifyAccessTokenProvider
{
    // PublicationOnly: a failed creation is not cached, so it is retried on the next call.
    private readonly Lazy<ISpotifyAccessTokenProvider> _provider;

    public DeferredSpotifyAccessTokenProvider(Func<ISpotifyAccessTokenProvider> createProvider)
    {
        ArgumentNullException.ThrowIfNull(createProvider);
        _provider = new Lazy<ISpotifyAccessTokenProvider>(createProvider, LazyThreadSafetyMode.PublicationOnly);
    }

    public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default, bool forceRefresh = false) =>
        _provider.Value.GetAccessTokenAsync(cancellationToken, forceRefresh);
}
