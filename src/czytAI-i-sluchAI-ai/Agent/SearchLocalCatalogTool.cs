using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using czytAI_i_sluchAI_ai.Spotify;

namespace czytAI_i_sluchAI_ai.Agent;

/// <summary>
/// RAG retrieval tool that queries the local Spotify CSV catalog by genres, audio features, and keywords.
/// </summary>
public sealed class SearchLocalCatalogTool : IAgentTool
{
    private readonly SpotifyCatalog _catalog;
    private readonly RecentTrackHistory? _recentHistory;

    public SearchLocalCatalogTool(SpotifyCatalog catalog, RecentTrackHistory? recentHistory = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _recentHistory = recentHistory;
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
                description = "1 to 3 CSV genre names, e.g. ['ambient', 'piano', 'classical', 'study', 'sleep', 'chill', 'acoustic', 'folk', 'jazz', 'new-age', 'anime', 'disney', 'goth', 'sad', 'romance', 'world-music', 'synth-pop', 'electronic', 'trip-hop', 'metal', 'rock', 'indie', 'opera', 'guitar', 'blues', 'pop-film']."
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
                description = "Optional words to boost/match against track title, artist, album, or genre."
            },
            min_popularity = new
            {
                type = "integer",
                description = "Optional minimum Spotify popularity (0-100, default 25)."
            },
            limit = new
            {
                type = "integer",
                description = "Number of candidate tracks to return (1-15, default 8)."
            }
        },
        required = Array.Empty<string>()
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var genres = ReadStringList(arguments, "genres");
        var query = new SpotifyCatalogQuery(
            Genres: genres,
            Energy: ReadFloat(arguments, "energy"),
            Valence: ReadFloat(arguments, "valence"),
            Instrumentalness: ReadFloat(arguments, "instrumentalness"),
            Acousticness: ReadFloat(arguments, "acousticness"),
            Danceability: ReadFloat(arguments, "danceability"),
            Tempo: ReadFloat(arguments, "tempo"),
            Keywords: ReadString(arguments, "keywords"),
            MinPopularity: ReadInt(arguments, "min_popularity") ?? 25,
            Limit: ReadInt(arguments, "limit") ?? 8,
            ExcludedTrackIds: _recentHistory?.GetExcludedTrackIds(),
            ExcludedArtists: _recentHistory?.GetRecentArtists());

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

    private static List<string>? ReadStringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? val = item.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    list.Add(val.Trim());
                }
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static float? ReadFloat(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float f))
        {
            return f;
        }

        return null;
    }

    private static int? ReadInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int i))
        {
            return i;
        }

        return null;
    }
}
