using System.Diagnostics;
using System.Text.Json;
using czytAI_i_sluchAI_ai.Services.Spotify;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Finds a song on Spotify and opens it on this computer: in the Spotify desktop app when it
/// is installed, otherwise in the Spotify web player in the default browser.
/// </summary>
/// <remarks>
/// The song is opened through a link, not started through the Web API. Starting playback on a
/// chosen device (such as a phone) would need a user sign-in and a Premium account, which the
/// app-only token used here does not provide.
/// </remarks>
public sealed class PlaySpotifySongTool : IAgentTool
{
    private readonly SpotifyCatalog _catalog;
    private readonly ILogger<PlaySpotifySongTool> _logger;

    public PlaySpotifySongTool(SpotifyCatalog catalog, ILogger<PlaySpotifySongTool>? logger = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _logger = logger ?? NullLogger<PlaySpotifySongTool>.Instance;
    }

    public string Name => "play_spotify_song";

    public string Description => "Searches for a song by title and opens it in Spotify on this computer (the desktop app, or the web player if the app is not installed).";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            song_title = new
            {
                type = "string",
                description = "The title of the song to play. If the user only asked for a mood or genre, make up a fitting, popular song title yourself and put it here."
            }
        },
        required = new[] { "song_title" }
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (!arguments.TryGetProperty("song_title", out var queryElement) || string.IsNullOrWhiteSpace(queryElement.GetString()))
        {
            return "Error: Missing 'song_title' parameter.";
        }

        string query = queryElement.GetString()!;

        // Errors are reported to the model by Agent, like for every other tool.
        var track = await _catalog.FindTrackAsync(query, cancellationToken);
        if (track is null)
        {
            return $"No song found for '{query}'.";
        }

        // Without the desktop app, a spotify: link makes Windows offer the Microsoft Store,
        // so the web player link is used instead.
        bool useDesktopApp = SpotifyDesktopApp.IsInstalled();
        _logger.LogInformation(
            "Spotify: opening '{Name}' by {Artist} in the {Target}.",
            track.Name,
            track.Artist,
            useDesktopApp ? "desktop app" : "web player (desktop app not installed)");

        Process.Start(new ProcessStartInfo
        {
            FileName = useDesktopApp ? track.AppUri : track.WebUrl,
            UseShellExecute = true
        });

        return useDesktopApp
            ? $"Successfully launched Spotify and playing '{track.Name}' by {track.Artist}."
            : $"Opened '{track.Name}' by {track.Artist} in the Spotify web player in the browser (the Spotify desktop app is not installed).";
    }
}
