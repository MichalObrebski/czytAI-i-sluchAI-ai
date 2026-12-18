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

/// <summary>Summary of user Spotify tracks/artists matched against the local audio-feature catalog.</summary>
public sealed record CatalogTasteMatch(
    IReadOnlyList<string> TopGenres,
    IReadOnlyList<string> MatchedArtists,
    float? PreferredAcousticness,
    int MatchedTrackCount);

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
    IReadOnlySet<string>? ExcludedArtists = null,
    IReadOnlySet<string>? PreferredGenres = null,
    IReadOnlySet<string>? PreferredArtists = null,
    IReadOnlySet<string>? DislikedArtists = null,
    float? PreferredAcousticness = null,
    double PersonalizationWeight = 0.0,
    bool InstrumentalOnly = false)
{
    /// <summary>Fewest tracks a search returns.</summary>
    public const int MinResultLimit = 1;

    /// <summary>Most tracks a search returns, whatever <see cref="Limit"/> asks for.</summary>
    public const int MaxResultLimit = 15;

    /// <summary>Highest effective <see cref="PersonalizationWeight"/>.</summary>
    public const double MaxPersonalizationWeight = 2.5;

    /// <summary>Personalization weight from which the user's taste may outweigh variety.</summary>
    public const double StrongPersonalizationWeight = 1.5;

    /// <summary><see cref="Limit"/> clamped to <see cref="MinResultLimit"/>–<see cref="MaxResultLimit"/>.</summary>
    public int EffectiveLimit => Math.Clamp(Limit, MinResultLimit, MaxResultLimit);

    /// <summary><see cref="PersonalizationWeight"/> clamped to 0–<see cref="MaxPersonalizationWeight"/>.</summary>
    public double EffectivePersonalizationWeight => Math.Clamp(PersonalizationWeight, 0.0, MaxPersonalizationWeight);

    /// <summary>True from <see cref="StrongPersonalizationWeight"/> up.</summary>
    public bool IsStrongPersonalization => EffectivePersonalizationWeight >= StrongPersonalizationWeight;
}
