using System.Text.Json;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Retrieval tool (RAG): finds tracks in the local catalog by genres, audio features and
/// keywords, skipping recently played ones. The model picks one and plays it by id.
/// </summary>
public sealed class SearchLocalCatalogTool : IAgentTool
{
    private readonly LocalTrackCatalog _catalog;
    private readonly RecentTrackHistory _history;
    private readonly UserTasteProfileService _tasteProfile;
    private readonly AiMusicCatalogService? _aiCatalog;

    public SearchLocalCatalogTool(
        LocalTrackCatalog catalog,
        RecentTrackHistory history,
        UserTasteProfileService tasteProfile,
        AiMusicCatalogService? aiCatalog = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
        _aiCatalog = aiCatalog;
    }

    public string Name => "search_local_catalog";

    public string Description =>
        "Retrieves matching songs from the local Spotify dataset (89k+ tracks) using audio features (energy, valence, instrumentalness, acousticness, tempo), genres, and optional keywords. Returns top candidates with exact track_id values ready for play_spotify_song.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            genres = new
            {
                type = "array",
                items = new { type = "string" },
                description = "1 to 3 catalog genre names, e.g. ['ambient', 'piano', 'classical', 'study', 'sleep', 'chill', 'acoustic', 'folk', 'jazz', 'new-age', 'anime', 'disney', 'goth', 'sad', 'romance', 'world-music', 'synth-pop', 'electronic', 'trip-hop', 'metal', 'rock', 'indie', 'opera', 'guitar', 'blues', 'pop-film']."
            },
            energy = new
            {
                type = "number",
                description = "Target intensity from 0.0 (very calm/quiet) to 1.0 (very intense/loud)."
            },
            valence = new
            {
                type = "number",
                description = "Target emotional positivity from 0.0 (dark, melancholic, tense) to 1.0 (bright, warm, joyful)."
            },
            instrumentalness = new
            {
                type = "number",
                description = "Target instrumentalness from 0.0 (vocal) to 1.0 (purely instrumental). Prefer 0.75-0.95 for reading immersion."
            },
            acousticness = new
            {
                type = "number",
                description = "Target acousticness from 0.0 (electronic/synthesized) to 1.0 (acoustic/organic instruments)."
            },
            danceability = new
            {
                type = "number",
                description = "Optional rhythmic regularity from 0.0 to 1.0."
            },
            tempo = new
            {
                type = "number",
                description = "Optional target BPM (e.g. 70 for slow/meditative, 130 for driving/action)."
            },
            keywords = new
            {
                type = "string",
                description = "Optional words to boost/match against track title, artist, album, or genre. Omit for pure mood/audio-feature matching; use only for specific worlds, eras, or themes."
            },
            min_popularity = new
            {
                type = "integer",
                description = "Optional minimum Spotify popularity (0-100, default 25)."
            },
            limit = new
            {
                type = "integer",
                description = "Number of candidate tracks to return (1-15, default 8). Use 10 when selecting multiple cohesive tracks for a soundtrack queue."
            }
        },
        required = Array.Empty<string>()
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (_aiCatalog is { IsEnabled: true })
        {
            return Task.FromResult(
                "AI-mode is currently enabled. Do not use search_local_catalog; call search_ai_catalog instead to select only verified AI-generated tracks on Spotify.");
        }

        var strength = _tasteProfile.Strength;
        bool personalize = strength != PersonalizationStrength.Off;
        bool instrumentalOnly = _tasteProfile.InstrumentalOnly;

        var excludedIds = _history.GetExcludedTrackIds();
        if (personalize)
        {
            excludedIds.UnionWith(_tasteProfile.GetDislikedTrackIds());
        }

        IReadOnlySet<string>? preferredGenres = personalize ? _tasteProfile.GetPreferredGenres() : null;
        IReadOnlySet<string>? preferredArtists = personalize ? _tasteProfile.GetPreferredArtists() : null;
        IReadOnlySet<string>? dislikedArtists = personalize ? _tasteProfile.GetDislikedArtists() : null;
        float? preferredAcousticness = personalize ? _tasteProfile.PreferredAcousticness : null;

        float? instrumentalness = arguments.GetFloat("instrumentalness");
        if (instrumentalOnly)
        {
            instrumentalness = Math.Max(instrumentalness ?? 0.90f, 0.88f);
        }

        var query = new LocalCatalogQuery(
            Genres: arguments.GetStringList("genres"),
            Energy: arguments.GetFloat("energy"),
            Valence: arguments.GetFloat("valence"),
            Instrumentalness: instrumentalness,
            Acousticness: arguments.GetFloat("acousticness"),
            Danceability: arguments.GetFloat("danceability"),
            Tempo: arguments.GetFloat("tempo"),
            Keywords: arguments.GetString("keywords"),
            MinPopularity: arguments.GetInt("min_popularity") ?? 25,
            Limit: arguments.GetInt("limit") ?? 8,
            ExcludedTrackIds: excludedIds,
            ExcludedArtists: _history.GetRecentArtists(),
            PreferredGenres: preferredGenres,
            PreferredArtists: preferredArtists,
            DislikedArtists: dislikedArtists,
            PreferredAcousticness: preferredAcousticness,
            PersonalizationWeight: _tasteProfile.GetCatalogPersonalizationWeight(),
            InstrumentalOnly: instrumentalOnly);

        var matches = _catalog.Search(query);
        if (matches.Count == 0)
        {
            return Task.FromResult("No matching tracks found in the local catalog.");
        }

        var payload = matches.Select(t => new
        {
            track_id = t.TrackId,
            track_name = t.TrackName,
            artists = t.Artists,
            album = t.AlbumName,
            genres = t.Genres.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToArray(),
            popularity = t.Popularity,
            energy = Math.Round(t.Energy, 2),
            valence = Math.Round(t.Valence, 2),
            instrumentalness = Math.Round(t.Instrumentalness, 2),
            acousticness = Math.Round(t.Acousticness, 2),
            tempo = Math.Round(t.Tempo, 0),
            taste_match = personalize ? GetTasteMatchLabel(t, preferredArtists, preferredGenres) : null
        });

        return Task.FromResult(JsonSerializer.Serialize(payload));
    }

    private static string? GetTasteMatchLabel(
        LocalTrack track,
        IReadOnlySet<string>? preferredArtists,
        IReadOnlySet<string>? preferredGenres)
    {
        string primaryArtist = SpotifyTrack.PrimaryArtistOf(track.Artists);
        bool artistMatch = preferredArtists is { Count: > 0 }
            && primaryArtist.Length > 0
            && preferredArtists.Contains(primaryArtist);
        bool genreMatch = preferredGenres is { Count: > 0 }
            && track.Genres.Any(preferredGenres.Contains);

        return (artistMatch, genreMatch) switch
        {
            (true, true) => "favorite_artist+genre",
            (true, false) => "favorite_artist",
            (false, true) => "preferred_genre",
            _ => null
        };
    }
}
