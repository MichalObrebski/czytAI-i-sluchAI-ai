using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Services.LocalCatalog;

/// <summary>
/// A track of the local catalog with its Spotify audio features. Unless noted, features use
/// a 0–1 scale; <see cref="Key"/> is a pitch class (0 = C … 11 = B), <see cref="Mode"/> is
/// 1 for major and 0 for minor, <see cref="Loudness"/> is in dB and <see cref="Tempo"/> in BPM.
/// A tempo or time signature of 0 means the value is unknown.
/// </summary>
public sealed record LocalTrack(
    string TrackId,
    string TrackName,
    string Artists,
    string AlbumName,
    int Popularity,
    bool Explicit,
    int DurationMs,
    float Danceability,
    float Energy,
    int Key,
    float Loudness,
    int Mode,
    float Speechiness,
    float Acousticness,
    float Instrumentalness,
    float Liveness,
    float Valence,
    float Tempo,
    int TimeSignature,
    HashSet<string> Genres);

/// <summary>What to look for in the local catalog; every criterion is optional.</summary>
public sealed record LocalCatalogQuery(
    IReadOnlyList<string>? Genres = null,
    float? Energy = null,
    float? Valence = null,
    float? Instrumentalness = null,
    float? Acousticness = null,
    float? Danceability = null,
    float? Tempo = null,
    string? Keywords = null,
    int MinPopularity = 25,
    bool ExcludeExplicit = false,
    int Limit = 8,
    IReadOnlySet<string>? ExcludedTrackIds = null,
    IReadOnlySet<string>? ExcludedArtists = null);

/// <summary>
/// Catalog of tracks with audio features, stored in the read-only SQLite database
/// Data/spotify_catalog.db (built by tools/build_catalog_db.py). Lets the model retrieve
/// fitting tracks (RAG) without an external service.
/// <para>
/// A search runs in two stages: SQLite filters the tracks (using the indexes), scores them
/// and returns only the best ones, so tens of thousands of rows never have to be read into
/// .NET; this class then picks a varied shortlist from them.
/// </para>
/// </summary>
public sealed class LocalTrackCatalog
{
    /// <summary>
    /// Audio features compared with the query, with their weight in the distance. Tempo
    /// differences are counted per 100 BPM; the other features already use a 0–1 scale.
    /// </summary>
    private static readonly AudioFeature[] AudioFeatures =
    [
        new("energy", 1.3, 1, q => ClampUnit(q.Energy)),
        new("valence", 1.3, 1, q => ClampUnit(q.Valence)),
        new("instrumentalness", 1.5, 1, q => ClampUnit(q.Instrumentalness)),
        new("acousticness", 1.0, 1, q => ClampUnit(q.Acousticness)),
        new("danceability", 0.7, 1, q => ClampUnit(q.Danceability)),
        new("tempo", 0.6, 100, q => q.Tempo),
    ];

    /// <summary>Score bonus (lower is better) for a track in one of the requested genres.</summary>
    private const double GenreBonus = 0.20;

    /// <summary>Score bonus for every keyword found in the track's name, album, artists or genres.</summary>
    private const double KeywordBonus = 0.25;

    /// <summary>Score bonus for a popularity of 100, scaled down linearly; a gentle tie-breaker.</summary>
    private const double PopularityBonus = 0.08;

    /// <summary>
    /// How many of the best-scored tracks SQLite returns. Large enough to hold the diverse
    /// pool (up to 90 different artists) even when a few artists dominate the top.
    /// </summary>
    private const int RankedCandidateCount = 500;

    /// <summary>
    /// The popularity index is used only when the floor keeps at most this share of the
    /// catalog. For a broad floor, reading the table in order is several times faster than
    /// jumping through the index, and SQLite cannot tell the two cases apart by itself
    /// (it keeps no statistics on how values are distributed).
    /// </summary>
    private const double PopularityIndexMaxShare = 0.25;

    /// <summary>
    /// Columns read into a <see cref="LocalTrack"/>, in the order <see cref="ReadTrack"/>
    /// expects: artists are joined in credited order, genres as a comma-separated list.
    /// </summary>
    private const string TrackColumnsSql = """
        t.track_id, t.name, t.album, t.popularity, t.explicit, t.duration_ms,
        t.danceability, t.energy, t.musical_key, t.loudness, t.mode, t.speechiness,
        t.acousticness, t.instrumentalness, t.liveness, t.valence, t.tempo, t.time_signature,
        (SELECT group_concat(a.name, ', ' ORDER BY ta.position)
           FROM track_artists ta JOIN artists a ON a.id = ta.artist_id
          WHERE ta.track_id = t.id) AS artists,
        (SELECT group_concat(g.name, ',')
           FROM track_genres tg JOIN genres g ON g.id = tg.genre_id
          WHERE tg.track_id = t.id) AS genres
        """;

    /// <summary>Ordinal of the score column that follows <see cref="TrackColumnsSql"/> in a search.</summary>
    private const int ScoreOrdinal = 20;

    private readonly string _connectionString;
    private readonly HashSet<string> _availableGenres;

    private LocalTrackCatalog(string connectionString, int trackCount, HashSet<string> availableGenres)
    {
        _connectionString = connectionString;
        TrackCount = trackCount;
        _availableGenres = availableGenres;
    }

    public int TrackCount { get; }

    public IReadOnlySet<string> AvailableGenres => _availableGenres;

    /// <summary>
    /// Where the catalog is expected: the build copies Data/spotify_catalog.db next to the
    /// executable (see the .csproj).
    /// </summary>
    public static string DefaultDatabasePath { get; } = Path.Combine(AppContext.BaseDirectory, "Data", "spotify_catalog.db");

    /// <summary>Opens the catalog database read-only and reads its summary (track count, genres).</summary>
    public static LocalTrackCatalog Open(string databasePath, ILogger? logger = null)
    {
        if (!File.Exists(databasePath))
        {
            throw new FileNotFoundException("Spotify catalog database not found.", databasePath);
        }

        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString();

        using var connection = OpenConnection(connectionString);

        using var countCommand = connection.CreateCommand();
        countCommand.CommandText = "SELECT COUNT(*) FROM tracks";
        int trackCount = Convert.ToInt32(countCommand.ExecuteScalar());

        var availableGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var genresCommand = connection.CreateCommand();
        genresCommand.CommandText = "SELECT name FROM genres";
        using (var reader = genresCommand.ExecuteReader())
        {
            while (reader.Read())
            {
                availableGenres.Add(reader.GetString(0));
            }
        }

        logger?.LogInformation(
            "Spotify catalog: {TrackCount} unique tracks across {GenreCount} genres.",
            trackCount,
            availableGenres.Count);
        return new LocalTrackCatalog(connectionString, trackCount, availableGenres);
    }

    public bool TryGetById(string trackIdOrUri, out LocalTrack track)
    {
        track = default!;
        if (string.IsNullOrWhiteSpace(trackIdOrUri))
        {
            return false;
        }

        using var connection = OpenConnection(_connectionString);
        var filter = new TrackFilter();
        filter.Add($"t.track_id = {filter.Bind(SpotifyTrack.NormalizeId(trackIdOrUri))}");

        using var command = filter.CreateCommand(connection, $"SELECT {TrackColumnsSql} FROM tracks t {filter.Where}");
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return false;
        }

        track = ReadTrack(reader);
        return true;
    }

    /// <summary>
    /// Ranks tracks by how close their audio features are to the query and returns a varied
    /// shortlist (at most one track per artist, sampled so repeated queries differ).
    /// </summary>
    public IReadOnlyList<LocalTrack> Search(LocalCatalogQuery query)
    {
        int limit = Math.Clamp(query.Limit, 1, 15);
        int minPopularity = Math.Clamp(query.MinPopularity, 0, 100);

        var requestedGenres = (query.Genres ?? [])
            .Select(g => g.Trim())
            .Where(g => g.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var keywordTokens = string.IsNullOrWhiteSpace(query.Keywords)
            ? []
            : query.Keywords
                .Split([' ', ',', ';', '-', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length >= 2)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        bool hasAudioTargets = AudioFeatures.Any(f => f.Target(query).HasValue);

        using var connection = OpenConnection(_connectionString);
        var filter = new TrackFilter();

        // SQL expressions (0/1 per genre match, number of keyword hits) used both to filter
        // and to score.
        string? genreMatch = requestedGenres.Count == 0
            ? null
            : $"""
                t.id IN (SELECT tg.track_id
                           FROM track_genres tg JOIN genres g ON g.id = tg.genre_id
                          WHERE g.name IN ({filter.BindAll(requestedGenres)}))
                """;
        var keywordMatches = keywordTokens.Select(token => KeywordMatch(filter.Bind(token.ToLowerInvariant()))).ToList();

        if (query.ExcludeExplicit)
        {
            filter.Add("t.explicit = 0");
        }

        if (query.ExcludedTrackIds is { Count: > 0 })
        {
            filter.Add($"t.track_id NOT IN ({filter.BindAll(query.ExcludedTrackIds)})");
        }

        // First narrow by requested genres if enough matching tracks exist.
        if (genreMatch is not null)
        {
            filter.AddIfAtLeast(connection, genreMatch, limit);
        }

        // Narrow by keywords if no audio targets were provided and keyword matches exist.
        if (!hasAudioTargets && keywordMatches.Count > 0)
        {
            filter.AddIfAtLeast(connection, string.Join(" OR ", keywordMatches), 1);
        }

        // Apply popularity floor only if enough tracks survive it.
        if (minPopularity > 0)
        {
            filter.AddIfAtLeast(connection, $"{PopularityColumn(connection, minPopularity)} >= {filter.Bind(minPopularity)}", limit);
        }

        var ranked = ReadBestScored(connection, filter, ScoreExpression(query, filter, genreMatch, keywordMatches));

        // Soft-exclude very recent artists when enough alternative tracks exist.
        if (query.ExcludedArtists is { Count: > 0 })
        {
            var freshArtists = ranked
                .Where(x => !query.ExcludedArtists.Contains(SpotifyTrack.PrimaryArtistOf(x.Track.Artists)))
                .ToList();
            if (freshArtists.Count >= limit)
            {
                ranked = freshArtists;
            }
        }

        // Build a diverse top-K pool (max 1 track per primary artist) and sample from it
        // so consecutive pages of the same book get fresh, equally fitting shortlists.
        int poolSize = Math.Max(limit * 6, 48);
        var diversePool = new List<(LocalTrack Track, double Score)>(poolSize);
        var seenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ranked)
        {
            string primaryArtist = SpotifyTrack.PrimaryArtistOf(item.Track.Artists);
            if (primaryArtist.Length > 0 && !seenArtists.Add(primaryArtist))
            {
                continue;
            }

            diversePool.Add(item);
            if (diversePool.Count >= poolSize)
            {
                break;
            }
        }

        if (diversePool.Count <= limit)
        {
            return diversePool.Select(x => x.Track).ToList();
        }

        return WeightedSampleWithoutReplacement(diversePool, limit);
    }

    /// <summary>
    /// SQL score of a track, lower is better: the weighted RMS distance between its audio
    /// features and the requested ones, minus bonuses for a requested genre, each keyword
    /// hit and popularity.
    /// </summary>
    private static string ScoreExpression(
        LocalCatalogQuery query,
        TrackFilter filter,
        string? genreMatch,
        IReadOnlyList<string> keywordMatches)
    {
        var distanceTerms = new List<string>();
        double weightTotal = 0;

        foreach (var feature in AudioFeatures)
        {
            if (feature.Target(query) is not { } target)
            {
                continue;
            }

            // Squared difference in feature units, capped at 1 so one far-off feature
            // (e.g. a tempo 300 BPM away) cannot outweigh all the others.
            string difference = $"(t.{feature.Column} - {filter.Bind((double)target)}) / {Sql(feature.Scale)}";
            distanceTerms.Add($"{Sql(feature.Weight)} * min(1.0, {difference} * {difference})");
            weightTotal += feature.Weight;
        }

        var parts = new List<string>
        {
            distanceTerms.Count > 0
                ? $"sqrt(({string.Join(" + ", distanceTerms)}) / {Sql(weightTotal)})"
                : "0.0",
        };

        if (genreMatch is not null)
        {
            parts.Add($"- {Sql(GenreBonus)} * ({genreMatch})");
        }

        if (keywordMatches.Count > 0)
        {
            parts.Add($"- {Sql(KeywordBonus)} * ({string.Join(" + ", keywordMatches.Select(m => $"({m})"))})");
        }

        parts.Add($"- {Sql(PopularityBonus)} * t.popularity / 100.0");
        return string.Join("\n", parts);
    }

    /// <summary>
    /// The popularity column as it should appear in a floor condition: plain when the floor
    /// is selective enough for the index to help, otherwise with a unary plus, which keeps
    /// SQLite from using the index. The count reads only the index, so it is cheap.
    /// </summary>
    private string PopularityColumn(SqliteConnection connection, int minPopularity)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM tracks WHERE popularity >= $min";
        command.Parameters.AddWithValue("$min", minPopularity);
        int matching = Convert.ToInt32(command.ExecuteScalar());
        return matching <= TrackCount * PopularityIndexMaxShare ? "t.popularity" : "+t.popularity";
    }

    /// <summary>
    /// SQL condition, true (1) when the lower-case token occurs in the track name, album, an
    /// artist name or a genre name (all kept, in lower case, in the search_text column).
    /// </summary>
    private static string KeywordMatch(string lowerCaseTokenParameter) =>
        $"instr(t.search_text, {lowerCaseTokenParameter}) > 0";

    /// <summary>
    /// Scores every track matching the filter and reads only the best ones, best first.
    /// The track details (artists, genres) are joined after the limit, so they are built for
    /// those rows only.
    /// </summary>
    private static List<(LocalTrack Track, double Score)> ReadBestScored(
        SqliteConnection connection,
        TrackFilter filter,
        string scoreExpression)
    {
        string sql = $"""
            SELECT {TrackColumnsSql}, best.score
              FROM (SELECT t.id, {scoreExpression} AS score, t.popularity
                      FROM tracks t
                      {filter.Where}
                     ORDER BY score, t.popularity DESC
                     LIMIT {RankedCandidateCount}) best
              JOIN tracks t ON t.id = best.id
             ORDER BY best.score, best.popularity DESC
            """;

        using var command = filter.CreateCommand(connection, sql);
        using var reader = command.ExecuteReader();

        var ranked = new List<(LocalTrack Track, double Score)>();
        while (reader.Read())
        {
            ranked.Add((ReadTrack(reader), reader.GetDouble(ScoreOrdinal)));
        }

        return ranked;
    }

    private static SqliteConnection OpenConnection(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Maps the columns of <see cref="TrackColumnsSql"/>; ordinals follow its column order.</summary>
    private static LocalTrack ReadTrack(SqliteDataReader reader)
    {
        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!reader.IsDBNull(19))
        {
            genres.UnionWith(reader.GetString(19).Split(',', StringSplitOptions.RemoveEmptyEntries));
        }

        return new LocalTrack(
            TrackId: reader.GetString(0),
            TrackName: reader.GetString(1),
            Artists: reader.IsDBNull(18) ? string.Empty : reader.GetString(18),
            AlbumName: reader.GetString(2),
            Popularity: reader.GetInt32(3),
            Explicit: reader.GetBoolean(4),
            DurationMs: reader.GetInt32(5),
            Danceability: reader.GetFloat(6),
            Energy: reader.GetFloat(7),
            Key: reader.GetInt32(8),
            Loudness: reader.GetFloat(9),
            Mode: reader.GetInt32(10),
            Speechiness: reader.GetFloat(11),
            Acousticness: reader.GetFloat(12),
            Instrumentalness: reader.GetFloat(13),
            Liveness: reader.GetFloat(14),
            Valence: reader.GetFloat(15),
            Tempo: reader.GetFloat(16),
            TimeSignature: reader.GetInt32(17),
            Genres: genres);
    }

    private static List<LocalTrack> WeightedSampleWithoutReplacement(
        List<(LocalTrack Track, double Score)> pool,
        int count)
    {
        var remaining = new List<(LocalTrack Track, double Score, double Weight)>(pool.Count);
        double decay = Math.Max(count, 4);
        for (int i = 0; i < pool.Count; i++)
        {
            double weight = Math.Exp(-i / decay);
            remaining.Add((pool[i].Track, pool[i].Score, weight));
        }

        var picked = new List<(LocalTrack Track, double Score)>(count);
        for (int n = 0; n < count && remaining.Count > 0; n++)
        {
            double totalWeight = 0;
            for (int i = 0; i < remaining.Count; i++)
            {
                totalWeight += remaining[i].Weight;
            }

            double roll = Random.Shared.NextDouble() * totalWeight;
            int selectedIndex = remaining.Count - 1;
            double cumulative = 0;
            for (int i = 0; i < remaining.Count; i++)
            {
                cumulative += remaining[i].Weight;
                if (roll <= cumulative)
                {
                    selectedIndex = i;
                    break;
                }
            }

            var chosen = remaining[selectedIndex];
            picked.Add((chosen.Track, chosen.Score));
            remaining.RemoveAt(selectedIndex);
        }

        return picked
            .OrderBy(x => x.Score)
            .Select(x => x.Track)
            .ToList();
    }

    private static float? ClampUnit(float? value) => value is { } v ? Math.Clamp(v, 0f, 1f) : null;

    /// <summary>A constant written as an SQL number literal (invariant culture: "0.5", not "0,5").</summary>
    private static string Sql(double value) => value.ToString("0.0###", CultureInfo.InvariantCulture);

    /// <param name="Column">Column of the tracks table.</param>
    /// <param name="Weight">Weight of the feature in the distance.</param>
    /// <param name="Scale">Difference that counts as one unit (and is the cap of the term).</param>
    /// <param name="Target">The value requested by the query, or null when not requested.</param>
    private sealed record AudioFeature(string Column, double Weight, double Scale, Func<LocalCatalogQuery, float?> Target);

    /// <summary>
    /// WHERE clause built from conditions on the <c>tracks t</c> table, with every value
    /// bound as a parameter (never spliced into the SQL text).
    /// </summary>
    private sealed class TrackFilter
    {
        private readonly List<string> _conditions = [];
        private readonly Dictionary<string, object> _parameters = [];

        /// <summary>The WHERE clause, or an empty string when there are no conditions.</summary>
        public string Where => _conditions.Count == 0
            ? string.Empty
            : "WHERE " + string.Join("\n  AND ", _conditions.Select(c => $"({c})"));

        /// <summary>Registers a value and returns the parameter name to put in the SQL.</summary>
        public string Bind(object value)
        {
            string name = $"$p{_parameters.Count}";
            _parameters.Add(name, value);
            return name;
        }

        /// <summary>Registers values and returns their parameter names for an <c>IN (...)</c> list.</summary>
        public string BindAll(IEnumerable<string> values) => string.Join(", ", values.Select(v => Bind(v)));

        public void Add(string condition) => _conditions.Add(condition);

        /// <summary>
        /// Adds the condition only if at least <paramref name="minimum"/> tracks still match
        /// with it, so a narrow filter never leaves too few tracks to choose from.
        /// </summary>
        public void AddIfAtLeast(SqliteConnection connection, string condition, int minimum)
        {
            _conditions.Add(condition);

            using var command = CreateCommand(connection, $"SELECT COUNT(*) FROM tracks t {Where}");
            if (Convert.ToInt32(command.ExecuteScalar()) < minimum)
            {
                _conditions.RemoveAt(_conditions.Count - 1);
            }
        }

        /// <summary>
        /// Creates a command with every registered parameter; SQLite ignores the ones the
        /// statement does not use.
        /// </summary>
        public SqliteCommand CreateCommand(SqliteConnection connection, string sql)
        {
            var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in _parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            return command;
        }
    }
}
