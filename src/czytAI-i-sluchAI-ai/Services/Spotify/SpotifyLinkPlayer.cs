using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Opens the track on this computer through a link: in the Spotify desktop app when it is
/// installed, otherwise in the web player in the default browser.
/// </summary>
/// <remarks>
/// Needs no user sign-in and no Premium account, so it works with the app-only
/// (client credentials) token. It cannot play on other devices such as a phone.
/// </remarks>
public sealed class SpotifyLinkPlayer : ISpotifyPlayer
{
    private readonly ILogger<SpotifyLinkPlayer> _logger;

    public SpotifyLinkPlayer(ILogger<SpotifyLinkPlayer>? logger = null)
    {
        _logger = logger ?? NullLogger<SpotifyLinkPlayer>.Instance;
    }

    public Task<PlaybackResult> PlayAsync(SpotifyTrack track, CancellationToken cancellationToken)
    {
        // Without the desktop app, a spotify: link makes Windows offer the Microsoft Store,
        // so the web player link is used instead.
        bool useDesktopApp = SpotifyDesktopApp.IsInstalled();
        _logger.LogInformation(
            "Spotify: opening {Track} in the {Target}.",
            track.Label,
            useDesktopApp ? "desktop app" : "web player (desktop app not installed)");

        Process.Start(new ProcessStartInfo
        {
            FileName = useDesktopApp ? track.AppUri : track.WebUrl,
            UseShellExecute = true
        });

        return Task.FromResult(new PlaybackResult(
            Started: true,
            useDesktopApp
                ? $"Successfully launched Spotify and playing {track.Label}."
                : $"Opened {track.Label} in the Spotify web player in the browser (the Spotify desktop app is not installed)."));
    }

    public async Task<PlaybackResult> PlayQueueAsync(IReadOnlyList<SpotifyTrack> tracks, CancellationToken cancellationToken)
    {
        if (tracks.Count == 0)
        {
            return new PlaybackResult(false, "No tracks were provided to play.");
        }

        PlaybackResult firstResult = await PlayAsync(tracks[0], cancellationToken);
        if (tracks.Count == 1)
        {
            return firstResult;
        }

        return new PlaybackResult(
            firstResult.Started,
            $"{firstResult.Message} (Note: multi-track context playback requires Spotify Connect playback with Web API + Premium.)");
    }

    public Task<PlaybackResult> QueueAsync(SpotifyTrack track, CancellationToken cancellationToken)
    {
        return Task.FromResult(new PlaybackResult(
            Started: false,
            $"Could not queue {track.Label}: queueing tracks requires Spotify Connect playback (Web API + Premium)."));
    }

    public Task ClearQueueAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
