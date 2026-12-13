using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

public enum AiMusicStyle
{
    Any,
    Country,
    RockFolk,
    RnbSoul,
    PopIndie,
    Metal,
    AmbientElectronic,
    PlaylistsOnly
}

public sealed record AiCatalogTrack(
    string TrackId,
    string TrackName,
    string Artists,
    AiMusicStyle Style,
    IReadOnlyList<string> Genres,
    string Mood,
    string Source,
    bool Instrumental);

/// <summary>
/// Manages a verified pool of AI-generated Spotify tracks built from a curated roster of
/// confirmed AI-generated Spotify artists and optional user-provided public AI Spotify playlists.
/// </summary>
public sealed class AiMusicCatalogService
{
    private const string CuratedSource = "curated_ai_artist";
    private const string PlaylistSource = "user_ai_playlist";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly char[] TokenSeparators =
        [' ', ',', ';', ':', '.', '!', '?', '/', '\\', '|', '(', ')', '[', ']', '"', '\'', '-', '&', '\r', '\n', '\t'];

    private readonly SpotifyWebApiClient _spotify;
    private readonly string _artistsRosterPath;
    private readonly string _cachePath;
    private readonly ILogger<AiMusicCatalogService> _logger;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly object _lock = new();

    private readonly List<AiArtistEntry> _artists;
    private readonly HashSet<string> _artistNames;
    private List<AiCatalogTrack> _pool = [];
    private Dictionary<string, AiCatalogTrack> _byTrackId = new(StringComparer.Ordinal);
    private DateTimeOffset _lastCuratedSyncUtc;
    private string _fetchedPlaylistsKey = string.Empty;
    private bool _hasLoadedOnce;

    private bool _isEnabled;
    private AiMusicStyle _selectedStyle;
    private string _customPlaylistsRaw;

    public AiMusicCatalogService(
        SpotifyWebApiClient spotify,
        string? artistsRosterPath = null,
        string? cachePath = null,
        ILogger<AiMusicCatalogService>? logger = null,
        bool initialEnabled = false,
        AiMusicStyle initialStyle = AiMusicStyle.Any,
        string? initialPlaylistsRaw = null)
    {
        _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));
        _artistsRosterPath = artistsRosterPath ?? Path.Combine(AppContext.BaseDirectory, "Data", "ai_artists.json");
        _cachePath = cachePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai",
            "ai_catalog_cache.json");
        _logger = logger ?? NullLogger<AiMusicCatalogService>.Instance;

        _isEnabled = initialEnabled;
        _selectedStyle = initialStyle;
        _customPlaylistsRaw = initialPlaylistsRaw?.Trim() ?? string.Empty;

        _artists = LoadArtistsRoster();
        _artistNames = _artists
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        LoadCacheFromDisk();
    }

    public event Action? StateChanged;

    public event Action? PoolUpdated;

    public bool IsEnabled
    {
        get { lock (_lock) return _isEnabled; }
        set
        {
            bool changed;
            lock (_lock)
            {
                changed = _isEnabled != value;
                _isEnabled = value;
            }

            if (changed)
            {
                StateChanged?.Invoke();
            }
        }
    }

    public AiMusicStyle SelectedStyle
    {
        get { lock (_lock) return _selectedStyle; }
        set
        {
            bool changed;
            lock (_lock)
            {
                changed = _selectedStyle != value;
                _selectedStyle = value;
            }

            if (changed)
            {
                StateChanged?.Invoke();
            }
        }
    }

    public string CustomPlaylistsRaw
    {
        get { lock (_lock) return _customPlaylistsRaw; }
        set
        {
            string normalized = value?.Trim() ?? string.Empty;
            bool changed;
            bool playlistsChanged = false;
            lock (_lock)
            {
                changed = !string.Equals(_customPlaylistsRaw, normalized, StringComparison.Ordinal);
                if (changed)
                {
                    _customPlaylistsRaw = normalized;
                    if (!string.Equals(_fetchedPlaylistsKey, ComputePlaylistsKey(normalized), StringComparison.Ordinal))
                    {
                        _pool.RemoveAll(t => string.Equals(t.Source, PlaylistSource, StringComparison.Ordinal));
                        RebuildIndexLocked();
                        _fetchedPlaylistsKey = string.Empty;
                        playlistsChanged = true;
                    }
                }
            }

            if (changed)
            {
                StateChanged?.Invoke();
            }

            if (playlistsChanged)
            {
                PoolUpdated?.Invoke();
            }
        }
    }

    public static AiMusicStyle ParseStyle(string? value, AiMusicStyle fallback = AiMusicStyle.Any)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && Enum.TryParse<AiMusicStyle>(value.Trim(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    public static string GetStyleDisplayName(AiMusicStyle style) => style switch
    {
        AiMusicStyle.Any => "Any AI Style",
        AiMusicStyle.Country => "Country",
        AiMusicStyle.RockFolk => "Rock & Folk",
        AiMusicStyle.RnbSoul => "R&B & Soul",
        AiMusicStyle.PopIndie => "Pop & Indie",
        AiMusicStyle.Metal => "Metal",
        AiMusicStyle.AmbientElectronic => "Ambient & Electronic",
        AiMusicStyle.PlaylistsOnly => "Custom Playlists Only",
        _ => "Any AI Style"
    };

    public string GetChipLabel() => SelectedStyle switch
    {
        AiMusicStyle.Any => "Overdrive",
        AiMusicStyle.Country => "Overdrive • Country",
        AiMusicStyle.RockFolk => "Overdrive • Rock & Folk",
        AiMusicStyle.RnbSoul => "Overdrive • R&B & Soul",
        AiMusicStyle.PopIndie => "Overdrive • Pop & Indie",
        AiMusicStyle.Metal => "Overdrive • Metal",
        AiMusicStyle.AmbientElectronic => "Overdrive • Ambient",
        AiMusicStyle.PlaylistsOnly => "Overdrive • Playlists",
        _ => "Overdrive"
    };

    public async Task<int> EnsurePoolLoadedAsync(CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            string rawPlaylists;
            DateTimeOffset lastSync;
            string fetchedKey;
            bool hasCurated;

            lock (_lock)
            {
                rawPlaylists = _customPlaylistsRaw;
                lastSync = _lastCuratedSyncUtc;
                fetchedKey = _fetchedPlaylistsKey;
                hasCurated = _pool.Any(t => string.Equals(t.Source, CuratedSource, StringComparison.Ordinal));
            }

            List<string> playlistIds = ParsePlaylistIds(rawPlaylists);
            string desiredKey = string.Join("|", playlistIds);

            bool needCurated = forceRefresh
                || !hasCurated
                || lastSync == default
                || lastSync <= DateTimeOffset.UtcNow - CacheTtl;
            bool needPlaylists = forceRefresh || !string.Equals(fetchedKey, desiredKey, StringComparison.Ordinal);

            if (!needCurated && !needPlaylists)
            {
                return GetPoolCount();
            }

            List<AiCatalogTrack> curatedTracks;
            if (needCurated)
            {
                curatedTracks = await FetchCuratedArtistTracksAsync(cancellationToken);
                if (curatedTracks.Count > 0)
                {
                    lastSync = DateTimeOffset.UtcNow;
                }
                else
                {
                    lock (_lock)
                    {
                        curatedTracks = _pool
                            .Where(t => string.Equals(t.Source, CuratedSource, StringComparison.Ordinal))
                            .ToList();
                    }
                }
            }
            else
            {
                lock (_lock)
                {
                    curatedTracks = _pool
                        .Where(t => string.Equals(t.Source, CuratedSource, StringComparison.Ordinal))
                        .ToList();
                }
            }

            List<AiCatalogTrack> playlistTracks;
            if (needPlaylists)
            {
                playlistTracks = await FetchPlaylistTracksAsync(playlistIds, cancellationToken);
            }
            else
            {
                lock (_lock)
                {
                    playlistTracks = _pool
                        .Where(t => string.Equals(t.Source, PlaylistSource, StringComparison.Ordinal))
                        .ToList();
                }
            }

            var merged = new List<AiCatalogTrack>(curatedTracks.Count + playlistTracks.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (AiCatalogTrack track in curatedTracks.Concat(playlistTracks))
            {
                string id = SpotifyTrack.NormalizeId(track.TrackId);
                if (id.Length > 0 && seenIds.Add(id))
                {
                    merged.Add(track with { TrackId = id });
                }
            }

            lock (_lock)
            {
                _pool = merged;
                RebuildIndexLocked();
                _lastCuratedSyncUtc = lastSync;
                _fetchedPlaylistsKey = desiredKey;
                _hasLoadedOnce = true;
                SaveCacheLocked();
            }

            _logger.LogInformation(
                "AI music pool ready: {Total} track(s) ({Curated} curated AI, {Playlists} from {PlaylistCount} custom playlist(s)).",
                merged.Count,
                curatedTracks.Count,
                playlistTracks.Count,
                playlistIds.Count);

            PoolUpdated?.Invoke();
            return merged.Count;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public IReadOnlyList<AiCatalogTrack> Search(
        string? moodOrStyle,
        string? keywords,
        IReadOnlySet<string>? excludedTrackIds = null,
        IReadOnlySet<string>? excludedArtists = null,
        bool instrumentalOnly = false,
        int limit = 10)
    {
        int clampedLimit = Math.Clamp(limit, 1, 20);
        AiMusicStyle style;
        List<AiCatalogTrack> snapshot;

        lock (_lock)
        {
            style = _selectedStyle;
            snapshot = [.. _pool];
        }

        List<AiCatalogTrack> candidates = style switch
        {
            AiMusicStyle.PlaylistsOnly => snapshot
                .Where(t => string.Equals(t.Source, PlaylistSource, StringComparison.Ordinal))
                .ToList(),
            AiMusicStyle.Any => snapshot,
            _ => SelectForSpecificStyle(snapshot, style)
        };

        if (candidates.Count == 0)
        {
            return [];
        }

        var filtered = excludedTrackIds is { Count: > 0 }
            ? candidates.Where(t => !excludedTrackIds.Contains(SpotifyTrack.NormalizeId(t.TrackId))).ToList()
            : candidates;

        if (filtered.Count == 0)
        {
            filtered = candidates;
        }

        var queryTokens = Tokenize($"{moodOrStyle} {keywords}");

        var scored = filtered
            .Select(track =>
            {
                double score = 0.0;

                if (queryTokens.Count > 0)
                {
                    string haystack = $"{track.TrackName} {track.Artists} {string.Join(' ', track.Genres)} {track.Mood}";
                    int hits = queryTokens.Count(tok => haystack.Contains(tok, StringComparison.OrdinalIgnoreCase));
                    score += hits * 2.5;
                }

                if (instrumentalOnly && track.Instrumental)
                {
                    score += 3.0;
                }

                if (excludedArtists is { Count: > 0 })
                {
                    string primary = SpotifyTrack.PrimaryArtistOf(track.Artists);
                    if (primary.Length > 0 && excludedArtists.Contains(primary))
                    {
                        score -= 4.0;
                    }
                }

                // Small random tie-breaker keeps selections varied across consecutive turns.
                score += Random.Shared.NextDouble() * 1.25;
                return (Track: track, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .Take(clampedLimit)
            .Select(x => x.Track)
            .ToList();

        return scored;
    }

    public bool TryGetTrackById(string trackId, out SpotifyTrack track)
    {
        string normalized = SpotifyTrack.NormalizeId(trackId);
        lock (_lock)
        {
            if (_byTrackId.TryGetValue(normalized, out var found))
            {
                track = new SpotifyTrack(found.TrackId, found.TrackName, found.Artists);
                return true;
            }
        }

        track = null!;
        return false;
    }

    public bool IsAllowedInAiMode(SpotifyTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        string normalized = SpotifyTrack.NormalizeId(track.Id);

        lock (_lock)
        {
            if (normalized.Length > 0 && _byTrackId.ContainsKey(normalized))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(track.Artist))
        {
            foreach (string part in track.Artist.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (_artistNames.Contains(part))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public string GetPoolStatusSummary()
    {
        lock (_lock)
        {
            int playlistCount = ParsePlaylistIds(_customPlaylistsRaw).Count;
            if (!_hasLoadedOnce && _pool.Count == 0)
            {
                return playlistCount > 0
                    ? $"AI pool loads on first score ({_artists.Count} artists • {playlistCount} playlist(s))"
                    : $"AI pool loads on first score ({_artists.Count} curated artists)";
            }

            int curatedTracks = _pool.Count(t => string.Equals(t.Source, CuratedSource, StringComparison.Ordinal));
            int distinctArtists = _pool
                .Where(t => string.Equals(t.Source, CuratedSource, StringComparison.Ordinal))
                .Select(t => SpotifyTrack.PrimaryArtistOf(t.Artists))
                .Where(a => a.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            string summary = $"AI pool: {_pool.Count} tracks • {distinctArtists} artists";
            if (playlistCount > 0)
            {
                int plTracks = _pool.Count - curatedTracks;
                summary += $" • {playlistCount} playlist(s) ({plTracks} tracks)";
            }

            return summary;
        }
    }

    public string? FormatPromptConstraint(bool instrumentalOnly)
    {
        AiMusicStyle style;
        bool enabled;
        lock (_lock)
        {
            enabled = _isEnabled;
            style = _selectedStyle;
        }

        if (!enabled)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"AI-MODE (STRICT — ACTIVE STYLE: {GetStyleDisplayName(style)}):");
        sb.AppendLine("- Play ONLY verified AI-generated tracks retrieved from `search_ai_catalog`.");
        sb.AppendLine("- NEVER call `search_local_catalog` or `search_spotify_track` while AI-mode is enabled; `search_ai_catalog` is your sole discovery tool.");
        sb.AppendLine("- Pick ONLY exact `track_id` values returned by `search_ai_catalog` when calling `start_soundtrack_queue`, `queue_spotify_song`, or `play_spotify_song`.");

        if (style == AiMusicStyle.PlaylistsOnly)
        {
            sb.AppendLine("- Style is set to Custom Playlists Only: stay strictly within the tracks returned from the user's configured Spotify AI playlists.");
        }
        else if (style != AiMusicStyle.Any)
        {
            sb.AppendLine($"- Honor the requested `{GetStyleDisplayName(style)}` AI music style even if the book's literal setting differs; pick the best mood/tempo fit within that style.");
        }

        if (instrumentalOnly)
        {
            sb.AppendLine("- Instrumental-only is also enabled: prefer instrumental AI tracks if `search_ai_catalog` returns any; if the active AI style (such as Country) only contains vocal AI tracks, pick the calmest/least intrusive cut from `search_ai_catalog` and briefly mention that in one clause rather than switching to non-AI music.");
        }

        sb.AppendLine("- AI-mode overrides `USER MUSIC TASTE PROFILE` human-artist suggestions (never suggest non-AI artists from Spotify history).");
        return sb.ToString().TrimEnd();
    }

    private int GetPoolCount()
    {
        lock (_lock) return _pool.Count;
    }

    private static List<AiCatalogTrack> SelectForSpecificStyle(List<AiCatalogTrack> snapshot, AiMusicStyle style)
    {
        var curatedForStyle = snapshot
            .Where(t => string.Equals(t.Source, CuratedSource, StringComparison.Ordinal) && t.Style == style)
            .ToList();

        if (curatedForStyle.Count > 0)
        {
            return curatedForStyle;
        }

        return snapshot
            .Where(t => string.Equals(t.Source, PlaylistSource, StringComparison.Ordinal))
            .ToList();
    }

    private async Task<List<AiCatalogTrack>> FetchCuratedArtistTracksAsync(CancellationToken cancellationToken)
    {
        var tasks = _artists.Select(artist => FetchArtistTracksAsync(artist, cancellationToken));
        var perArtist = await Task.WhenAll(tasks);
        return perArtist.SelectMany(x => x).ToList();
    }

    private async Task<List<AiCatalogTrack>> FetchArtistTracksAsync(AiArtistEntry artist, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<SpotifyTrack> raw = await _spotify.SearchTracksAsync($"artist:\"{artist.Name}\"", 10, cancellationToken);
            List<SpotifyTrack> matched = FilterStrictArtistMatches(raw, artist.Name);

            if (matched.Count == 0)
            {
                raw = await _spotify.SearchTracksAsync(artist.Name, 10, cancellationToken);
                matched = FilterStrictArtistMatches(raw, artist.Name);
            }

            if (matched.Count == 0)
            {
                _logger.LogDebug("AI catalog: no exact Spotify matches found for AI artist '{Artist}'.", artist.Name);
                return [];
            }

            return matched
                .Select(t => new AiCatalogTrack(
                    SpotifyTrack.NormalizeId(t.Id),
                    t.Name,
                    t.Artist,
                    artist.ParsedStyle,
                    artist.Genres,
                    artist.Mood,
                    CuratedSource,
                    artist.Instrumental))
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI catalog: failed searching Spotify for AI artist '{Artist}'.", artist.Name);
            return [];
        }
    }

    private async Task<List<AiCatalogTrack>> FetchPlaylistTracksAsync(List<string> playlistIds, CancellationToken cancellationToken)
    {
        if (playlistIds.Count == 0)
        {
            return [];
        }

        var result = new List<AiCatalogTrack>();
        foreach (string playlistId in playlistIds)
        {
            try
            {
                var tracks = await _spotify.GetPlaylistTracksAsync(playlistId, 50, cancellationToken);
                foreach (SpotifyTrack track in tracks)
                {
                    result.Add(new AiCatalogTrack(
                        SpotifyTrack.NormalizeId(track.Id),
                        track.Name,
                        track.Artist,
                        AiMusicStyle.PlaylistsOnly,
                        ["ai-playlist"],
                        "From user-configured AI Spotify playlist",
                        PlaylistSource,
                        Instrumental: false));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AI catalog: failed loading playlist '{PlaylistId}'.", playlistId);
            }
        }

        return result;
    }

    private static List<SpotifyTrack> FilterStrictArtistMatches(IReadOnlyList<SpotifyTrack> tracks, string targetArtistName)
    {
        return tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.Id)
                && t.Artist.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(a => string.Equals(a, targetArtistName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static List<string> ParsePlaylistIds(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string[] parts = raw.Split([',', ';', '\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (SpotifyWebApiClient.TryExtractPlaylistId(part) is { } id && seen.Add(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static string ComputePlaylistsKey(string raw) => string.Join("|", ParsePlaylistIds(raw));

    private static List<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return text
            .Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void RebuildIndexLocked()
    {
        _byTrackId = _pool
            .GroupBy(t => SpotifyTrack.NormalizeId(t.TrackId), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    private List<AiArtistEntry> LoadArtistsRoster()
    {
        try
        {
            if (File.Exists(_artistsRosterPath))
            {
                string json = File.ReadAllText(_artistsRosterPath);
                var parsed = JsonSerializer.Deserialize<List<AiArtistJsonDto>>(json, JsonOptions);
                if (parsed is { Count: > 0 })
                {
                    var entries = parsed
                        .Where(a => !string.IsNullOrWhiteSpace(a.Name))
                        .Select(a => new AiArtistEntry(
                            a.Name.Trim(),
                            ParseStyle(a.Style),
                            a.Genres ?? [],
                            a.Mood?.Trim() ?? string.Empty,
                            a.Instrumental))
                        .ToList();
                    if (entries.Count > 0)
                    {
                        return entries;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load AI artists roster from {Path}; using built-in fallback.", _artistsRosterPath);
        }

        return GetFallbackArtistsRoster();
    }

    private static List<AiArtistEntry> GetFallbackArtistsRoster() =>
    [
        new("Breaking Rust", AiMusicStyle.Country, ["outlaw country", "country", "southern rock"], "gritty baritone outlaw country storytelling", false),
        new("Aventhis", AiMusicStyle.Country, ["outlaw country", "country rock", "americana"], "driving country rock, Americana grit", false),
        new("Cain Walker", AiMusicStyle.Country, ["country", "modern country"], "rugged storytelling country ballad", false),
        new("Dust & Harmony", AiMusicStyle.Country, ["outlaw country", "southern rock"], "bar-room twang, smoky southern country rock", false),
        new("Broken Trails", AiMusicStyle.Country, ["country blues", "outlaw country"], "reflective acoustic roads, country blues", false),
        new("The Velvet Sundown", AiMusicStyle.RockFolk, ["psychedelic rock", "folk rock", "retro rock"], "1970s warm analog folk rock", false),
        new("Xania Monet", AiMusicStyle.RnbSoul, ["r&b", "soul", "90s r&b"], "lush 90s R&B and smooth soul ballads", false),
        new("Enlly Blue", AiMusicStyle.RnbSoul, ["alt-r&b", "r&b", "soul pop"], "moody late-night alt-R&B groove", false),
        new("Sienna Rose", AiMusicStyle.PopIndie, ["indie pop", "alt-pop", "dream pop"], "dreamy atmospheric indie pop", false),
        new("Bleeding Verse", AiMusicStyle.Metal, ["metalcore", "metal", "heavy rock"], "dark high-energy metalcore riffs", false),
        new("SerinX", AiMusicStyle.Metal, ["alternative metal", "metal"], "dramatic alternative metal", false),
        new("KIMO Sounds", AiMusicStyle.AmbientElectronic, ["ambient", "chill electronic", "instrumental"], "melodic atmospheric electronic ambient", true)
    ];

    private void LoadCacheFromDisk()
    {
        try
        {
            if (!File.Exists(_cachePath))
            {
                return;
            }

            string json = File.ReadAllText(_cachePath);
            var cache = JsonSerializer.Deserialize<AiCatalogCacheDto>(json, JsonOptions);
            if (cache is null)
            {
                return;
            }

            lock (_lock)
            {
                _lastCuratedSyncUtc = cache.LastCuratedSyncUtc;
                _fetchedPlaylistsKey = cache.PlaylistsKey ?? string.Empty;
                _pool = (cache.Tracks ?? [])
                    .Where(t => !string.IsNullOrWhiteSpace(t.TrackId) && !string.IsNullOrWhiteSpace(t.TrackName))
                    .Select(t => new AiCatalogTrack(
                        SpotifyTrack.NormalizeId(t.TrackId),
                        t.TrackName,
                        t.Artists ?? string.Empty,
                        ParseStyle(t.Style),
                        t.Genres ?? [],
                        t.Mood ?? string.Empty,
                        t.Source ?? CuratedSource,
                        t.Instrumental))
                    .ToList();
                RebuildIndexLocked();
                _hasLoadedOnce = _pool.Count > 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load AI catalog cache from {Path}; will refresh from Spotify.", _cachePath);
        }
    }

    private void SaveCacheLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var dto = new AiCatalogCacheDto
            {
                LastCuratedSyncUtc = _lastCuratedSyncUtc,
                PlaylistsKey = _fetchedPlaylistsKey,
                Tracks = _pool.Select(t => new AiCatalogTrackDto
                {
                    TrackId = t.TrackId,
                    TrackName = t.TrackName,
                    Artists = t.Artists,
                    Style = t.Style.ToString(),
                    Genres = [.. t.Genres],
                    Mood = t.Mood,
                    Source = t.Source,
                    Instrumental = t.Instrumental
                }).ToList()
            };

            File.WriteAllText(_cachePath, JsonSerializer.Serialize(dto, JsonOptions));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save AI catalog cache to {Path}.", _cachePath);
        }
    }

    private sealed record AiArtistEntry(
        string Name,
        AiMusicStyle ParsedStyle,
        List<string> Genres,
        string Mood,
        bool Instrumental);

    private sealed class AiArtistJsonDto
    {
        public string Name { get; set; } = string.Empty;
        public string Style { get; set; } = string.Empty;
        public List<string>? Genres { get; set; }
        public string? Mood { get; set; }
        public bool Instrumental { get; set; }
    }

    private sealed class AiCatalogCacheDto
    {
        [JsonPropertyName("last_curated_sync_utc")]
        public DateTimeOffset LastCuratedSyncUtc { get; set; }

        [JsonPropertyName("playlists_key")]
        public string? PlaylistsKey { get; set; }

        [JsonPropertyName("tracks")]
        public List<AiCatalogTrackDto>? Tracks { get; set; }
    }

    private sealed class AiCatalogTrackDto
    {
        [JsonPropertyName("track_id")]
        public string TrackId { get; set; } = string.Empty;

        [JsonPropertyName("track_name")]
        public string TrackName { get; set; } = string.Empty;

        [JsonPropertyName("artists")]
        public string? Artists { get; set; }

        [JsonPropertyName("style")]
        public string Style { get; set; } = string.Empty;

        [JsonPropertyName("genres")]
        public List<string>? Genres { get; set; }

        [JsonPropertyName("mood")]
        public string? Mood { get; set; }

        [JsonPropertyName("source")]
        public string? Source { get; set; }

        [JsonPropertyName("instrumental")]
        public bool Instrumental { get; set; }
    }
}
