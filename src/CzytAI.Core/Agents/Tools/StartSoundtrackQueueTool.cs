using System.Text.Json;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Music;
using CzytAI.Core.LocalCatalog;
using CzytAI.Core.Music;

namespace CzytAI.Core.Agents.Tools;

/// <summary>
/// Starts playback of track 1 and loads tracks 2..N into the music player's playback context queue in one call,
/// replacing any previous soundtrack cleanly.
/// </summary>
public sealed class StartSoundtrackQueueTool : IAgentTool {
    private const int MaxTracksPerBatch = 5;

    private readonly IMusicCatalog _musicCatalog;
    private readonly IMusicPlayer _player;
    private readonly RecentTrackHistory _history;
    private readonly SoundtrackQueue _queue;
    private readonly LocalTrackCatalog? _catalog;
    private readonly AiMusicCatalogService? _aiCatalog;

    public StartSoundtrackQueueTool(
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

    public string Name => "start_soundtrack_queue";

    public string Description =>
        "Starts immediate playback of track 1 and loads tracks 2..N as the playback context queue in a single call, replacing any previous soundtrack cleanly. Use this for fresh starts (new work, section jump, or manual re-score).";

    public object ParametersSchema => new {
        type = "object",
        properties = new {
            tracks = new {
                type = "array",
                description = "Ordered list of 1 to 5 tracks. Track 1 starts playing immediately; tracks 2..N load behind it in the playback queue.",
                items = new {
                    type = "object",
                    properties = new {
                        song_title = new {
                            type = "string",
                            description = "The track title and artist/composer (e.g. 'Clair de Lune Claude Debussy')."
                        },
                        track_id = new {
                            type = "string",
                            description = "Optional track ID (e.g. from search_local_catalog or search_ai_catalog). When provided, plays this exact track directly without searching."
                        },
                        segment_label = new {
                            type = "string",
                            description = "Segment or page label this track scores (e.g. 'p. 1', 'p. 2-3', or 'Chapter 2')."
                        },
                        reason = new {
                            type = "string",
                            description = "Concise 1-sentence reason explaining how this track fits the scene or mood."
                        }
                    },
                    required = new[] { "song_title" }
                }
            }
        },
        required = new[] { "tracks" }
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
        if (!arguments.TryGetProperty("tracks", out JsonElement tracksElement) || tracksElement.ValueKind != JsonValueKind.Array) {
            return "Error: Provide a 'tracks' array containing 1 to 5 track objects.";
        }

        bool aiModeActive = _aiCatalog is { IsEnabled: true };
        if (aiModeActive) {
            await _aiCatalog!.EnsurePoolLoadedAsync(cancellationToken);
        }

        var resolvedTracks = new List<MusicTrack>();
        var queueItems = new List<QueuedTrackItem>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var unresolvedTitles = new List<string>();
        var rejectedNonAiTitles = new List<string>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach (JsonElement item in tracksElement.EnumerateArray()) {
            if (resolvedTracks.Count >= MaxTracksPerBatch) {
                break;
            }

            if (item.ValueKind != JsonValueKind.Object) {
                continue;
            }

            string? title = item.GetString("song_title");
            string? trackId = item.GetString("track_id");
            string? segmentLabel = item.GetString("segment_label") ?? item.GetString("page_range");
            string? reason = item.GetString("reason");

            if (title is null && trackId is null) {
                continue;
            }

            MusicTrack? track = await TrackResolutionHelper.ResolveTrackAsync(
                _musicCatalog,
                _catalog,
                trackId,
                title,
                cancellationToken,
                _aiCatalog);

            if (track is null) {
                if (title is not null) {
                    unresolvedTitles.Add(title);
                }
                continue;
            }

            if (aiModeActive && !_aiCatalog!.IsAllowedInAiMode(track)) {
                rejectedNonAiTitles.Add(track.Label);
                continue;
            }

            if (!seenIds.Add(track.QualifiedId)) {
                continue;
            }

            bool isFirst = resolvedTracks.Count == 0;
            resolvedTracks.Add(track);
            queueItems.Add(new QueuedTrackItem(
                track,
                segmentLabel ?? string.Empty,
                reason ?? string.Empty,
                IsNowPlaying: isFirst,
                now));
        }

        if (resolvedTracks.Count == 0) {
            return rejectedNonAiTitles.Count > 0
                ? $"Error: AI-mode is enabled and none of the requested tracks are in the verified AI track pool ({string.Join(", ", rejectedNonAiTitles)}). Call search_ai_catalog and pass exact track_id values from its results."
                : unresolvedTitles.Count > 0
                ? $"Error: Could not find any of the requested songs ({string.Join(", ", unresolvedTitles)})."
                : "Error: Provide at least one valid track in 'tracks'.";
        }

        PlaybackResult result = await _player.PlayQueueAsync(resolvedTracks, cancellationToken);
        if (result.Started) {
            foreach (MusicTrack track in resolvedTracks) {
                _history.Record(track);
            }

            _queue.SetQueue(queueItems);
        }

        if (unresolvedTitles.Count > 0 || rejectedNonAiTitles.Count > 0) {
            var notes = new List<string>();
            if (unresolvedTitles.Count > 0) {
                notes.Add($"Could not resolve: {string.Join(", ", unresolvedTitles)}.");
            }

            if (rejectedNonAiTitles.Count > 0) {
                notes.Add($"Skipped non-AI tracks in AI-mode: {string.Join(", ", rejectedNonAiTitles)}.");
            }

            return $"{result.Message} ({string.Join(" ", notes)})";
        }

        return result.Message;
    }
}
