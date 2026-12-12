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

    public SearchLocalCatalogTool(LocalTrackCatalog catalog, RecentTrackHistory history)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _history = history ?? throw new ArgumentNullException(nameof(history));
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
        var query = new LocalCatalogQuery(
            Genres: arguments.GetStringList("genres"),
            Energy: arguments.GetFloat("energy"),
            Valence: arguments.GetFloat("valence"),
            Instrumentalness: arguments.GetFloat("instrumentalness"),
            Acousticness: arguments.GetFloat("acousticness"),
            Danceability: arguments.GetFloat("danceability"),
            Tempo: arguments.GetFloat("tempo"),
            Keywords: arguments.GetString("keywords"),
            MinPopularity: arguments.GetInt("min_popularity") ?? 25,
            Limit: arguments.GetInt("limit") ?? 8,
            ExcludedTrackIds: _history.GetExcludedTrackIds(),
            ExcludedArtists: _history.GetRecentArtists());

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
            tempo = Math.Round(t.Tempo, 0)
        });

        return Task.FromResult(JsonSerializer.Serialize(payload));
    }
}
