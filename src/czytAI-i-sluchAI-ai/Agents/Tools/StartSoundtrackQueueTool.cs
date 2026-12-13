using System.Text.Json;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Starts playback of track 1 and loads tracks 2..N into Spotify's playback context queue in one call,
/// replacing any previous PDF/chapter soundtrack cleanly.
/// </summary>
public sealed class StartSoundtrackQueueTool : IAgentTool
{
    private const int MaxTracksPerBatch = 5;

    private readonly SpotifyWebApiClient _spotify;
    private readonly ISpotifyPlayer _player;
    private readonly RecentTrackHistory _history;
    private readonly SoundtrackQueue _queue;
    private readonly LocalTrackCatalog? _catalog;
    private readonly AiMusicCatalogService? _aiCatalog;

    public StartSoundtrackQueueTool(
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

    public string Name => "start_soundtrack_queue";

    public string Description =>
        "Starts immediate playback of track 1 and loads tracks 2..N as Spotify's playback context queue in a single call, replacing any previous book/chapter soundtrack cleanly. Use this for fresh starts (new PDF, chapter jump, or manual re-score).";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            tracks = new
            {
                type = "array",
                description = "Ordered list of 1 to 5 tracks. Track 1 starts playing immediately; tracks 2..N load behind it in Spotify's context queue.",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        song_title = new
                        {
                            type = "string",
                            description = "The track title and artist/composer (e.g. 'Clair de Lune Claude Debussy')."
                        },
                        track_id = new
                        {
                            type = "string",
                            description = "Optional Spotify track ID (e.g. from search_local_catalog). When provided, plays this exact track directly without searching."
                        },
                        page_range = new
                        {
                            type = "string",
                            description = "Page label this track scores (e.g. 'p. 1' or 'p. 2-3')."
                        },
                        reason = new
                        {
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

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (!arguments.TryGetProperty("tracks", out var tracksElement) || tracksElement.ValueKind != JsonValueKind.Array)
        {
            return "Error: Provide a 'tracks' array containing 1 to 5 track objects.";
        }

        bool aiModeActive = _aiCatalog is { IsEnabled: true };
        if (aiModeActive)
        {
            await _aiCatalog!.EnsurePoolLoadedAsync(cancellationToken);
        }

        var resolvedTracks = new List<SpotifyTrack>();
        var queueItems = new List<QueuedTrackItem>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var unresolvedTitles = new List<string>();
        var rejectedNonAiTitles = new List<string>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach (JsonElement item in tracksElement.EnumerateArray())
        {
            if (resolvedTracks.Count >= MaxTracksPerBatch)
            {
                break;
            }

            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? title = item.GetString("song_title");
            string? trackId = item.GetString("track_id");
            string? pageRange = item.GetString("page_range");
            string? reason = item.GetString("reason");

            if (title is null && trackId is null)
            {
                continue;
            }

            var track = await PlaySpotifySongTool.ResolveTrackAsync(_spotify, _catalog, trackId, title, cancellationToken, _aiCatalog);
            if (track is null)
            {
                if (title is not null)
                {
                    unresolvedTitles.Add(title);
                }
                continue;
            }

            if (aiModeActive && !_aiCatalog!.IsAllowedInAiMode(track))
            {
                rejectedNonAiTitles.Add(track.Label);
                continue;
            }

            if (!seenIds.Add(track.Id))
            {
                continue;
            }

            bool isFirst = resolvedTracks.Count == 0;
            resolvedTracks.Add(track);
            queueItems.Add(new QueuedTrackItem(
                track,
                pageRange ?? string.Empty,
                reason ?? string.Empty,
                IsNowPlaying: isFirst,
                now));
        }

        if (resolvedTracks.Count == 0)
        {
            if (rejectedNonAiTitles.Count > 0)
            {
                return $"Error: AI-mode is enabled and none of the requested tracks are in the verified AI track pool ({string.Join(", ", rejectedNonAiTitles)}). Call search_ai_catalog and pass exact track_id values from its results.";
            }

            return unresolvedTitles.Count > 0
                ? $"Error: Could not find any of the requested songs on Spotify ({string.Join(", ", unresolvedTitles)})."
                : "Error: Provide at least one valid track in 'tracks'.";
        }

        var result = await _player.PlayQueueAsync(resolvedTracks, cancellationToken);
        if (result.Started)
        {
            foreach (var track in resolvedTracks)
            {
                _history.Record(track);
            }

            _queue.SetQueue(queueItems);
        }

        if (unresolvedTitles.Count > 0 || rejectedNonAiTitles.Count > 0)
        {
            var notes = new List<string>();
            if (unresolvedTitles.Count > 0)
            {
                notes.Add($"Could not resolve: {string.Join(", ", unresolvedTitles)}.");
            }

            if (rejectedNonAiTitles.Count > 0)
            {
                notes.Add($"Skipped non-AI tracks in AI-mode: {string.Join(", ", rejectedNonAiTitles)}.");
            }

            return $"{result.Message} ({string.Join(" ", notes)})";
        }

        return result.Message;
    }
}
