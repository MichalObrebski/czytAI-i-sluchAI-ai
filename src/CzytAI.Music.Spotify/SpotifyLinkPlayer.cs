using System.Diagnostics;

using CzytAI.Contracts.Music;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Opens the track on this computer through a link: in the Spotify desktop app when it is
/// installed, otherwise in the web player in the default browser.
/// </summary>
/// <remarks>
/// Needs no user sign-in and no Premium account, so it works with the app-only
/// (client credentials) token. It cannot play on other devices such as a phone.
/// </remarks>
public sealed class SpotifyLinkPlayer : IMusicPlayer {
    private readonly ILogger<SpotifyLinkPlayer> _logger;

    public SpotifyLinkPlayer(ILogger<SpotifyLinkPlayer>? logger = null) {
        _logger = logger ?? NullLogger<SpotifyLinkPlayer>.Instance;
    }

    public Task<PlaybackResult> PlayAsync(MusicTrack track, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(track);

        // Without the desktop app, a spotify: link makes Windows offer the Microsoft Store,
        // so the web player link is used instead.
        bool useDesktopApp = SpotifyDesktopApp.IsInstalled();
        string nativeId = MusicTrack.StripProviderPrefix(track.NativeId);
        string appUri = $"spotify:track:{nativeId}";
        string webUrl = !string.IsNullOrWhiteSpace(track.ExternalUrl)
            ? track.ExternalUrl
            : $"https://open.spotify.com/track/{nativeId}";

        _logger.LogInformation(
            "Spotify: opening {Track} in the {Target}.",
            track.Label,
            useDesktopApp ? "desktop app" : "web player (desktop app not installed)");

        Process.Start(new ProcessStartInfo {
            FileName = useDesktopApp ? appUri : webUrl,
            UseShellExecute = true
        });

        return Task.FromResult(new PlaybackResult(
            Started: true,
            useDesktopApp
                ? $"Successfully launched Spotify and playing {track.Label}."
                : $"Opened {track.Label} in the Spotify web player in the browser (the Spotify desktop app is not installed)."));
    }

    public async Task<PlaybackResult> PlayQueueAsync(IReadOnlyList<MusicTrack> tracks, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(tracks);
        if (tracks.Count == 0) {
            return new PlaybackResult(false, "No tracks were provided to play.");
        }

        PlaybackResult firstResult = await PlayAsync(tracks[0], cancellationToken);
        return tracks.Count == 1
            ? firstResult
            : new PlaybackResult(
                firstResult.Started,
                $"{firstResult.Message} (Note: multi-track context playback requires Spotify Connect playback with Web API + Premium.)");
    }

    public Task<PlaybackResult> QueueAsync(MusicTrack track, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(track);
        return Task.FromResult(new PlaybackResult(
            Started: false,
            $"Could not queue {track.Label}: queueing tracks requires Spotify Connect playback (Web API + Premium)."));
    }

    public Task ClearQueueAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
