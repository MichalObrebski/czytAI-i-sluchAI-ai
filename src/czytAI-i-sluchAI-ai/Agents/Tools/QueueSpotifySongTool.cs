using System.Text.Json;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Appends a song to the user's Spotify playback queue without interrupting the currently playing track.
/// </summary>
public sealed class QueueSpotifySongTool : IAgentTool
{
    private readonly SpotifyWebApiClient _spotify;
    private readonly ISpotifyPlayer _player;
    private readonly RecentTrackHistory _history;
    private readonly SoundtrackQueue _queue;
    private readonly LocalTrackCatalog? _catalog;
    private readonly AiMusicCatalogService? _aiCatalog;

    public QueueSpotifySongTool(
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

    public string Name => "queue_spotify_song";

    public string Description =>
        "Appends a single song to the user's Spotify playback queue without interrupting the currently playing song. Use this during incremental page turns or when the user asks to add a track to the queue.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            song_title = new
            {
                type = "string",
                description = "The track title and artist/composer (e.g. 'Gymnopedie No. 1 Erik Satie'). Required when track_id is omitted, and helpful for display when track_id is provided."
            },
            track_id = new
            {
                type = "string",
                description = "Optional Spotify track ID (e.g. from search_local_catalog). When provided, queues this exact track directly without searching."
            },
            page_range = new
            {
                type = "string",
                description = "Optional page label this queued track prepares for (e.g. 'p. 3' or 'p. 4-5')."
            },
            reason = new
            {
                type = "string",
                description = "Optional concise 1-sentence reason explaining how this queued track fits the upcoming scene."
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

        var track = await PlaySpotifySongTool.ResolveTrackAsync(_spotify, _catalog, trackId, title, cancellationToken, _aiCatalog);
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

        var result = await _player.QueueAsync(track, cancellationToken);
        if (result.Started)
        {
            _history.Record(track);
            _queue.Enqueue(track, pageRange, reason);
        }

        return result.Message;
    }
}
