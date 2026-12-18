using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace czytAI_i_sluchAI_ai.Services.LocalCatalog;

/// <summary>
/// The read-only SQLite database Data/spotify_catalog.db (built by tools/build_catalog_db.py):
/// opens connections, knows the catalog summary, and maps rows to <see cref="LocalTrack"/>.
/// Shared by <see cref="LocalTrackCatalog"/> and the SQL search strategies.
/// </summary>
public sealed class LocalCatalogDatabase
{
    /// <summary>
    /// Columns read into a <see cref="LocalTrack"/>, in the order of <see cref="TrackColumn"/>:
    /// artists are joined in credited order, genres as a comma-separated list.
    /// </summary>
    internal const string TrackColumnsSql = """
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

    /// <summary>Number of columns in <see cref="TrackColumnsSql"/>; a column selected after them has this ordinal.</summary>
    internal const int TrackColumnCount = (int)TrackColumn.Count;

    private readonly string _connectionString;
    private readonly HashSet<string> _availableGenres;

    private LocalCatalogDatabase(string connectionString, int trackCount, HashSet<string> availableGenres)
    {
        _connectionString = connectionString;
        TrackCount = trackCount;
        _availableGenres = availableGenres;
    }

    /// <summary>Ordinals of <see cref="TrackColumnsSql"/>; must follow its column order.</summary>
    private enum TrackColumn
    {
        TrackId,
        Name,
        Album,
        Popularity,
        Explicit,
        DurationMs,
        Danceability,
        Energy,
        Key,
        Loudness,
        Mode,
        Speechiness,
        Acousticness,
        Instrumentalness,
        Liveness,
        Valence,
        Tempo,
        TimeSignature,
        Artists,
        Genres,
        Count
    }

    public int TrackCount { get; }

    public IReadOnlySet<string> AvailableGenres => _availableGenres;

    /// <summary>Opens the catalog database read-only and reads its summary (track count, genres).</summary>
    public static LocalCatalogDatabase Open(string databasePath, ILogger? logger = null)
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
        return new LocalCatalogDatabase(connectionString, trackCount, availableGenres);
    }

    internal SqliteConnection OpenConnection() => OpenConnection(_connectionString);

    /// <summary>Maps the columns of <see cref="TrackColumnsSql"/>.</summary>
    internal static LocalTrack ReadTrack(SqliteDataReader reader)
    {
        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!reader.IsDBNull((int)TrackColumn.Genres))
        {
            genres.UnionWith(reader.GetString((int)TrackColumn.Genres).Split(',', StringSplitOptions.RemoveEmptyEntries));
        }

        return new LocalTrack(
            TrackId: reader.GetString((int)TrackColumn.TrackId),
            TrackName: reader.GetString((int)TrackColumn.Name),
            Artists: reader.IsDBNull((int)TrackColumn.Artists) ? string.Empty : reader.GetString((int)TrackColumn.Artists),
            AlbumName: reader.GetString((int)TrackColumn.Album),
            Popularity: reader.GetInt32((int)TrackColumn.Popularity),
            Explicit: reader.GetBoolean((int)TrackColumn.Explicit),
            DurationMs: reader.GetInt32((int)TrackColumn.DurationMs),
            Danceability: reader.GetFloat((int)TrackColumn.Danceability),
            Energy: reader.GetFloat((int)TrackColumn.Energy),
            Key: reader.GetInt32((int)TrackColumn.Key),
            Loudness: reader.GetFloat((int)TrackColumn.Loudness),
            Mode: reader.GetInt32((int)TrackColumn.Mode),
            Speechiness: reader.GetFloat((int)TrackColumn.Speechiness),
            Acousticness: reader.GetFloat((int)TrackColumn.Acousticness),
            Instrumentalness: reader.GetFloat((int)TrackColumn.Instrumentalness),
            Liveness: reader.GetFloat((int)TrackColumn.Liveness),
            Valence: reader.GetFloat((int)TrackColumn.Valence),
            Tempo: reader.GetFloat((int)TrackColumn.Tempo),
            TimeSignature: reader.GetInt32((int)TrackColumn.TimeSignature),
            Genres: genres);
    }

    private static SqliteConnection OpenConnection(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }
}
