using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Tracks recently played songs to prevent repeating tracks or back-to-back artists across
/// prompts and sessions. The list lives in memory and is persisted to a small SQLite
/// database in LocalAppData (separate from the read-only catalog shipped with the app).
/// </summary>
public sealed class RecentTrackHistory
{
    private const int DefaultMaxEntries = 25;
    private const int RecentArtistCooldownCount = 5;

    private readonly string _storagePath;
    private readonly int _maxEntries;
    private readonly ILogger<RecentTrackHistory> _logger;
    private readonly object _lock = new();
    private readonly List<PlayedTrackEntry> _entries;

    public RecentTrackHistory(
        string? storagePath = null,
        int maxEntries = DefaultMaxEntries,
        ILogger<RecentTrackHistory>? logger = null)
    {
        _storagePath = storagePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai",
            "history.db");
        _maxEntries = Math.Max(1, maxEntries);
        _logger = logger ?? NullLogger<RecentTrackHistory>.Instance;
        _entries = LoadEntries();
    }

    /// <summary>Remembers a track that was just played, as the newest entry.</summary>
    public void Record(SpotifyTrack track)
    {
        string normalizedId = SpotifyTrack.NormalizeId(track.Id);
        string title = track.Artist.Length > 0 ? $"{track.Name} - {track.Artist}" : track.Name;
        string artist = track.PrimaryArtist;

        if (normalizedId.Length == 0 && title.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            _entries.RemoveAll(e =>
                (normalizedId.Length > 0 && string.Equals(e.TrackId, normalizedId, StringComparison.Ordinal))
                || (title.Length > 0 && string.Equals(e.DisplayTitle, title, StringComparison.OrdinalIgnoreCase)));

            _entries.Insert(0, new PlayedTrackEntry
            {
                TrackId = normalizedId,
                DisplayTitle = title,
                PrimaryArtist = artist,
                PlayedAtUtc = DateTimeOffset.UtcNow,
            });

            if (_entries.Count > _maxEntries)
            {
                _entries.RemoveRange(_maxEntries, _entries.Count - _maxEntries);
            }

            SaveEntries(_entries);
        }
    }

    /// <summary>Ids of all remembered tracks, so they are not suggested again.</summary>
    public HashSet<string> GetExcludedTrackIds()
    {
        lock (_lock)
        {
            return _entries
                .Select(e => e.TrackId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>Main artists of the last few tracks, to avoid the same artist back-to-back.</summary>
    public HashSet<string> GetRecentArtists()
    {
        lock (_lock)
        {
            return _entries
                .Take(RecentArtistCooldownCount)
                .Select(e => e.PrimaryArtist)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Text for the system prompt that lists recent tracks, or null when there are none.
    /// </summary>
    public string? FormatPromptContext()
    {
        lock (_lock)
        {
            if (_entries.Count == 0)
            {
                return null;
            }

            var recentTitles = _entries
                .Select(e => !string.IsNullOrWhiteSpace(e.DisplayTitle) ? e.DisplayTitle : e.TrackId)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Take(20)
                .ToList();

            if (recentTitles.Count == 0)
            {
                return null;
            }

            return "RECENTLY PLAYED (do NOT repeat any of these tracks or repeat the most recent artists back-to-back unless the user explicitly asks for them): "
                + string.Join("; ", recentTitles);
        }
    }

    /// <summary>
    /// One row per remembered track; position 0 is the most recent. The whole list is
    /// rewritten on every change, which is cheap for a few dozen rows.
    /// </summary>
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS played_tracks (
            position       INTEGER PRIMARY KEY,
            track_id       TEXT NOT NULL,
            display_title  TEXT NOT NULL,
            primary_artist TEXT NOT NULL,
            played_at_utc  TEXT NOT NULL
        )
        """;

    private SqliteConnection OpenConnection()
    {
        string? directory = Path.GetDirectoryName(_storagePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _storagePath }.ToString());
        connection.Open();

        using var create = connection.CreateCommand();
        create.CommandText = CreateTableSql;
        create.ExecuteNonQuery();
        return connection;
    }

    private List<PlayedTrackEntry> LoadEntries()
    {
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT track_id, display_title, primary_artist, played_at_utc
                  FROM played_tracks
                 ORDER BY position
                 LIMIT $max
                """;
            command.Parameters.AddWithValue("$max", _maxEntries);

            var entries = new List<PlayedTrackEntry>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                entries.Add(new PlayedTrackEntry
                {
                    TrackId = reader.GetString(0),
                    DisplayTitle = reader.GetString(1),
                    PrimaryArtist = reader.GetString(2),
                    PlayedAtUtc = reader.GetDateTimeOffset(3),
                });
            }

            return entries;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify history: could not read {Path}; starting with empty history.", _storagePath);
            return [];
        }
    }

    private void SaveEntries(List<PlayedTrackEntry> entries)
    {
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using (var clear = connection.CreateCommand())
            {
                clear.CommandText = "DELETE FROM played_tracks";
                clear.ExecuteNonQuery();
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO played_tracks (position, track_id, display_title, primary_artist, played_at_utc)
                VALUES ($position, $trackId, $title, $artist, $playedAt)
                """;
            var position = insert.Parameters.Add("$position", SqliteType.Integer);
            var trackId = insert.Parameters.Add("$trackId", SqliteType.Text);
            var title = insert.Parameters.Add("$title", SqliteType.Text);
            var artist = insert.Parameters.Add("$artist", SqliteType.Text);
            var playedAt = insert.Parameters.Add("$playedAt", SqliteType.Text);

            for (int i = 0; i < entries.Count; i++)
            {
                position.Value = i;
                trackId.Value = entries[i].TrackId;
                title.Value = entries[i].DisplayTitle;
                artist.Value = entries[i].PrimaryArtist;
                playedAt.Value = entries[i].PlayedAtUtc;
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify history: could not save {Path}.", _storagePath);
        }
    }

    private sealed class PlayedTrackEntry
    {
        public string TrackId { get; set; } = string.Empty;

        public string DisplayTitle { get; set; } = string.Empty;

        public string PrimaryArtist { get; set; } = string.Empty;

        public DateTimeOffset PlayedAtUtc { get; set; }
    }
}
