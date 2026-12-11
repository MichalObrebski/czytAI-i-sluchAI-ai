using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Spotify;

/// <summary>
/// Tracks recently played songs (persisted in LocalAppData) to prevent repeating tracks
/// or back-to-back artists across prompts and sessions.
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
            "recently-played.json");
        _maxEntries = Math.Max(1, maxEntries);
        _logger = logger ?? NullLogger<RecentTrackHistory>.Instance;
        _entries = LoadEntries();
    }

    public void Record(string? trackId, string displayTitle, string? primaryArtist = null)
    {
        string normalizedId = NormalizeTrackId(trackId);
        string title = displayTitle.Trim();
        string artist = primaryArtist?.Trim() ?? string.Empty;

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

    private List<PlayedTrackEntry> LoadEntries()
    {
        try
        {
            if (!File.Exists(_storagePath))
            {
                return [];
            }

            string json = File.ReadAllText(_storagePath);
            var loaded = JsonSerializer.Deserialize<List<PlayedTrackEntry>>(json);
            if (loaded is null)
            {
                return [];
            }

            return loaded.Take(_maxEntries).ToList();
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
            string? directory = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_storagePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify history: could not save {Path}.", _storagePath);
        }
    }

    private static string NormalizeTrackId(string? trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return string.Empty;
        }

        string trimmed = trackId.Trim();
        const string prefix = "spotify:track:";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..]
            : trimmed;
    }

    private sealed class PlayedTrackEntry
    {
        [JsonPropertyName("track_id")]
        public string TrackId { get; set; } = string.Empty;

        [JsonPropertyName("display_title")]
        public string DisplayTitle { get; set; } = string.Empty;

        [JsonPropertyName("primary_artist")]
        public string PrimaryArtist { get; set; } = string.Empty;

        [JsonPropertyName("played_at_utc")]
        public DateTimeOffset PlayedAtUtc { get; set; }
    }
}
