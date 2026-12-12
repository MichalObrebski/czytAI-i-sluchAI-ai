using System.Text.Json;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Plays a song: either an exact track (by id, usually from <see cref="SearchLocalCatalogTool"/>)
/// or the best Spotify search match for a title. Where it plays depends on the
/// <see cref="ISpotifyPlayer"/> chosen in App.
/// </summary>
public sealed class PlaySpotifySongTool : IAgentTool
{
    private readonly SpotifyWebApiClient _spotify;
    private readonly ISpotifyPlayer _player;
    private readonly RecentTrackHistory _history;
    private readonly LocalTrackCatalog? _catalog;

    /// <param name="catalog">Optional; used to name a track given by id. Absent when the catalog database is missing.</param>
    public PlaySpotifySongTool(
        SpotifyWebApiClient spotify,
        ISpotifyPlayer player,
        RecentTrackHistory history,
        LocalTrackCatalog? catalog = null)
    {
        _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _catalog = catalog;
    }

    public string Name => "play_spotify_song";

    public string Description => "Plays a song on Spotify. Pass track_id (from search_local_catalog) for direct exact playback, or song_title to search Spotify.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            song_title = new
            {
                type = "string",
                description = "The track title and artist/composer (e.g. 'Clair de Lune Claude Debussy'). Required when track_id is omitted, and helpful for display when track_id is provided."
            },
            track_id = new
            {
                type = "string",
                description = "Optional Spotify track ID (e.g. from search_local_catalog). When provided, plays this exact track directly without searching."
            }
        },
        required = new[] { "song_title" }
    };

    // Starts playback: not read-only, but nothing is lost, so clients need not treat it as destructive.
    public AgentToolHints Hints { get; } = new("Play song on Spotify", ReadOnly: false, OpenWorld: true);

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        string? title = arguments.GetString("song_title");
        string? trackId = arguments.GetString("track_id");
        if (title is null && trackId is null)
        {
            throw new ArgumentException("Provide 'track_id' or 'song_title'.");
        }

        var track = trackId is not null
            ? ResolveById(trackId, title)
            : await _spotify.FindTrackAsync(title!, cancellationToken);
        if (track is null)
        {
            return $"No song found for '{title}'.";
        }

        var result = await _player.PlayAsync(track, cancellationToken);
        if (!result.Started)
        {
            throw new InvalidOperationException(result.Message);
        }

        // Remembered so the model does not suggest the same track or artist again soon.
        _history.Record(track);
        return result.Message;
    }

    /// <summary>
    /// Builds a track from its id without a search. The name comes from the local catalog,
    /// or from the title the model passed when the catalog does not know the id.
    /// </summary>
    private SpotifyTrack ResolveById(string trackId, string? title)
    {
        string id = SpotifyTrack.NormalizeId(trackId);
        return _catalog is not null && _catalog.TryGetById(id, out var known)
            ? new SpotifyTrack(id, known.TrackName, known.Artists)
            : new SpotifyTrack(id, title ?? id, Artist: string.Empty);
    }
}
