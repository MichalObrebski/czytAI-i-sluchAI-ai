using System.Text.Json;

using CzytAI.Contracts.Agents;
using CzytAI.Core.Music;

namespace CzytAI.Core.Agents.Tools;

/// <summary>
/// Retrieval tool for AI-mode: returns verified AI-generated tracks from curated AI artists
/// and user-configured AI playlists, matching the active AI style filter and scene mood.
/// </summary>
public sealed class SearchAiCatalogTool : IAgentTool {
    private readonly AiMusicCatalogService _aiCatalog;
    private readonly RecentTrackHistory _history;
    private readonly UserTasteProfileService _tasteProfile;

    public SearchAiCatalogTool(
        AiMusicCatalogService aiCatalog,
        RecentTrackHistory history,
        UserTasteProfileService tasteProfile) {
        _aiCatalog = aiCatalog ?? throw new ArgumentNullException(nameof(aiCatalog));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
    }

    public string Name => "search_ai_catalog";

    public string Description =>
        "Retrieves verified AI-generated tracks (from confirmed AI artists and user-configured AI playlists) filtered by the active AI-mode style and matching scene mood or keywords. Required discovery tool whenever AI-mode is active.";

    public object ParametersSchema => new {
        type = "object",
        properties = new {
            mood_or_style = new {
                type = "string",
                description = "Desired mood, pacing, or vibe for the passage (e.g. 'gritty outlaw ballad', 'calm focus ambient', 'dark intense rock')."
            },
            keywords = new {
                type = "string",
                description = "Optional extra keywords to match track titles, artists, or subgenres."
            },
            limit = new {
                type = "integer",
                description = "Number of candidate AI tracks to return (1-20, default 10)."
            }
        },
        required = Array.Empty<string>()
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
        await _aiCatalog.EnsurePoolLoadedAsync(cancellationToken);

        HashSet<string> excludedIds = _history.GetExcludedTrackIds();
        if (_tasteProfile.Strength != PersonalizationStrength.Off) {
            excludedIds.UnionWith(_tasteProfile.GetDislikedTrackIds());
        }

        HashSet<string> excludedCanonicalKeys = _history.GetExcludedCanonicalKeys();

        string? moodOrStyle = arguments.GetString("mood_or_style");
        string? keywords = arguments.GetString("keywords");
        int limit = arguments.GetInt("limit") ?? 10;

        IReadOnlyList<AiCatalogTrack> matches = _aiCatalog.Search(
            moodOrStyle,
            keywords,
            excludedIds,
            _history.GetRecentArtists(),
            _tasteProfile.InstrumentalOnly,
            limit,
            excludedCanonicalKeys);

        if (matches.Count == 0) {
            return _aiCatalog.SelectedStyle == AiMusicStyle.PlaylistsOnly
                ? "No tracks found in Custom Playlists Only mode. Paste one or more valid public AI playlist URLs in Settings under AI-mode, or switch the AI style back to Any AI Style or a specific genre (like Country)."
                : $"No verified AI-generated tracks were loaded for style '{AiMusicCatalogService.GetStyleDisplayName(_aiCatalog.SelectedStyle)}'. Try refreshing the AI pool in Settings or adding a custom AI playlist.";
        }

        var payload = matches.Select(t => new {
            track_id = t.TrackId,
            track_name = t.TrackName,
            artists = t.Artists,
            style = AiMusicCatalogService.GetStyleDisplayName(t.Style),
            genres = t.Genres,
            mood = t.Mood,
            source = t.Source
        });

        return JsonSerializer.Serialize(payload);
    }
}
