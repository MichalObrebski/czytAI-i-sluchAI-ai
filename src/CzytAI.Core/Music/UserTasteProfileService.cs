using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Music;
using CzytAI.Core.LocalCatalog;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Core.Music;

/// <summary>
/// Controls how strongly the listener's listening history shapes soundtrack curation.
/// </summary>
public enum PersonalizationStrength {
    Off,
    Subtle,
    Balanced,
    Strong
}

/// <summary>
/// Builds and caches a reading-oriented music taste profile from the user's listening
/// history (when supported by the music provider), local catalog matches, and in-session feedback.
/// </summary>
public sealed class UserTasteProfileService {
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    private const int MaxSkippedTrackIds = 100;

    private static readonly string[] ReadingPlaylistKeywords =
    [
        "reading", "study", "focus", "chill", "ambient", "soundtrack", "instrumental",
        "lofi", "lo-fi", "classical", "piano", "sleep", "work",
        "czyt", "nauka", "skupienie", "spokoj", "spokój"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IUserListeningHistorySource? _historySource;
    private readonly LocalTrackCatalog? _catalog;
    private readonly ITextSummarizer? _textSummarizer;
    private readonly string _storagePath;
    private readonly ILogger<UserTasteProfileService> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly Lock _lock = new();

    private readonly UserTasteProfileData _data;
    private PersonalizationStrength _strength;
    private bool _instrumentalOnly;

    public UserTasteProfileService(
        IUserListeningHistorySource? historySource = null,
        LocalTrackCatalog? catalog = null,
        ITextSummarizer? textSummarizer = null,
        string? storagePath = null,
        ILogger<UserTasteProfileService>? logger = null,
        PersonalizationStrength initialStrength = PersonalizationStrength.Balanced,
        bool initialInstrumentalOnly = false) {
        _historySource = historySource;
        _catalog = catalog;
        _textSummarizer = textSummarizer;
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

    public bool InstrumentalOnly {
        get { lock (_lock) return _instrumentalOnly; }
        set {
            bool changed;
            lock (_lock) {
                changed = _instrumentalOnly != value;
                _instrumentalOnly = value;
            }

            if (changed) {
                InstrumentalOnlyChanged?.Invoke();
            }
        }
    }

    public PersonalizationStrength Strength {
        get { lock (_lock) return _strength; }
        set {
            bool changed;
            lock (_lock) {
                changed = _strength != value;
                _strength = value;
            }

            if (changed) {
                StrengthChanged?.Invoke();
            }
        }
    }

    public double GetCatalogPersonalizationWeight() => Strength switch {
        PersonalizationStrength.Off => 0.0,
        PersonalizationStrength.Subtle => 0.4,
        PersonalizationStrength.Balanced => 1.0,
        PersonalizationStrength.Strong => 2.0,
        _ => 1.0
    };

    public static PersonalizationStrength ParseStrength(
        string? value,
        PersonalizationStrength fallback = PersonalizationStrength.Balanced) {
        return !string.IsNullOrWhiteSpace(value)
            && Enum.TryParse<PersonalizationStrength>(value.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : fallback;
    }

    public float? PreferredAcousticness {
        get { lock (_lock) return _data.PreferredAcousticness; }
    }

    public async Task<bool> RefreshIfStaleAsync(CancellationToken cancellationToken = default, bool force = false) {
        if (_historySource is null) {
            return false;
        }

        await _refreshLock.WaitAsync(cancellationToken);
        try {
            lock (_lock) {
                if (!force
                    && _data.LastSyncUtc > DateTimeOffset.UtcNow - RefreshInterval
                    && _data.TopArtists.Count > 0) {
                    return true;
                }
            }

            UserListeningSnapshot? snapshot = await _historySource.FetchListeningHistoryAsync(cancellationToken);
            if (snapshot is null) {
                _logger.LogWarning("Music taste profile sync returned no accessible usage data; keeping existing profile.");
                return false;
            }

            var mergedArtists = new List<string>();
            var seenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (ArtistProfile artist in snapshot.TopArtists) {
                if (!string.IsNullOrWhiteSpace(artist.Name) && seenArtists.Add(artist.Name) && mergedArtists.Count < 25) {
                    mergedArtists.Add(artist.Name);
                }

                foreach (string genre in artist.Genres) {
                    if (!string.IsNullOrWhiteSpace(genre)) {
                        genreCounts[genre] = genreCounts.GetValueOrDefault(genre) + 1;
                    }
                }
            }

            var allTracks = snapshot.TopTracks
                .Concat(snapshot.RecentTracks)
                .Concat(snapshot.SavedTracks)
                .ToList();
            var trackIds = new List<string>();
            var seenTrackIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (MusicTrack track in allTracks) {
                string nativeId = MusicTrack.StripProviderPrefix(track.NativeId);
                if (nativeId.Length > 0 && seenTrackIds.Add(nativeId)) {
                    trackIds.Add(nativeId);
                }

                if (track.PrimaryArtist.Length > 0 && seenArtists.Add(track.PrimaryArtist) && mergedArtists.Count < 25) {
                    mergedArtists.Add(track.PrimaryArtist);
                }
            }

            var providerGenres = genreCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(15)
                .Select(kv => kv.Key)
                .ToList();

            var readingPlaylists = snapshot.PlaylistNames
                .Where(name => !string.IsNullOrWhiteSpace(name)
                    && ReadingPlaylistKeywords.Any(kw => name.Contains(kw, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();

            if (mergedArtists.Count == 0 && trackIds.Count == 0 && readingPlaylists.Count == 0) {
                _logger.LogWarning("Music taste profile sync returned no accessible usage data; keeping existing profile.");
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
                providerGenres,
                catalogGenres,
                readingPlaylists,
                cancellationToken);

            lock (_lock) {
                _data.LastSyncUtc = DateTimeOffset.UtcNow;
                _data.TopArtists = mergedArtists;
                _data.ProviderGenres = providerGenres;
                _data.CatalogGenres = catalogGenres;
                _data.MatchedCatalogArtists = matchedCatalogArtists;
                _data.ReadingPlaylists = readingPlaylists;
                _data.PreferredAcousticness = preferredAcousticness;
                _data.TasteSummary = summary;
                SaveDataLocked();
            }

            _logger.LogInformation(
                "Music taste profile synced: {Artists} artists, {Genres} catalog genres, {Playlists} reading playlists.",
                mergedArtists.Count,
                catalogGenres.Count,
                readingPlaylists.Count);
            ProfileUpdated?.Invoke();
            return true;
        }
        catch (OperationCanceledException) {
            return false;
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Music taste profile sync failed; continuing with cached profile.");
            return false;
        }
        finally {
            _refreshLock.Release();
        }
    }

    public void RecordPositiveListen(MusicTrack track) {
        ArgumentNullException.ThrowIfNull(track);
        string artist = track.PrimaryArtist;
        string nativeId = MusicTrack.StripProviderPrefix(track.NativeId);
        string qualifiedId = track.QualifiedId;

        lock (_lock) {
            if (artist.Length > 0) {
                int current = _data.ArtistFeedbackScore.GetValueOrDefault(artist);
                _data.ArtistFeedbackScore[artist] = Math.Clamp(current + 1, -10, 10);
            }

            if (nativeId.Length > 0 || qualifiedId.Length > 0) {
                _data.SkippedTrackIds.RemoveAll(id =>
                    string.Equals(id, nativeId, StringComparison.Ordinal)
                    || string.Equals(id, qualifiedId, StringComparison.Ordinal));
            }

            SaveDataLocked();
        }

        ProfileUpdated?.Invoke();
    }

    public void RecordEarlySkip(MusicTrack track) {
        ArgumentNullException.ThrowIfNull(track);
        string artist = track.PrimaryArtist;
        string nativeId = MusicTrack.StripProviderPrefix(track.NativeId);

        lock (_lock) {
            if (artist.Length > 0) {
                int current = _data.ArtistFeedbackScore.GetValueOrDefault(artist);
                _data.ArtistFeedbackScore[artist] = Math.Clamp(current - 2, -10, 10);
            }

            if (nativeId.Length > 0) {
                _data.SkippedTrackIds.RemoveAll(id => string.Equals(id, nativeId, StringComparison.Ordinal));
                _data.SkippedTrackIds.Insert(0, nativeId);
                if (_data.SkippedTrackIds.Count > MaxSkippedTrackIds) {
                    _data.SkippedTrackIds.RemoveRange(MaxSkippedTrackIds, _data.SkippedTrackIds.Count - MaxSkippedTrackIds);
                }
            }

            SaveDataLocked();
        }

        ProfileUpdated?.Invoke();
    }

    public (int SkippedTracksCleared, int ArtistScoresCleared) ClearSessionFeedback() {
        int skippedCount;
        int artistCount;
        lock (_lock) {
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

    public string GetSyncStatusSummary() {
        lock (_lock) {
            if (_data.LastSyncUtc == default || _data.TopArtists.Count == 0) {
                return _historySource is null ? "Taste history unavailable for this provider" : "Music taste not synced yet";
            }

            DateTimeOffset localSync = _data.LastSyncUtc.ToLocalTime();
            string timeText = localSync.Date == DateTimeOffset.Now.Date
                ? localSync.ToString("HH:mm", CultureInfo.InvariantCulture)
                : localSync.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);

            int skipCount = _data.SkippedTrackIds.Count;
            string skipWord = skipCount == 1 ? "skip" : "skips";
            return $"Synced {timeText} • {_data.TopArtists.Count} artists • {skipCount} {skipWord}";
        }
    }

    public string? FormatInstrumentalConstraint() {
        return !InstrumentalOnly
            ? null
            : """
            INSTRUMENTAL-ONLY MODE (STRICT):
            - Choose ONLY instrumental, lyric-free tracks (no sung vocals, no rap, no spoken-word lyrics).
            - Always pass instrumentalness >= 0.85 to search_local_catalog.
            - This rule overrides Strong personalization's vocal allowance: if drawing from the reader's favorite artists, select their instrumental tracks, acoustic/orchestral/piano arrangements, or instrumental artists in their sonic universe.
            """;
    }

    public IReadOnlySet<string> GetPreferredGenres() {
        lock (_lock) {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.UnionWith(_data.CatalogGenres);
            set.UnionWith(_data.ProviderGenres);
            return set;
        }
    }

    public IReadOnlySet<string> GetPreferredArtists() {
        lock (_lock) {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.UnionWith(_data.MatchedCatalogArtists);
            set.UnionWith(_data.TopArtists);
            foreach (var (artist, score) in _data.ArtistFeedbackScore) {
                if (score >= 2) {
                    set.Add(artist);
                }
            }

            return set;
        }
    }

    public IReadOnlySet<string> GetDislikedArtists() {
        lock (_lock) {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (artist, score) in _data.ArtistFeedbackScore) {
                if (score <= -2) {
                    set.Add(artist);
                }
            }

            return set;
        }
    }

    public IReadOnlySet<string> GetDislikedTrackIds() {
        lock (_lock) {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in _data.SkippedTrackIds) {
                if (!string.IsNullOrWhiteSpace(id)) {
                    set.Add(id);
                    set.Add(MusicTrack.StripProviderPrefix(id));
                }
            }

            return set;
        }
    }

    public string? FormatPromptContext() {
        lock (_lock) {
            if (_strength == PersonalizationStrength.Off) {
                return null;
            }

            var likedArtists = _data.ArtistFeedbackScore
                .Where(kv => kv.Value >= 2)
                .OrderByDescending(kv => kv.Value)
                .Select(kv => kv.Key)
                .Take(8)
                .ToList();

            var skippedArtists = _data.ArtistFeedbackScore
                .Where(kv => kv.Value <= -2)
                .OrderBy(kv => kv.Value)
                .Select(kv => kv.Key)
                .Take(8)
                .ToList();

            bool hasAnyData = !string.IsNullOrWhiteSpace(_data.TasteSummary)
                || _data.TopArtists.Count > 0
                || _data.CatalogGenres.Count > 0
                || likedArtists.Count > 0
                || skippedArtists.Count > 0;

            if (!hasAnyData) {
                return null;
            }

            var sb = new StringBuilder();
            switch (_strength) {
                case PersonalizationStrength.Subtle:
                    sb.AppendLine("USER MUSIC TASTE PROFILE (Personalization: Subtle — scene fit always wins; gentle tie-breaker):");
                    sb.AppendLine("- Directive: Prioritize scene authenticity above all; use this profile only as a light tie-breaker among equally fitting tracks.");
                    break;
                case PersonalizationStrength.Strong:
                    sb.AppendLine("USER MUSIC TASTE PROFILE (Personalization: Strong — HEAVILY tailor the soundtrack to this listener's taste):");
                    string vocalGuidance = _instrumentalOnly
                        ? "Instrumental-only mode is ON — strictly avoid vocal/lyric tracks; pick instrumental cuts, acoustic/piano arrangements, or instrumental artists matching their sonic universe."
                        : "Vocals from their favorite artists are welcome when the mood fits.";
                    sb.AppendLine($"- Directive: Make the listener's musical taste unmistakable in every selection. Strongly prioritize tracks by their top artists, matched catalog artists, or closely adjacent artists/composers in their preferred genres (pick directly via search_music if the local catalog only returns generic ambient tracks). Express the passage's energy, valence, and tension through THEIR musical universe (e.g., atmospheric/mellow cuts by their favorite bands or composers for calm passages, darker/heavier cuts for intense scenes). {vocalGuidance} Still strictly avoid artists skipped early during the session.");
                    break;
                default:
                    sb.AppendLine("USER MUSIC TASTE PROFILE (Personalization: Balanced — blend scene atmosphere with the listener's musical DNA):");
                    sb.AppendLine("- Directive: Actively steer instrumentation, subgenre, and artist choices toward this listener's Sonic DNA and top artists whenever they suit the scene's mood and energy. Favor search_local_catalog candidates marked with taste_match, or choose fitting instrumental/atmospheric tracks by their favorite artists and closely adjacent composers/bands via search_music.");
                    break;
            }

            if (!string.IsNullOrWhiteSpace(_data.TasteSummary)) {
                sb.AppendLine($"- Sonic DNA: {_data.TasteSummary}");
            }

            int topArtistsLimit = _strength switch {
                PersonalizationStrength.Subtle => 10,
                PersonalizationStrength.Strong => 20,
                _ => 15
            };
            if (_data.TopArtists.Count > 0) {
                sb.AppendLine($"- Top favorite artists: {string.Join(", ", _data.TopArtists.Take(topArtistsLimit))}");
            }

            if (_strength == PersonalizationStrength.Strong && _data.MatchedCatalogArtists.Count > 0) {
                sb.AppendLine($"- Matched catalog artists: {string.Join(", ", _data.MatchedCatalogArtists.Take(15))}");
            }

            if (_strength is PersonalizationStrength.Balanced or PersonalizationStrength.Strong && _data.CatalogGenres.Count > 0) {
                sb.AppendLine($"- Preferred catalog genres: {string.Join(", ", _data.CatalogGenres)}");
            }

            if (_data.ReadingPlaylists.Count > 0) {
                sb.AppendLine($"- Reading/focus playlists: {string.Join(", ", _data.ReadingPlaylists)}");
            }

            if (likedArtists.Count > 0) {
                sb.AppendLine($"- Enjoyed while listening: {string.Join(", ", likedArtists)}");
            }

            if (skippedArtists.Count > 0) {
                sb.AppendLine($"- Skipped early in session (avoid): {string.Join(", ", skippedArtists)}");
            }

            return sb.ToString().TrimEnd();
        }
    }

    private async Task<string> DistillTasteSummaryAsync(
        IReadOnlyList<string> topArtists,
        IReadOnlyList<string> providerGenres,
        IReadOnlyList<string> catalogGenres,
        IReadOnlyList<string> readingPlaylists,
        CancellationToken cancellationToken) {
        string fallback = BuildFallbackSummary(topArtists, providerGenres, catalogGenres, readingPlaylists);
        if (_textSummarizer is null) {
            return fallback;
        }

        var prompt = new StringBuilder();
        if (topArtists.Count > 0) {
            prompt.AppendLine($"Top artists: {string.Join(", ", topArtists.Take(20))}");
        }
        if (providerGenres.Count > 0) {
            prompt.AppendLine($"Genres: {string.Join(", ", providerGenres)}");
        }
        if (catalogGenres.Count > 0) {
            prompt.AppendLine($"Matched instrumental/catalog genres: {string.Join(", ", catalogGenres)}");
        }
        if (readingPlaylists.Count > 0) {
            prompt.AppendLine($"Reading/focus playlist titles: {string.Join(", ", readingPlaylists)}");
        }

        const string systemInstruction =
            "You distill a listener's music history into a concise 2-3 sentence 'Reading-Oriented Musical DNA' profile for a soundtrack curator. " +
            "Translate everyday listening tastes (even vocal pop/rock/rap) into the instrumental textures, acoustic vs. electronic leanings, emotional tones, and composers/subgenres that best resonate with their ear while reading or focusing. " +
            "Write plain prose (no bullets, no markdown headings, no preamble).";

        try {
            string? summary = await _textSummarizer.SummarizeAsync(systemInstruction, prompt.ToString(), cancellationToken);
            if (!string.IsNullOrWhiteSpace(summary)) {
                return summary.Trim();
            }
        }
        catch (OperationCanceledException) {
            throw;
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Failed to distill taste summary.");
        }

        return fallback;
    }

    private static string BuildFallbackSummary(
        IReadOnlyList<string> topArtists,
        IReadOnlyList<string> providerGenres,
        IReadOnlyList<string> catalogGenres,
        IReadOnlyList<string> readingPlaylists) {
        var parts = new List<string>();
        var genres = catalogGenres.Count > 0 ? catalogGenres : providerGenres;
        if (genres.Count > 0) {
            parts.Add($"Gravitates toward {string.Join(", ", genres.Take(5))} textures");
        }
        if (topArtists.Count > 0) {
            parts.Add($"with affinity for artists such as {string.Join(", ", topArtists.Take(4))}");
        }
        if (readingPlaylists.Count > 0) {
            parts.Add($"and maintains focus playlists like {string.Join(", ", readingPlaylists.Take(3))}");
        }

        return parts.Count > 0 ? string.Join(" ", parts) + "." : string.Empty;
    }

    private UserTasteProfileData LoadData() {
        try {
            if (!File.Exists(_storagePath)) {
                return CreateEmptyData();
            }

            string json = File.ReadAllText(_storagePath);
            UserTasteProfileData? loaded = JsonSerializer.Deserialize<UserTasteProfileData>(json, JsonOptions);
            if (loaded is null) {
                return CreateEmptyData();
            }

            loaded.TopArtists ??= [];
            loaded.ProviderGenres ??= [];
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
        catch (Exception ex) {
            _logger.LogWarning(ex, "Could not load taste profile from {Path}; starting fresh.", _storagePath);
            return CreateEmptyData();
        }
    }

    private void SaveDataLocked() {
        try {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(_data, JsonOptions);
            File.WriteAllText(_storagePath, json);
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Could not save taste profile to {Path}.", _storagePath);
        }
    }

    private static UserTasteProfileData CreateEmptyData() => new() {
        ArtistFeedbackScore = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    };

    private sealed class UserTasteProfileData {
        [JsonPropertyName("last_sync_utc")]
        public DateTimeOffset LastSyncUtc { get; set; }

        [JsonPropertyName("top_artists")]
        public List<string> TopArtists { get; set; } = [];

        [JsonPropertyName("provider_genres")]
        public List<string> ProviderGenres { get; set; } = [];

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
