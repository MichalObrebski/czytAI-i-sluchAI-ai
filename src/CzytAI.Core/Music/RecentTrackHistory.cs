using System.IO;

using CzytAI.Contracts.Music;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Core.Music;

/// <summary>
/// Tracks recently played songs to prevent repeating tracks or back-to-back artists across
/// prompts and sessions. The list lives in memory and is persisted to a small SQLite
/// database in LocalAppData (separate from the read-only catalog shipped with the app).
/// </summary>
public sealed class RecentTrackHistory {
    private const int DefaultMaxEntries = 25;
    private const int RecentArtistCooldownCount = 5;
    private const string TableName = "played_tracks_v2";

    private static readonly string[] ExpectedColumns =
    [
        "position",
        "qualified_id",
        "native_id",
        "canonical_key",
        "display_title",
        "primary_artist",
        "played_at_utc"
    ];

    private readonly string _storagePath;
    private readonly int _maxEntries;
    private readonly ILogger<RecentTrackHistory> _logger;
    private readonly Lock _lock = new();
    private readonly List<PlayedTrackEntry> _entries;

    public RecentTrackHistory(
        string? storagePath = null,
        int maxEntries = DefaultMaxEntries,
        ILogger<RecentTrackHistory>? logger = null) {
        _storagePath = storagePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai",
            "history.db");
        _maxEntries = Math.Max(1, maxEntries);
        _logger = logger ?? NullLogger<RecentTrackHistory>.Instance;
        _entries = LoadEntries();
    }

    /// <summary>Remembers a track that was just played, as the newest entry.</summary>
    public void Record(MusicTrack track) {
        ArgumentNullException.ThrowIfNull(track);

        string qualifiedId = track.QualifiedId;
        string nativeId = MusicTrack.StripProviderPrefix(track.NativeId);
        string canonicalKey = track.CanonicalKey;
        string title = track.Artist.Length > 0 ? $"{track.Name} - {track.Artist}" : track.Name;
        string artist = track.PrimaryArtist;

        if (nativeId.Length == 0 && qualifiedId.Length == 0 && title.Length == 0) {
            return;
        }

        lock (_lock) {
            _entries.RemoveAll(e =>
                (qualifiedId.Length > 0 && string.Equals(e.QualifiedId, qualifiedId, StringComparison.Ordinal))
                || (canonicalKey.Length > 1 && string.Equals(e.CanonicalKey, canonicalKey, StringComparison.Ordinal))
                || (title.Length > 0 && string.Equals(e.DisplayTitle, title, StringComparison.OrdinalIgnoreCase)));

            _entries.Insert(0, new PlayedTrackEntry {
                QualifiedId = qualifiedId,
                NativeId = nativeId,
                CanonicalKey = canonicalKey,
                DisplayTitle = title,
                PrimaryArtist = artist,
                PlayedAtUtc = DateTimeOffset.UtcNow,
            });

            if (_entries.Count > _maxEntries) {
                _entries.RemoveRange(_maxEntries, _entries.Count - _maxEntries);
            }

            SaveEntries(_entries);
        }
    }

    /// <summary>
    /// Native IDs (matching <see cref="LocalCatalog.LocalTrackCatalog"/> bare IDs) and qualified IDs
    /// of all remembered tracks, so they are not suggested again.
    /// </summary>
    public HashSet<string> GetExcludedTrackIds() {
        lock (_lock) {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in _entries) {
                if (!string.IsNullOrWhiteSpace(entry.NativeId)) {
                    ids.Add(entry.NativeId);
                }

                if (!string.IsNullOrWhiteSpace(entry.QualifiedId)) {
                    ids.Add(entry.QualifiedId);
                    string stripped = MusicTrack.StripProviderPrefix(entry.QualifiedId);
                    if (!string.IsNullOrWhiteSpace(stripped)) {
                        ids.Add(stripped);
                    }
                }
            }

            return ids;
        }
    }

    /// <summary>Normalized canonical keys (<c>title|primary_artist</c>) of all remembered tracks.</summary>
    public HashSet<string> GetExcludedCanonicalKeys() {
        lock (_lock) {
            return _entries
                .Select(e => e.CanonicalKey)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>Main artists of the last few tracks, to avoid the same artist back-to-back.</summary>
    public HashSet<string> GetRecentArtists() {
        lock (_lock) {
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
    public string? FormatPromptContext() {
        lock (_lock) {
            if (_entries.Count == 0) {
                return null;
            }

            var recentTitles = _entries
                .Select(e => !string.IsNullOrWhiteSpace(e.DisplayTitle) ? e.DisplayTitle : e.QualifiedId)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Take(20)
                .ToList();

            return recentTitles.Count == 0
                ? null
                : "RECENTLY PLAYED (do NOT repeat any of these tracks or repeat the most recent artists back-to-back unless the user explicitly asks for them): "
                + string.Join("; ", recentTitles);
        }
    }

    private const string CreateTableSql = $"""
        CREATE TABLE IF NOT EXISTS {TableName} (
            position       INTEGER PRIMARY KEY,
            qualified_id   TEXT NOT NULL,
            native_id      TEXT NOT NULL,
            canonical_key  TEXT NOT NULL,
            display_title  TEXT NOT NULL,
            primary_artist TEXT NOT NULL,
            played_at_utc  TEXT NOT NULL
        )
        """;

    private SqliteConnection OpenConnection() {
        string? directory = Path.GetDirectoryName(_storagePath);
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _storagePath }.ToString());
        connection.Open();

        EnsureSchema(connection);
        return connection;
    }

    private static void EnsureSchema(SqliteConnection connection) {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand()) {
            info.CommandText = $"PRAGMA table_info({TableName})";
            using var reader = info.ExecuteReader();
            while (reader.Read()) {
                existingColumns.Add(reader.GetString(1));
            }
        }

        if (existingColumns.Count > 0 && !ExpectedColumns.All(existingColumns.Contains)) {
            using var drop = connection.CreateCommand();
            drop.CommandText = $"DROP TABLE IF EXISTS {TableName}";
            drop.ExecuteNonQuery();
        }

        using var create = connection.CreateCommand();
        create.CommandText = CreateTableSql;
        create.ExecuteNonQuery();
    }

    private List<PlayedTrackEntry> LoadEntries() {
        try {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT qualified_id, native_id, canonical_key, display_title, primary_artist, played_at_utc
                  FROM {TableName}
                 ORDER BY position
                 LIMIT $max
                """;
            command.Parameters.AddWithValue("$max", _maxEntries);

            var entries = new List<PlayedTrackEntry>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) {
                entries.Add(new PlayedTrackEntry {
                    QualifiedId = reader.GetString(0),
                    NativeId = reader.GetString(1),
                    CanonicalKey = reader.GetString(2),
                    DisplayTitle = reader.GetString(3),
                    PrimaryArtist = reader.GetString(4),
                    PlayedAtUtc = reader.GetDateTimeOffset(5),
                });
            }

            return entries;
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Track history: could not read {Path}; starting with empty history.", _storagePath);
            return [];
        }
    }

    private void SaveEntries(List<PlayedTrackEntry> entries) {
        try {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using (var clear = connection.CreateCommand()) {
                clear.CommandText = $"DELETE FROM {TableName}";
                clear.ExecuteNonQuery();
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = $"""
                INSERT INTO {TableName} (position, qualified_id, native_id, canonical_key, display_title, primary_artist, played_at_utc)
                VALUES ($position, $qualifiedId, $nativeId, $canonicalKey, $title, $artist, $playedAt)
                """;
            var position = insert.Parameters.Add("$position", SqliteType.Integer);
            var qualifiedId = insert.Parameters.Add("$qualifiedId", SqliteType.Text);
            var nativeId = insert.Parameters.Add("$nativeId", SqliteType.Text);
            var canonicalKey = insert.Parameters.Add("$canonicalKey", SqliteType.Text);
            var title = insert.Parameters.Add("$title", SqliteType.Text);
            var artist = insert.Parameters.Add("$artist", SqliteType.Text);
            var playedAt = insert.Parameters.Add("$playedAt", SqliteType.Text);

            for (int i = 0; i < entries.Count; i++) {
                position.Value = i;
                qualifiedId.Value = entries[i].QualifiedId;
                nativeId.Value = entries[i].NativeId;
                canonicalKey.Value = entries[i].CanonicalKey;
                title.Value = entries[i].DisplayTitle;
                artist.Value = entries[i].PrimaryArtist;
                playedAt.Value = entries[i].PlayedAtUtc;
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Track history: could not save {Path}.", _storagePath);
        }
    }

    private sealed class PlayedTrackEntry {
        public string QualifiedId { get; set; } = string.Empty;
        public string NativeId { get; set; } = string.Empty;
        public string CanonicalKey { get; set; } = string.Empty;
        public string DisplayTitle { get; set; } = string.Empty;
        public string PrimaryArtist { get; set; } = string.Empty;
        public DateTimeOffset PlayedAtUtc { get; set; }
    }
}
