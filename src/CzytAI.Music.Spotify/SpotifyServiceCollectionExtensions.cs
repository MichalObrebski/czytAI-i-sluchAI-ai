using System.Net.Http;

using CzytAI.Contracts.Music;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Startup DI registration helpers for Spotify Connect and Spotify Link playback modes.
/// </summary>
public static class SpotifyServiceCollectionExtensions {
    /// <summary>
    /// Registers Spotify Connect playback (PKCE user OAuth + Web API player, catalog,
    /// playback state reader, listening history source, and playlist source).
    /// </summary>
    public static IServiceCollection AddSpotifyConnect(
        this IServiceCollection services,
        string clientId,
        string? redirectUri = null,
        string? deviceId = null,
        string? tokenCachePath = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        services.TryAddSingleton(_ => new HttpClient());
        services.AddSingleton<ISpotifyAccessTokenProvider>(sp => new SpotifyUserAuthenticator(
            sp.GetRequiredService<HttpClient>(),
            clientId,
            redirectUri,
            tokenCachePath,
            sp.GetService<ILogger<SpotifyUserAuthenticator>>()));
        services.AddSingleton<SpotifyWebApiClient>();
        services.AddSingleton<IMusicPlayer>(sp => new SpotifyConnectPlayer(
            sp.GetRequiredService<SpotifyWebApiClient>(),
            deviceId,
            sp.GetService<ILogger<SpotifyConnectPlayer>>()));
        services.AddSingleton<IMusicCatalog, SpotifyCatalogAdapter>();
        services.AddSingleton<IPlaybackStateReader, SpotifyPlaybackReader>();
        services.AddSingleton<IUserListeningHistorySource, SpotifyHistorySource>();
        services.AddSingleton<IPlaylistSource, SpotifyPlaylistSource>();
        services.AddSingleton<IMusicProvider, SpotifyMusicProvider>();

        return services;
    }

    /// <summary>
    /// Registers Spotify Link playback (Client Credentials token + desktop/web-player link launcher,
    /// catalog, and playlist source). Does not register user-scoped playback/history readers.
    /// </summary>
    public static IServiceCollection AddSpotifyLink(
        this IServiceCollection services,
        string clientId,
        string clientSecret) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecret);

        services.TryAddSingleton(_ => new HttpClient());
        services.AddSingleton<ISpotifyAccessTokenProvider>(sp => new SpotifyClientCredentialsTokenProvider(
            clientId,
            clientSecret,
            sp.GetRequiredService<HttpClient>()));
        services.AddSingleton<SpotifyWebApiClient>();
        services.AddSingleton<IMusicPlayer>(sp => new SpotifyLinkPlayer(
            sp.GetService<ILogger<SpotifyLinkPlayer>>()));
        services.AddSingleton<IMusicCatalog, SpotifyCatalogAdapter>();
        services.AddSingleton<IPlaylistSource, SpotifyPlaylistSource>();
        services.AddSingleton<IMusicProvider, SpotifyMusicProvider>();

        return services;
    }
}
