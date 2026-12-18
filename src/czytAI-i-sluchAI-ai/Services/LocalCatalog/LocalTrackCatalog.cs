using System.IO;
using Microsoft.Extensions.Logging;

using czytAI_i_sluchAI_ai.Services.LocalCatalog.Search;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Services.LocalCatalog;

/// <summary>
/// Catalog of tracks with audio features, stored in the read-only SQLite database
/// Data/spotify_catalog.db (built by tools/build_catalog_db.py). Lets the model retrieve
/// fitting tracks (RAG) without an external service.
/// <para>
/// A search is a pipeline of swappable strategies: an <see cref="ITrackCandidateRetriever"/>
/// finds and scores candidates, each <see cref="ITrackReRanker"/> in turn adjusts them, and an
/// <see cref="ITrackSelector"/> picks the shortlist. <see cref="Open"/> wires the default ones;
/// pass others to the constructor to search another way.
/// </para>
/// </summary>
public sealed class LocalTrackCatalog
{
    /// <summary>Most of the user's track ids and artist names looked up by <see cref="AnalyzeUserTracks"/>.</summary>
    private const int MaxAnalyzedTrackIds = 80;
    private const int MaxAnalyzedArtists = 40;

    /// <summary>Most catalog tracks (the most popular first) read by <see cref="AnalyzeUserTracks"/>.</summary>
    private const int MaxAnalyzedMatches = 400;

    /// <summary>Most matched artists and top genres in a <see cref="CatalogTasteMatch"/>.</summary>
    private const int MaxMatchedArtists = 30;
    private const int MaxTopGenres = 12;

    /// <summary>
    /// Tracks at least this instrumental count as calm reading music; when there are at least
    /// <see cref="MinCalmTracksForAcousticness"/> of them, the preferred acousticness is taken
    /// from them only, otherwise from all matched tracks.
    /// </summary>
    private const float CalmMinInstrumentalness = 0.4f;
    private const int MinCalmTracksForAcousticness = 5;

    private readonly LocalCatalogDatabase _database;
    private readonly ITrackCandidateRetriever _retriever;
    private readonly IReadOnlyList<ITrackReRanker> _reRankers;
    private readonly ITrackSelector _selector;

    /// <param name="database">The catalog database, for lookups by id and taste analysis.</param>
    /// <param name="retriever">Finds and scores the candidates of a search.</param>
    /// <param name="reRankers">Adjust the candidates, in this order.</param>
    /// <param name="selector">Picks the shortlist from the candidates.</param>
    public LocalTrackCatalog(
        LocalCatalogDatabase database,
        ITrackCandidateRetriever retriever,
        IEnumerable<ITrackReRanker> reRankers,
        ITrackSelector selector)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _retriever = retriever ?? throw new ArgumentNullException(nameof(retriever));
        _reRankers = reRankers?.ToList() ?? throw new ArgumentNullException(nameof(reRankers));
        _selector = selector ?? throw new ArgumentNullException(nameof(selector));
    }

    public int TrackCount => _database.TrackCount;

    public IReadOnlySet<string> AvailableGenres => _database.AvailableGenres;

    /// <summary>
    /// Where the catalog is expected: the build copies Data/spotify_catalog.db next to the
    /// executable (see the .csproj).
    /// </summary>
    public static string DefaultDatabasePath { get; } = Path.Combine(AppContext.BaseDirectory, "Data", "spotify_catalog.db");

    /// <summary>
    /// Opens the catalog database read-only with the default search: audio-feature distance
    /// in SQLite, taste re-ranking, soft exclusion of recent artists, and a diverse weighted sample.
    /// </summary>
    public static LocalTrackCatalog Open(string databasePath, ILogger? logger = null)
    {
        var database = LocalCatalogDatabase.Open(databasePath, logger);
        return new LocalTrackCatalog(
            database,
            new SqliteFeatureDistanceRetriever(database),
            [new TasteReRanker(), new RecentArtistReRanker()],
            new DiverseWeightedSelector());
    }

    public bool TryGetById(string trackIdOrUri, out LocalTrack track)
    {
        track = default!;
        if (string.IsNullOrWhiteSpace(trackIdOrUri))
        {
            return false;
        }

        using var connection = _database.OpenConnection();
        var filter = new TrackSqlFilter();
        filter.Add($"t.track_id = {filter.Bind(SpotifyTrack.NormalizeId(trackIdOrUri))}");

        using var command = filter.CreateCommand(connection, $"SELECT {LocalCatalogDatabase.TrackColumnsSql} FROM tracks t {filter.Where}");
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return false;
        }

        track = LocalCatalogDatabase.ReadTrack(reader);
        return true;
    }

    /// <summary>
    /// Cross-matches user Spotify track IDs and artist names against the local catalog to infer
    /// catalog genres and acousticness preferences without calling Spotify's deprecated audio-features API.
    /// </summary>
    public CatalogTasteMatch AnalyzeUserTracks(
        IReadOnlyCollection<string> trackIds,
        IReadOnlyCollection<string> artistNames)
    {
        var normalizedTrackIds = trackIds
            .Select(SpotifyTrack.NormalizeId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxAnalyzedTrackIds)
            .ToList();

        var lowerArtists = artistNames
            .Select(a => a.Trim().ToLowerInvariant())
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxAnalyzedArtists)
            .ToList();

        if (normalizedTrackIds.Count == 0 && lowerArtists.Count == 0)
        {
            return new CatalogTasteMatch([], [], null, 0);
        }

        using var connection = _database.OpenConnection();
        var filter = new TrackSqlFilter();
        var orConditions = new List<string>();

        if (normalizedTrackIds.Count > 0)
        {
            orConditions.Add($"t.track_id IN ({filter.BindAll(normalizedTrackIds)})");
        }

        if (lowerArtists.Count > 0)
        {
            orConditions.Add($"""
                t.id IN (SELECT ta.track_id
                           FROM track_artists ta JOIN artists a ON a.id = ta.artist_id
                          WHERE lower(a.name) IN ({filter.BindAll(lowerArtists)}))
                """);
        }

        string sql = $"""
            SELECT {LocalCatalogDatabase.TrackColumnsSql}
              FROM tracks t
             WHERE ({string.Join(" OR ", orConditions)})
             ORDER BY t.popularity DESC
             LIMIT {MaxAnalyzedMatches}
            """;

        using var command = filter.CreateCommand(connection, sql);
        using var reader = command.ExecuteReader();

        var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var matchedArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var calmAcousticness = new List<float>();
        var allAcousticness = new List<float>();
        int matchedCount = 0;

        while (reader.Read())
        {
            LocalTrack track = LocalCatalogDatabase.ReadTrack(reader);
            matchedCount++;

            string primaryArtist = SpotifyTrack.PrimaryArtistOf(track.Artists);
            if (primaryArtist.Length > 0 && matchedArtists.Count < MaxMatchedArtists)
            {
                matchedArtists.Add(primaryArtist);
            }

            foreach (string genre in track.Genres)
            {
                if (_database.AvailableGenres.Contains(genre))
                {
                    genreCounts[genre] = genreCounts.GetValueOrDefault(genre) + 1;
                }
            }

            allAcousticness.Add(track.Acousticness);
            if (track.Instrumentalness >= CalmMinInstrumentalness)
            {
                calmAcousticness.Add(track.Acousticness);
            }
        }

        var topGenres = genreCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(MaxTopGenres)
            .Select(kv => kv.Key)
            .ToList();

        float? preferredAcousticness = calmAcousticness.Count >= MinCalmTracksForAcousticness
            ? calmAcousticness.Average()
            : (allAcousticness.Count > 0 ? allAcousticness.Average() : null);

        return new CatalogTasteMatch(topGenres, [.. matchedArtists], preferredAcousticness, matchedCount);
    }

    /// <summary>
    /// Finds tracks fitting the query: retrieves scored candidates, runs every re-ranker on
    /// them in order, and lets the selector pick the shortlist.
    /// </summary>
    public IReadOnlyList<LocalTrack> Search(LocalCatalogQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        IReadOnlyList<ScoredTrack> ranked = _retriever.Retrieve(query);
        foreach (ITrackReRanker reRanker in _reRankers)
        {
            ranked = reRanker.ReRank(ranked, query);
        }

        return _selector.Select(ranked, query);
    }
}
