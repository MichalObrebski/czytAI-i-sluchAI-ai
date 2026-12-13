using System.Text.Json;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Plays a song immediately on Spotify and sets it as the head of <see cref="SoundtrackQueue"/>.
/// </summary>
public sealed class PlaySpotifySongTool : IAgentTool
{
    private readonly SpotifyWebApiClient _spotify;
    private readonly ISpotifyPlayer _player;
    private readonly RecentTrackHistory _history;
    private readonly SoundtrackQueue _queue;
    private readonly LocalTrackCatalog? _catalog;
    private readonly AiMusicCatalogService? _aiCatalog;

    /// <param name="catalog">Optional; used to name a track given by id. Absent when the catalog database is missing.</param>
    public PlaySpotifySongTool(
        SpotifyWebApiClient spotify,
        ISpotifyPlayer player,
        RecentTrackHistory history,
        SoundtrackQueue queue,
        LocalTrackCatalog? catalog = null,
        AiMusicCatalogService? aiCatalog = null)
    {
        _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _catalog = catalog;
        _aiCatalog = aiCatalog;
    }

    public string Name => "play_spotify_song";

    public string Description =>
        "Starts immediate playback of a single requested song on Spotify (interrupting any current song and resetting the session queue). Use this when the user asks to play a specific single song; use start_soundtrack_queue for fresh-start reading soundtracks.";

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
            },
            page_range = new
            {
                type = "string",
                description = "Optional page label this track scores (e.g. 'p. 1-2' or 'p. 14')."
            },
            reason = new
            {
                type = "string",
                description = "Optional concise 1-sentence reason explaining how this track fits the scene."
            }
        },
        required = new[] { "song_title" }
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        string? title = arguments.GetString("song_title");
        string? trackId = arguments.GetString("track_id");
        string? pageRange = arguments.GetString("page_range");
        string? reason = arguments.GetString("reason");

        if (title is null && trackId is null)
        {
            return "Error: Provide 'track_id' or 'song_title'.";
        }

        var track = await ResolveTrackAsync(_spotify, _catalog, trackId, title, cancellationToken, _aiCatalog);
        if (track is null)
        {
            return $"No song found for '{title}'.";
        }

        if (_aiCatalog is { IsEnabled: true })
        {
            await _aiCatalog.EnsurePoolLoadedAsync(cancellationToken);
            if (!_aiCatalog.IsAllowedInAiMode(track))
            {
                return $"Error: AI-mode is enabled and {track.Label} is not in the verified AI track pool. Call search_ai_catalog and pass an exact track_id from its results.";
            }
        }

        var result = await _player.PlayAsync(track, cancellationToken);
        if (result.Started)
        {
            _history.Record(track);
            _queue.SetNowPlaying(track, pageRange, reason);
        }

        return result.Message;
    }

    internal static async Task<SpotifyTrack?> ResolveTrackAsync(
        SpotifyWebApiClient spotify,
        LocalTrackCatalog? catalog,
        string? trackId,
        string? title,
        CancellationToken cancellationToken,
        AiMusicCatalogService? aiCatalog = null)
    {
        if (trackId is null)
        {
            return await spotify.FindTrackAsync(title!, cancellationToken);
        }

        string id = SpotifyTrack.NormalizeId(trackId);
        if (catalog is not null && catalog.TryGetById(id, out var known))
        {
            return new SpotifyTrack(id, known.TrackName, known.Artists);
        }

        if (aiCatalog is not null && aiCatalog.TryGetTrackById(id, out var aiTrack))
        {
            return aiTrack;
        }

        return new SpotifyTrack(id, title ?? id, Artist: string.Empty);
    }
}
