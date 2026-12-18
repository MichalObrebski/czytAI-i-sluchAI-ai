using System.Text.Json;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Music;
using CzytAI.Core.LocalCatalog;
using CzytAI.Core.Music;

namespace CzytAI.Core.Agents.Tools;

/// <summary>
/// Plays a song immediately and sets it as the head of <see cref="SoundtrackQueue"/>.
/// </summary>
public sealed class PlayTrackTool : IAgentTool {
    private readonly IMusicCatalog _musicCatalog;
    private readonly IMusicPlayer _player;
    private readonly RecentTrackHistory _history;
    private readonly SoundtrackQueue _queue;
    private readonly LocalTrackCatalog? _catalog;
    private readonly AiMusicCatalogService? _aiCatalog;

    public PlayTrackTool(
        IMusicCatalog musicCatalog,
        IMusicPlayer player,
        RecentTrackHistory history,
        SoundtrackQueue queue,
        LocalTrackCatalog? catalog = null,
        AiMusicCatalogService? aiCatalog = null) {
        _musicCatalog = musicCatalog ?? throw new ArgumentNullException(nameof(musicCatalog));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _catalog = catalog;
        _aiCatalog = aiCatalog;
    }

    public string Name => "play_track";

    public string Description =>
        "Starts immediate playback of a single requested song (interrupting any current song and resetting the session queue). Use this when the user asks to play a specific single song; use start_soundtrack_queue for fresh-start reading soundtracks.";

    public object ParametersSchema => new {
        type = "object",
        properties = new {
            song_title = new {
                type = "string",
                description = "The track title and artist/composer (e.g. 'Clair de Lune Claude Debussy'). Required when track_id is omitted, and helpful for display when track_id is provided."
            },
            track_id = new {
                type = "string",
                description = "Optional track ID (e.g. from search_local_catalog or search_ai_catalog). When provided, plays this exact track directly without searching."
            },
            segment_label = new {
                type = "string",
                description = "Optional segment or page label this track scores (e.g. 'p. 1-2' or 'p. 14')."
            },
            reason = new {
                type = "string",
                description = "Optional concise 1-sentence reason explaining how this track fits the scene."
            }
        },
        required = new[] { "song_title" }
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
        string? title = arguments.GetString("song_title");
        string? trackId = arguments.GetString("track_id");
        string? segmentLabel = arguments.GetString("segment_label") ?? arguments.GetString("page_range");
        string? reason = arguments.GetString("reason");

        if (title is null && trackId is null) {
            return "Error: Provide 'track_id' or 'song_title'.";
        }

        MusicTrack? track = await TrackResolutionHelper.ResolveTrackAsync(
            _musicCatalog,
            _catalog,
            trackId,
            title,
            cancellationToken,
            _aiCatalog);

        if (track is null) {
            return $"No song found for '{title}'.";
        }

        if (_aiCatalog is { IsEnabled: true }) {
            await _aiCatalog.EnsurePoolLoadedAsync(cancellationToken);
            if (!_aiCatalog.IsAllowedInAiMode(track)) {
                return $"Error: AI-mode is enabled and {track.Label} is not in the verified AI track pool. Call search_ai_catalog and pass an exact track_id from its results.";
            }
        }

        PlaybackResult result = await _player.PlayAsync(track, cancellationToken);
        if (result.Started) {
            _history.Record(track);
            _queue.SetNowPlaying(track, segmentLabel, reason);
        }

        return result.Message;
    }
}
