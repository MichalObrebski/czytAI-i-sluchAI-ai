using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;

namespace czytAI_i_sluchAI_ai.Spotify;

public sealed record SpotifyCatalogTrack(
    string TrackId,
    string TrackName,
    string Artists,
    string AlbumName,
    int Popularity,
    bool Explicit,
    float Danceability,
    float Energy,
    float Speechiness,
    float Acousticness,
    float Instrumentalness,
    float Valence,
    float Tempo,
    HashSet<string> Genres);

public sealed record SpotifyCatalogQuery(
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
/// Lightweight in-memory audio-feature catalog loaded from Data/spotify_songs.csv
/// for fast RAG retrieval without an external database.
/// </summary>
public sealed class SpotifyCatalog
{
    private readonly List<SpotifyCatalogTrack> _tracks;
    private readonly Dictionary<string, SpotifyCatalogTrack> _tracksById;
    private readonly HashSet<string> _availableGenres;

    private SpotifyCatalog(
        List<SpotifyCatalogTrack> tracks,
        Dictionary<string, SpotifyCatalogTrack> tracksById,
        HashSet<string> availableGenres)
    {
        _tracks = tracks;
        _tracksById = tracksById;
        _availableGenres = availableGenres;
    }

    public int TrackCount => _tracks.Count;

    public IReadOnlySet<string> AvailableGenres => _availableGenres;

    public bool TryGetById(string trackId, out SpotifyCatalogTrack track)
    {
        if (string.IsNullOrWhiteSpace(trackId))
        {
            track = default!;
            return false;
        }

        string normalized = trackId.Trim();
        const string prefix = "spotify:track:";
        if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[prefix.Length..];
        }

        return _tracksById.TryGetValue(normalized, out track!);
    }

    public static string GetPrimaryArtist(string artists)
    {
        if (string.IsNullOrWhiteSpace(artists))
        {
            return string.Empty;
        }

        int comma = artists.IndexOf(',');
        return (comma >= 0 ? artists[..comma] : artists).Trim();
    }

    public static string? FindDefaultCsvPath()
    {
        var baseDirCandidate = Path.Combine(AppContext.BaseDirectory, "Data", "spotify_songs.csv");
        if (File.Exists(baseDirCandidate))
        {
            return baseDirCandidate;
        }

        // Fallback when running from bin/Debug or bin/Release without copied CSV.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Data", "spotify_songs.csv");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static SpotifyCatalog LoadFromCsv(string csvPath, ILogger? logger = null)
    {
        if (!File.Exists(csvPath))
        {
            throw new FileNotFoundException("Spotify catalog CSV not found.", csvPath);
        }

        var byId = new Dictionary<string, SpotifyCatalogTrack>(StringComparer.Ordinal);
        var availableGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var reader = new StreamReader(csvPath, Encoding.UTF8);
        string? headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
        {
            return new SpotifyCatalog([], byId, availableGenres);
        }

        var headers = ParseCsvLine(headerLine);
        var col = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < headers.Count; i++)
        {
            string name = headers[i].Trim();
            if (name.Length > 0 && !col.ContainsKey(name))
            {
                col[name] = i;
            }
        }

        int idxTrackId = GetColumn(col, "track_id", 1);
        int idxArtists = GetColumn(col, "artists", 2);
        int idxAlbum = GetColumn(col, "album_name", 3);
        int idxTrackName = GetColumn(col, "track_name", 4);
        int idxPopularity = GetColumn(col, "popularity", 5);
        int idxExplicit = GetColumn(col, "explicit", 7);
        int idxDanceability = GetColumn(col, "danceability", 8);
        int idxEnergy = GetColumn(col, "energy", 9);
        int idxSpeechiness = GetColumn(col, "speechiness", 13);
        int idxAcousticness = GetColumn(col, "acousticness", 14);
        int idxInstrumentalness = GetColumn(col, "instrumentalness", 15);
        int idxValence = GetColumn(col, "valence", 17);
        int idxTempo = GetColumn(col, "tempo", 18);
        int idxGenre = GetColumn(col, "track_genre", 20);

        int requiredColumns = Math.Max(idxGenre, idxTempo) + 1;

        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var fields = ParseCsvLine(line);
            if (fields.Count < requiredColumns)
            {
                continue;
            }

            string trackId = fields[idxTrackId].Trim();
            string trackName = fields[idxTrackName].Trim();
            if (trackId.Length == 0 || trackName.Length == 0)
            {
                continue;
            }

            string genre = fields[idxGenre].Trim();
            if (genre.Length > 0)
            {
                availableGenres.Add(genre);
            }

            int popularity = ParseInt(fields[idxPopularity]);

            if (byId.TryGetValue(trackId, out var existing))
            {
                if (genre.Length > 0)
                {
                    existing.Genres.Add(genre);
                }

                if (popularity > existing.Popularity)
                {
                    byId[trackId] = existing with { Popularity = popularity };
                }

                continue;
            }

            var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (genre.Length > 0)
            {
                genres.Add(genre);
            }

            string artists = string.Join(", ", fields[idxArtists].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            string albumName = fields[idxAlbum].Trim();
            bool isExplicit = string.Equals(fields[idxExplicit].Trim(), "true", StringComparison.OrdinalIgnoreCase);

            byId[trackId] = new SpotifyCatalogTrack(
                TrackId: trackId,
                TrackName: trackName,
                Artists: artists,
                AlbumName: albumName,
                Popularity: popularity,
                Explicit: isExplicit,
                Danceability: ParseFloat(fields[idxDanceability]),
                Energy: ParseFloat(fields[idxEnergy]),
                Speechiness: ParseFloat(fields[idxSpeechiness]),
                Acousticness: ParseFloat(fields[idxAcousticness]),
                Instrumentalness: ParseFloat(fields[idxInstrumentalness]),
                Valence: ParseFloat(fields[idxValence]),
                Tempo: ParseFloat(fields[idxTempo]),
                Genres: genres);
        }

        var tracks = byId.Values.ToList();
        logger?.LogInformation(
            "Spotify catalog: loaded {TrackCount} unique tracks across {GenreCount} genres.",
            tracks.Count,
            availableGenres.Count);
        return new SpotifyCatalog(tracks, byId, availableGenres);
    }

    public IReadOnlyList<SpotifyCatalogTrack> Search(SpotifyCatalogQuery query)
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

        bool hasAudioTargets =
            query.Energy.HasValue
            || query.Valence.HasValue
            || query.Instrumentalness.HasValue
            || query.Acousticness.HasValue
            || query.Danceability.HasValue
            || query.Tempo.HasValue;

        IEnumerable<SpotifyCatalogTrack> candidates = _tracks;

        if (query.ExcludeExplicit)
        {
            candidates = candidates.Where(t => !t.Explicit);
        }

        if (query.ExcludedTrackIds is { Count: > 0 })
        {
            candidates = candidates.Where(t => !query.ExcludedTrackIds.Contains(t.TrackId));
        }

        // First narrow by requested genres if enough matching tracks exist.
        if (requestedGenres.Count > 0)
        {
            var genreMatched = candidates.Where(t => t.Genres.Overlaps(requestedGenres)).ToList();
            if (genreMatched.Count >= limit)
            {
                candidates = genreMatched;
            }
        }

        // Narrow by keywords if no audio targets were provided and keyword matches exist.
        if (!hasAudioTargets && keywordTokens.Length > 0)
        {
            var keywordMatched = candidates.Where(t => CountKeywordMatches(t, keywordTokens) > 0).ToList();
            if (keywordMatched.Count > 0)
            {
                candidates = keywordMatched;
            }
        }

        // Apply popularity floor only if enough tracks survive it.
        var candidateList = candidates as List<SpotifyCatalogTrack> ?? candidates.ToList();
        if (minPopularity > 0)
        {
            var popularEnough = candidateList.Where(t => t.Popularity >= minPopularity).ToList();
            if (popularEnough.Count >= limit)
            {
                candidateList = popularEnough;
            }
        }

        // Soft-exclude very recent artists when enough alternative tracks exist.
        if (query.ExcludedArtists is { Count: > 0 })
        {
            var freshArtists = candidateList
                .Where(t => !query.ExcludedArtists.Contains(GetPrimaryArtist(t.Artists)))
                .ToList();
            if (freshArtists.Count >= limit)
            {
                candidateList = freshArtists;
            }
        }

        var ranked = candidateList
            .Select(track => (Track: track, Score: ComputeDistanceScore(track, query, requestedGenres, keywordTokens)))
            .OrderBy(x => x.Score)
            .ThenByDescending(x => x.Track.Popularity);

        // Build a diverse top-K pool (max 1 track per primary artist) and sample from it
        // so consecutive pages of the same book get fresh, equally fitting shortlists.
        int poolSize = Math.Max(limit * 6, 48);
        var diversePool = new List<(SpotifyCatalogTrack Track, float Score)>(poolSize);
        var seenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ranked)
        {
            string primaryArtist = GetPrimaryArtist(item.Track.Artists);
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

    private static List<SpotifyCatalogTrack> WeightedSampleWithoutReplacement(
        List<(SpotifyCatalogTrack Track, float Score)> pool,
        int count)
    {
        var remaining = new List<(SpotifyCatalogTrack Track, float Score, double Weight)>(pool.Count);
        double decay = Math.Max(count, 4);
        for (int i = 0; i < pool.Count; i++)
        {
            double weight = Math.Exp(-i / decay);
            remaining.Add((pool[i].Track, pool[i].Score, weight));
        }

        var picked = new List<(SpotifyCatalogTrack Track, float Score)>(count);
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

    private static float ComputeDistanceScore(
        SpotifyCatalogTrack track,
        SpotifyCatalogQuery query,
        HashSet<string> requestedGenres,
        string[] keywordTokens)
    {
        float weightedSqSum = 0f;
        float weightTotal = 0f;

        if (query.Energy.HasValue)
        {
            float d = track.Energy - Math.Clamp(query.Energy.Value, 0f, 1f);
            weightedSqSum += 1.3f * d * d;
            weightTotal += 1.3f;
        }

        if (query.Valence.HasValue)
        {
            float d = track.Valence - Math.Clamp(query.Valence.Value, 0f, 1f);
            weightedSqSum += 1.3f * d * d;
            weightTotal += 1.3f;
        }

        if (query.Instrumentalness.HasValue)
        {
            float d = track.Instrumentalness - Math.Clamp(query.Instrumentalness.Value, 0f, 1f);
            weightedSqSum += 1.5f * d * d;
            weightTotal += 1.5f;
        }

        if (query.Acousticness.HasValue)
        {
            float d = track.Acousticness - Math.Clamp(query.Acousticness.Value, 0f, 1f);
            weightedSqSum += 1.0f * d * d;
            weightTotal += 1.0f;
        }

        if (query.Danceability.HasValue)
        {
            float d = track.Danceability - Math.Clamp(query.Danceability.Value, 0f, 1f);
            weightedSqSum += 0.7f * d * d;
            weightTotal += 0.7f;
        }

        if (query.Tempo.HasValue)
        {
            float d = Math.Clamp((track.Tempo - query.Tempo.Value) / 100f, -1f, 1f);
            weightedSqSum += 0.6f * d * d;
            weightTotal += 0.6f;
        }

        float score = weightTotal > 0f ? MathF.Sqrt(weightedSqSum / weightTotal) : 0f;

        if (requestedGenres.Count > 0 && track.Genres.Overlaps(requestedGenres))
        {
            score -= 0.20f;
        }

        if (keywordTokens.Length > 0)
        {
            int hits = CountKeywordMatches(track, keywordTokens);
            score -= 0.25f * hits;
        }

        // Gentle tie-breaker toward more recognizable tracks.
        score -= 0.08f * (track.Popularity / 100f);

        return score;
    }

    private static int CountKeywordMatches(SpotifyCatalogTrack track, string[] tokens)
    {
        int hits = 0;
        foreach (string token in tokens)
        {
            if (track.TrackName.Contains(token, StringComparison.OrdinalIgnoreCase)
                || track.Artists.Contains(token, StringComparison.OrdinalIgnoreCase)
                || track.AlbumName.Contains(token, StringComparison.OrdinalIgnoreCase)
                || track.Genres.Any(g => g.Contains(token, StringComparison.OrdinalIgnoreCase)))
            {
                hits++;
            }
        }

        return hits;
    }

    private static int GetColumn(Dictionary<string, int> columns, string name, int fallbackIndex) =>
        columns.TryGetValue(name, out int idx) ? idx : fallbackIndex;

    private static int ParseInt(string value) =>
        int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) ? result : 0;

    private static float ParseFloat(string value) =>
        float.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float result) ? result : 0f;

    /// <summary>
    /// Parses a single RFC-4180 CSV line supporting quoted fields and escaped double quotes ("").
    /// </summary>
    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>(21);
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        result.Add(current.ToString());
        return result;
    }
}
