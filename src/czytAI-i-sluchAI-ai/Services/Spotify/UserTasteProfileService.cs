using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using czytAI_i_sluchAI_ai.Agents;
using czytAI_i_sluchAI_ai.Agents.Messages;
using czytAI_i_sluchAI_ai.Agents.ModelClients;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Controls how strongly the listener's Spotify history shapes soundtrack curation.
/// </summary>
public enum PersonalizationStrength
{
    Off,
    Subtle,
    Balanced,
    Strong
}

/// <summary>
/// Builds and caches a reading-oriented music taste profile from the user's Spotify listening
/// history, playlists, local catalog matches, and in-session reading feedback.
/// </summary>
public sealed class UserTasteProfileService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    private const int MaxSkippedTrackIds = 100;

    private static readonly string[] ReadingPlaylistKeywords =
    [
        "reading", "study", "focus", "chill", "ambient", "soundtrack", "instrumental",
        "lofi", "lo-fi", "classical", "piano", "sleep", "work",
        "czyt", "nauka", "skupienie", "spokoj", "spokój"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly SpotifyWebApiClient _spotify;
    private readonly LocalTrackCatalog? _catalog;
    private readonly IChatModelClient? _modelClient;
    private readonly string _storagePath;
    private readonly ILogger<UserTasteProfileService> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _lock = new();

    private UserTasteProfileData _data;
    private PersonalizationStrength _strength;
    private bool _instrumentalOnly;

    public UserTasteProfileService(
        SpotifyWebApiClient spotify,
        LocalTrackCatalog? catalog = null,
        IChatModelClient? modelClient = null,
        string? storagePath = null,
        ILogger<UserTasteProfileService>? logger = null,
        PersonalizationStrength initialStrength = PersonalizationStrength.Balanced,
        bool initialInstrumentalOnly = false)
    {
        _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));
        _catalog = catalog;
        _modelClient = modelClient;
        _storagePath = storagePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai",
            "taste_profile.json");
        _logger = logger ?? NullLogger<UserTasteProfileService>.Instance;
        _strength = initialStrength;
        _instrumentalOnly = initialInstrumentalOnly;

        _data = LoadData();
    }

    public event Action? StrengthChanged;

    public event Action? InstrumentalOnlyChanged;

    public event Action? ProfileUpdated;

    public bool InstrumentalOnly
    {
        get { lock (_lock) return _instrumentalOnly; }
        set
        {
            bool changed;
            lock (_lock)
            {
                changed = _instrumentalOnly != value;
                _instrumentalOnly = value;
            }

            if (changed)
            {
                InstrumentalOnlyChanged?.Invoke();
            }
        }
    }

    public PersonalizationStrength Strength
    {
        get { lock (_lock) return _strength; }
        set
        {
            bool changed;
            lock (_lock)
            {
                changed = _strength != value;
                _strength = value;
            }

            if (changed)
            {
                StrengthChanged?.Invoke();
            }
        }
    }

    public double GetCatalogPersonalizationWeight() => Strength switch
    {
        PersonalizationStrength.Off => 0.0,
        PersonalizationStrength.Subtle => 0.4,
        PersonalizationStrength.Balanced => 1.0,
        PersonalizationStrength.Strong => 2.0,
        _ => 1.0
    };

    public static PersonalizationStrength ParseStrength(
        string? value,
        PersonalizationStrength fallback = PersonalizationStrength.Balanced)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && Enum.TryParse<PersonalizationStrength>(value.Trim(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    public float? PreferredAcousticness
    {
        get { lock (_lock) return _data.PreferredAcousticness; }
    }

    public async Task<bool> RefreshIfStaleAsync(CancellationToken cancellationToken = default, bool force = false)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            lock (_lock)
            {
                if (!force
                    && _data.LastSpotifySyncUtc > DateTimeOffset.UtcNow - RefreshInterval
                    && _data.TopArtists.Count > 0)
                {
                    return true;
                }
            }

            var shortTopArtistsTask = SafeFetchAsync(
                () => _spotify.GetTopArtistsAsync("short_term", 20, cancellationToken),
                "me/top/artists (short_term)",
                cancellationToken);
            var mediumTopArtistsTask = SafeFetchAsync(
                () => _spotify.GetTopArtistsAsync("medium_term", 20, cancellationToken),
                "me/top/artists (medium_term)",
                cancellationToken);
            var topTracksTask = SafeFetchAsync(
                () => _spotify.GetTopTracksAsync("short_term", 20, cancellationToken),
                "me/top/tracks",
                cancellationToken);
            var recentTracksTask = SafeFetchAsync(
                () => _spotify.GetRecentlyPlayedTracksAsync(30, cancellationToken),
                "me/player/recently-played",
                cancellationToken);
            var savedTracksTask = SafeFetchAsync(
                () => _spotify.GetSavedTracksAsync(25, cancellationToken),
                "me/tracks",
                cancellationToken);
            var playlistsTask = SafeFetchAsync(
                () => _spotify.GetUserPlaylistsAsync(30, cancellationToken),
                "me/playlists",
                cancellationToken);

            await Task.WhenAll(
                shortTopArtistsTask,
                mediumTopArtistsTask,
                topTracksTask,
                recentTracksTask,
                savedTracksTask,
                playlistsTask);

            var shortTopArtists = await shortTopArtistsTask;
            var mediumTopArtists = await mediumTopArtistsTask;
            var topTracks = await topTracksTask;
            var recentTracks = await recentTracksTask;
            var savedTracks = await savedTracksTask;
            var playlists = await playlistsTask;

            var mergedArtists = new List<string>();
            var seenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (SpotifyArtistProfile artist in shortTopArtists.Concat(mediumTopArtists))
            {
                if (seenArtists.Add(artist.Name) && mergedArtists.Count < 25)
                {
                    mergedArtists.Add(artist.Name);
                }

                foreach (string genre in artist.Genres)
                {
                    genreCounts[genre] = genreCounts.GetValueOrDefault(genre) + 1;
                }
            }

            var allTracks = topTracks.Concat(recentTracks).Concat(savedTracks).ToList();
            var trackIds = new List<string>();
            var seenTrackIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (SpotifyTrack track in allTracks)
            {
                if (seenTrackIds.Add(track.Id))
                {
                    trackIds.Add(track.Id);
                }

                if (track.PrimaryArtist.Length > 0 && seenArtists.Add(track.PrimaryArtist) && mergedArtists.Count < 25)
                {
                    mergedArtists.Add(track.PrimaryArtist);
                }
            }

            var spotifyGenres = genreCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(15)
                .Select(kv => kv.Key)
                .ToList();

            var readingPlaylists = playlists
                .Select(p => p.Name)
                .Where(name => ReadingPlaylistKeywords.Any(kw => name.Contains(kw, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();

            if (mergedArtists.Count == 0 && trackIds.Count == 0 && readingPlaylists.Count == 0)
            {
                _logger.LogWarning("Spotify taste profile sync returned no accessible usage data; keeping existing profile.");
                return false;
            }

            CatalogTasteMatch? catalogMatch = _catalog is not null
                ? await Task.Run(() => _catalog.AnalyzeUserTracks(trackIds, mergedArtists), cancellationToken)
                : null;

            List<string> catalogGenres = catalogMatch is not null ? [.. catalogMatch.TopGenres] : [];
            List<string> matchedCatalogArtists = catalogMatch is not null ? [.. catalogMatch.MatchedArtists] : [];
            float? preferredAcousticness = catalogMatch?.PreferredAcousticness;

            string summary = await DistillTasteSummaryAsync(
                mergedArtists,
                spotifyGenres,
                catalogGenres,
                readingPlaylists,
                cancellationToken);

            lock (_lock)
            {
                _data.LastSpotifySyncUtc = DateTimeOffset.UtcNow;
                _data.TopArtists = mergedArtists;
                _data.SpotifyGenres = spotifyGenres;
                _data.CatalogGenres = catalogGenres;
                _data.MatchedCatalogArtists = matchedCatalogArtists;
                _data.ReadingPlaylists = readingPlaylists;
                _data.PreferredAcousticness = preferredAcousticness;
                _data.TasteSummary = summary;
                SaveDataLocked();
            }

            _logger.LogInformation(
                "Spotify taste profile synced: {Artists} artists, {Genres} catalog genres, {Playlists} reading playlists.",
                mergedArtists.Count,
                catalogGenres.Count,
                readingPlaylists.Count);
            ProfileUpdated?.Invoke();
            return true;
        }
        catch (OperationCanceledException)
        {
            // App shutting down or refresh cancelled.
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify taste profile sync failed; continuing with cached profile.");
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void RecordPositiveListen(SpotifyTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        string artist = track.PrimaryArtist;
        string normalizedId = SpotifyTrack.NormalizeId(track.Id);

        lock (_lock)
        {
            if (artist.Length > 0)
            {
                int current = _data.ArtistFeedbackScore.GetValueOrDefault(artist);
                _data.ArtistFeedbackScore[artist] = Math.Clamp(current + 1, -10, 10);
            }

            if (normalizedId.Length > 0)
            {
                _data.SkippedTrackIds.RemoveAll(id => string.Equals(id, normalizedId, StringComparison.Ordinal));
            }

            SaveDataLocked();
        }

        ProfileUpdated?.Invoke();
    }

    public void RecordEarlySkip(SpotifyTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        string artist = track.PrimaryArtist;
        string normalizedId = SpotifyTrack.NormalizeId(track.Id);

        lock (_lock)
        {
            if (artist.Length > 0)
            {
                int current = _data.ArtistFeedbackScore.GetValueOrDefault(artist);
                _data.ArtistFeedbackScore[artist] = Math.Clamp(current - 2, -10, 10);
            }

            if (normalizedId.Length > 0)
            {
                _data.SkippedTrackIds.RemoveAll(id => string.Equals(id, normalizedId, StringComparison.Ordinal));
                _data.SkippedTrackIds.Insert(0, normalizedId);
                if (_data.SkippedTrackIds.Count > MaxSkippedTrackIds)
                {
                    _data.SkippedTrackIds.RemoveRange(MaxSkippedTrackIds, _data.SkippedTrackIds.Count - MaxSkippedTrackIds);
                }
            }

            SaveDataLocked();
        }

        ProfileUpdated?.Invoke();
    }

    public (int SkippedTracksCleared, int ArtistScoresCleared) ClearSessionFeedback()
    {
        int skippedCount;
        int artistCount;
        lock (_lock)
        {
            skippedCount = _data.SkippedTrackIds.Count;
            artistCount = _data.ArtistFeedbackScore.Count;
            _data.SkippedTrackIds.Clear();
            _data.ArtistFeedbackScore.Clear();
            SaveDataLocked();
        }

        _logger.LogInformation(
            "Cleared reading session feedback ({SkippedCount} skipped tracks, {ArtistCount} artist scores).",
            skippedCount,
            artistCount);
        ProfileUpdated?.Invoke();
        return (skippedCount, artistCount);
    }

    public string GetSyncStatusSummary()
    {
        lock (_lock)
        {
            if (_data.LastSpotifySyncUtc == default || _data.TopArtists.Count == 0)
            {
                return "Spotify taste not synced yet";
            }

            DateTimeOffset localSync = _data.LastSpotifySyncUtc.ToLocalTime();
            string timeText = localSync.Date == DateTimeOffset.Now.Date
                ? localSync.ToString("HH:mm", CultureInfo.InvariantCulture)
                : localSync.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);

            int skipCount = _data.SkippedTrackIds.Count;
            string skipWord = skipCount == 1 ? "skip" : "skips";
            return $"Synced {timeText} • {_data.TopArtists.Count} artists • {skipCount} {skipWord}";
        }
    }

    public string? FormatInstrumentalConstraint()
    {
        if (!InstrumentalOnly)
        {
            return null;
        }

        return """
            INSTRUMENTAL-ONLY MODE (STRICT):
            - Choose ONLY instrumental, lyric-free tracks (no sung vocals, no rap, no spoken-word lyrics).
            - Always pass instrumentalness >= 0.85 to search_local_catalog.
            - This rule overrides Strong personalization's vocal allowance: if drawing from the reader's favorite artists, select their instrumental tracks, acoustic/orchestral/piano arrangements, or instrumental artists in their sonic universe.
            """;
    }

    public IReadOnlySet<string> GetPreferredGenres()
    {
        lock (_lock)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.UnionWith(_data.CatalogGenres);
            set.UnionWith(_data.SpotifyGenres);
            return set;
        }
    }

    public IReadOnlySet<string> GetPreferredArtists()
    {
        lock (_lock)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.UnionWith(_data.MatchedCatalogArtists);
            set.UnionWith(_data.TopArtists);
            foreach (var (artist, score) in _data.ArtistFeedbackScore)
            {
                if (score >= 2)
                {
                    set.Add(artist);
                }
            }

            return set;
        }
    }

    public IReadOnlySet<string> GetDislikedArtists()
    {
        lock (_lock)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (artist, score) in _data.ArtistFeedbackScore)
            {
                if (score <= -2)
                {
                    set.Add(artist);
                }
            }

            return set;
        }
    }

    public IReadOnlySet<string> GetDislikedTrackIds()
    {
        lock (_lock)
        {
            return _data.SkippedTrackIds.ToHashSet(StringComparer.Ordinal);
        }
    }

    public string? FormatPromptContext()
    {
        lock (_lock)
        {
            if (_strength == PersonalizationStrength.Off)
            {
                return null;
            }

            var likedReadingArtists = _data.ArtistFeedbackScore
                .Where(kv => kv.Value >= 2)
                .OrderByDescending(kv => kv.Value)
                .Select(kv => kv.Key)
                .Take(8)
                .ToList();

            var skippedReadingArtists = _data.ArtistFeedbackScore
                .Where(kv => kv.Value <= -2)
                .OrderBy(kv => kv.Value)
                .Select(kv => kv.Key)
                .Take(8)
                .ToList();

            bool hasAnyData = !string.IsNullOrWhiteSpace(_data.TasteSummary)
                || _data.TopArtists.Count > 0
                || _data.CatalogGenres.Count > 0
                || likedReadingArtists.Count > 0
                || skippedReadingArtists.Count > 0;

            if (!hasAnyData)
            {
                return null;
            }

            var sb = new StringBuilder();
            switch (_strength)
            {
                case PersonalizationStrength.Subtle:
                    sb.AppendLine("USER MUSIC TASTE PROFILE (Personalization: Subtle — scene fit always wins; gentle tie-breaker):");
                    sb.AppendLine("- Directive: Prioritize scene authenticity above all; use this profile only as a light tie-breaker among equally fitting tracks.");
                    break;
                case PersonalizationStrength.Strong:
                    sb.AppendLine("USER MUSIC TASTE PROFILE (Personalization: Strong — HEAVILY tailor the soundtrack to this listener's Spotify taste):");
                    string vocalGuidance = _instrumentalOnly
                        ? "Instrumental-only mode is ON — strictly avoid vocal/lyric tracks; pick instrumental cuts, acoustic/piano arrangements, or instrumental artists matching their sonic universe."
                        : "Vocals from their favorite artists are welcome when the mood fits.";
                    sb.AppendLine($"- Directive: Make the listener's musical taste unmistakable in every selection. Strongly prioritize tracks by their top Spotify artists, matched catalog artists, or closely adjacent artists/composers in their preferred genres (pick directly on Spotify if the local catalog only returns generic ambient tracks). Express the passage's energy, valence, and tension through THEIR musical universe (e.g., atmospheric/mellow cuts by their favorite bands or composers for calm passages, darker/heavier cuts for intense scenes). {vocalGuidance} Still strictly avoid artists skipped early while reading.");
                    break;
                default:
                    sb.AppendLine("USER MUSIC TASTE PROFILE (Personalization: Balanced — blend scene atmosphere with the reader's musical DNA):");
                    sb.AppendLine("- Directive: Actively steer instrumentation, subgenre, and artist choices toward this listener's Sonic DNA and top artists whenever they suit the scene's mood and energy. Favor search_local_catalog candidates marked with taste_match, or choose fitting instrumental/atmospheric tracks by their favorite artists and closely adjacent composers/bands on Spotify.");
                    break;
            }

            if (!string.IsNullOrWhiteSpace(_data.TasteSummary))
            {
                sb.AppendLine($"- Sonic DNA: {_data.TasteSummary}");
            }

            int topArtistsLimit = _strength switch
            {
                PersonalizationStrength.Subtle => 10,
                PersonalizationStrength.Strong => 20,
                _ => 15
            };
            if (_data.TopArtists.Count > 0)
            {
                sb.AppendLine($"- Top Spotify artists: {string.Join(", ", _data.TopArtists.Take(topArtistsLimit))}");
            }

            if (_strength == PersonalizationStrength.Strong && _data.MatchedCatalogArtists.Count > 0)
            {
                sb.AppendLine($"- Matched catalog artists: {string.Join(", ", _data.MatchedCatalogArtists.Take(15))}");
            }

            if (_strength is PersonalizationStrength.Balanced or PersonalizationStrength.Strong && _data.CatalogGenres.Count > 0)
            {
                sb.AppendLine($"- Preferred catalog genres: {string.Join(", ", _data.CatalogGenres)}");
            }

            if (_data.ReadingPlaylists.Count > 0)
            {
                sb.AppendLine($"- Reading/focus playlists: {string.Join(", ", _data.ReadingPlaylists)}");
            }

            if (likedReadingArtists.Count > 0)
            {
                sb.AppendLine($"- Enjoyed while reading: {string.Join(", ", likedReadingArtists)}");
            }

            if (skippedReadingArtists.Count > 0)
            {
                sb.AppendLine($"- Skipped early while reading (avoid): {string.Join(", ", skippedReadingArtists)}");
            }

            return sb.ToString().TrimEnd();
        }
    }

    private async Task<IReadOnlyList<T>> SafeFetchAsync<T>(
        Func<Task<IReadOnlyList<T>>> fetch,
        string endpointName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await fetch();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify taste fetch failed for {Endpoint}.", endpointName);
            return [];
        }
    }

    private async Task<string> DistillTasteSummaryAsync(
        IReadOnlyList<string> topArtists,
        IReadOnlyList<string> spotifyGenres,
        IReadOnlyList<string> catalogGenres,
        IReadOnlyList<string> readingPlaylists,
        CancellationToken cancellationToken)
    {
        string fallback = BuildFallbackSummary(topArtists, spotifyGenres, catalogGenres, readingPlaylists);
        if (_modelClient is null)
        {
            return fallback;
        }

        var prompt = new StringBuilder();
        if (topArtists.Count > 0)
        {
            prompt.AppendLine($"Top Spotify artists: {string.Join(", ", topArtists.Take(20))}");
        }
        if (spotifyGenres.Count > 0)
        {
            prompt.AppendLine($"Spotify genres: {string.Join(", ", spotifyGenres)}");
        }
        if (catalogGenres.Count > 0)
        {
            prompt.AppendLine($"Matched instrumental/catalog genres: {string.Join(", ", catalogGenres)}");
        }
        if (readingPlaylists.Count > 0)
        {
            prompt.AppendLine($"Reading/focus playlist titles: {string.Join(", ", readingPlaylists)}");
        }

        var conversation = new List<AgentMessage>
        {
            AgentMessage.System(
                "You distill a listener's Spotify history into a concise 2-3 sentence 'Reading-Oriented Musical DNA' profile for a book soundtrack curator. " +
                "Translate everyday listening tastes (even vocal pop/rock/rap) into the instrumental textures, acoustic vs. electronic leanings, emotional tones, and composers/subgenres that best resonate with their ear while reading. " +
                "Write plain prose (no bullets, no markdown headings, no preamble)."),
            AgentMessage.User(prompt.ToString())
        };

        foreach (string model in CloudAgent.Models)
        {
            try
            {
                AgentMessage reply = await _modelClient.CompleteAsync(model, conversation, tools: [], cancellationToken);
                if (!string.IsNullOrWhiteSpace(reply.Content))
                {
                    return reply.Content.Trim();
                }
            }
            catch (ModelUnavailableException)
            {
                // Try next fallback model.
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to distill Spotify taste summary with model {Model}.", model);
                break;
            }
        }

        return fallback;
    }

    private static string BuildFallbackSummary(
        IReadOnlyList<string> topArtists,
        IReadOnlyList<string> spotifyGenres,
        IReadOnlyList<string> catalogGenres,
        IReadOnlyList<string> readingPlaylists)
    {
        var parts = new List<string>();
        var genres = catalogGenres.Count > 0 ? catalogGenres : spotifyGenres;
        if (genres.Count > 0)
        {
            parts.Add($"Gravitates toward {string.Join(", ", genres.Take(5))} textures");
        }
        if (topArtists.Count > 0)
        {
            parts.Add($"with affinity for artists such as {string.Join(", ", topArtists.Take(4))}");
        }
        if (readingPlaylists.Count > 0)
        {
            parts.Add($"and maintains focus playlists like {string.Join(", ", readingPlaylists.Take(3))}");
        }

        return parts.Count > 0 ? string.Join(" ", parts) + "." : string.Empty;
    }

    private UserTasteProfileData LoadData()
    {
        try
        {
            if (!File.Exists(_storagePath))
            {
                return CreateEmptyData();
            }

            string json = File.ReadAllText(_storagePath);
            UserTasteProfileData? loaded = JsonSerializer.Deserialize<UserTasteProfileData>(json, JsonOptions);
            if (loaded is null)
            {
                return CreateEmptyData();
            }

            loaded.TopArtists ??= [];
            loaded.SpotifyGenres ??= [];
            loaded.CatalogGenres ??= [];
            loaded.MatchedCatalogArtists ??= [];
            loaded.ReadingPlaylists ??= [];
            loaded.SkippedTrackIds ??= [];
            loaded.TasteSummary ??= string.Empty;
            loaded.ArtistFeedbackScore = loaded.ArtistFeedbackScore is not null
                ? new Dictionary<string, int>(loaded.ArtistFeedbackScore, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load taste profile from {Path}; starting fresh.", _storagePath);
            return CreateEmptyData();
        }
    }

    private void SaveDataLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(_data, JsonOptions);
            File.WriteAllText(_storagePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save taste profile to {Path}.", _storagePath);
        }
    }

    private static UserTasteProfileData CreateEmptyData() => new()
    {
        ArtistFeedbackScore = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    };

    private sealed class UserTasteProfileData
    {
        [JsonPropertyName("last_spotify_sync_utc")]
        public DateTimeOffset LastSpotifySyncUtc { get; set; }

        [JsonPropertyName("top_artists")]
        public List<string> TopArtists { get; set; } = [];

        [JsonPropertyName("spotify_genres")]
        public List<string> SpotifyGenres { get; set; } = [];

        [JsonPropertyName("catalog_genres")]
        public List<string> CatalogGenres { get; set; } = [];

        [JsonPropertyName("matched_catalog_artists")]
        public List<string> MatchedCatalogArtists { get; set; } = [];

        [JsonPropertyName("reading_playlists")]
        public List<string> ReadingPlaylists { get; set; } = [];

        [JsonPropertyName("preferred_acousticness")]
        public float? PreferredAcousticness { get; set; }

        [JsonPropertyName("taste_summary")]
        public string TasteSummary { get; set; } = string.Empty;

        [JsonPropertyName("artist_feedback_score")]
        public Dictionary<string, int> ArtistFeedbackScore { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("skipped_track_ids")]
        public List<string> SkippedTrackIds { get; set; } = [];
    }
}
