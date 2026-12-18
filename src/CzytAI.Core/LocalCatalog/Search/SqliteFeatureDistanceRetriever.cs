using System.Globalization;

using CzytAI.Contracts.Music;
using Microsoft.Data.Sqlite;

namespace CzytAI.Core.LocalCatalog.Search;

/// <summary>
/// Default retriever: SQLite filters the tracks (using the indexes), scores them by the
/// distance between their audio features and the requested ones, and returns only the best,
/// so tens of thousands of rows never have to be read into .NET.
/// </summary>
public sealed class SqliteFeatureDistanceRetriever : ITrackCandidateRetriever {
    private const double TempoScaleBpm = 100;

    private static readonly AudioFeature[] AudioFeatures =
    [
        new("energy", 1.3, 1, q => ClampUnit(q.Energy)),
        new("valence", 1.3, 1, q => ClampUnit(q.Valence)),
        new("instrumentalness", 1.5, 1, q => ClampUnit(q.Instrumentalness)),
        new("acousticness", 1.0, 1, q => ClampUnit(q.Acousticness)),
        new("danceability", 0.7, 1, q => ClampUnit(q.Danceability)),
        new("tempo", 0.6, TempoScaleBpm, q => q.Tempo),
    ];

    private static readonly char[] KeywordSeparators = [' ', ',', ';', '-', '/'];
    private const int MinKeywordLength = 2;
    private const double MaxFeatureTermCost = 1.0;
    private const double GenreBonus = 0.20;
    private const double KeywordBonus = 0.25;
    private const double PopularityBonus = 0.08;
    private const double PreferredArtistBonusPerWeight = 0.22;
    private const double PreferredGenreBonusPerWeight = 0.09;
    private const double PreferredArtistAdmissionWeight = 0.8;
    private const int MaxPreferredArtists = 60;
    private const int MaxPreferredGenres = 20;
    private const float InstrumentalOnlyDefaultTarget = 0.90f;
    private const float InstrumentalOnlyMinTarget = 0.88f;
    private const double StrictMinInstrumentalness = 0.72;
    private const double StrictMaxSpeechiness = 0.15;
    private const double FallbackMinInstrumentalness = 0.50;
    private const int MaxPopularity = 100;
    private const int RankedCandidateCount = 500;
    private const double PopularityIndexMaxShare = 0.25;

    private readonly LocalCatalogDatabase _database;

    public SqliteFeatureDistanceRetriever(LocalCatalogDatabase database) {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public IReadOnlyList<ScoredTrack> Retrieve(LocalCatalogQuery query) {
        int limit = query.EffectiveLimit;
        int minPopularity = Math.Clamp(query.MinPopularity, 0, MaxPopularity);

        var requestedGenres = (query.Genres ?? [])
            .Select(g => g.Trim())
            .Where(g => g.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var keywordTokens = string.IsNullOrWhiteSpace(query.Keywords)
            ? []
            : query.Keywords
                .Split(KeywordSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length >= MinKeywordLength)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        if (query.InstrumentalOnly) {
            query = query with {
                Instrumentalness = Math.Max(query.Instrumentalness ?? InstrumentalOnlyDefaultTarget, InstrumentalOnlyMinTarget)
            };
        }

        bool hasAudioTargets = AudioFeatures.Any(f => f.Target(query).HasValue);
        double tasteWeight = query.EffectivePersonalizationWeight;

        using var connection = _database.OpenConnection();
        var filter = new TrackSqlFilter();

        string? genreMatch = requestedGenres.Count == 0 ? null : GenreMatch(filter, requestedGenres);
        var keywordMatches = keywordTokens.Select(token => KeywordMatch(filter.Bind(token.ToLowerInvariant()))).ToList();

        string? preferredArtistMatch = null;
        string? preferredGenreMatch = null;
        if (tasteWeight > 0) {
            if (query.PreferredArtists is { Count: > 0 }) {
                var lowerPreferredArtists = query.PreferredArtists
                    .Select(a => a.Trim().ToLowerInvariant())
                    .Where(a => a.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .Take(MaxPreferredArtists)
                    .ToList();
                if (lowerPreferredArtists.Count > 0) {
                    preferredArtistMatch = $"""
                        t.id IN (SELECT ta.track_id
                                   FROM track_artists ta JOIN artists a ON a.id = ta.artist_id
                                  WHERE lower(a.name) IN ({filter.BindAll(lowerPreferredArtists)}))
                        """;
                }
            }

            if (query.PreferredGenres is { Count: > 0 }) {
                var validPreferredGenres = query.PreferredGenres
                    .Where(g => _database.AvailableGenres.Contains(g))
                    .Take(MaxPreferredGenres)
                    .ToList();
                if (validPreferredGenres.Count > 0) {
                    preferredGenreMatch = GenreMatch(filter, validPreferredGenres);
                }
            }
        }

        if (query.ExcludeExplicit) {
            filter.Add("t.explicit = 0");
        }

        if (query.ExcludedTrackIds is { Count: > 0 }) {
            var normalizedExcluded = query.ExcludedTrackIds
                .Select(MusicTrack.StripProviderPrefix)
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (normalizedExcluded.Count > 0) {
                filter.Add($"t.track_id NOT IN ({filter.BindAll(normalizedExcluded)})");
            }
        }

        if (query.InstrumentalOnly
            && !filter.AddIfAtLeast(
                connection,
                $"t.instrumentalness >= {Sql(StrictMinInstrumentalness)} AND t.speechiness <= {Sql(StrictMaxSpeechiness)}",
                limit)) {
            filter.AddIfAtLeast(connection, $"t.instrumentalness >= {Sql(FallbackMinInstrumentalness)}", 1);
        }

        if (genreMatch is not null) {
            var filterBranches = new List<string> { $"({genreMatch})" };
            if (tasteWeight >= PreferredArtistAdmissionWeight && preferredArtistMatch is not null) {
                filterBranches.Add($"({preferredArtistMatch})");
            }

            if (query.IsStrongPersonalization && preferredGenreMatch is not null) {
                filterBranches.Add($"({preferredGenreMatch})");
            }

            filter.AddIfAtLeast(connection, string.Join(" OR ", filterBranches), limit);
        }

        if (!hasAudioTargets && keywordMatches.Count > 0) {
            filter.AddIfAtLeast(connection, string.Join(" OR ", keywordMatches), 1);
        }

        if (minPopularity > 0) {
            filter.AddIfAtLeast(connection, $"{PopularityColumn(connection, minPopularity)} >= {filter.Bind(minPopularity)}", limit);
        }

        return ReadBestScored(
            connection,
            filter,
            ScoreExpression(query, filter, genreMatch, keywordMatches, tasteWeight, preferredArtistMatch, preferredGenreMatch));
    }

    private static string GenreMatch(TrackSqlFilter filter, IEnumerable<string> genres) => $"""
        t.id IN (SELECT tg.track_id
                   FROM track_genres tg JOIN genres g ON g.id = tg.genre_id
                  WHERE g.name IN ({filter.BindAll(genres)}))
        """;

    private static string ScoreExpression(
        LocalCatalogQuery query,
        TrackSqlFilter filter,
        string? genreMatch,
        IReadOnlyList<string> keywordMatches,
        double tasteWeight,
        string? preferredArtistMatch,
        string? preferredGenreMatch) {
        var distanceTerms = new List<string>();
        double weightTotal = 0;

        foreach (var feature in AudioFeatures) {
            if (feature.Target(query) is not { } target) {
                continue;
            }

            string difference = $"(t.{feature.Column} - {filter.Bind((double)target)}) / {Sql(feature.Scale)}";
            distanceTerms.Add($"{Sql(feature.Weight)} * min({Sql(MaxFeatureTermCost)}, {difference} * {difference})");
            weightTotal += feature.Weight;
        }

        var parts = new List<string>
        {
            distanceTerms.Count > 0
                ? $"sqrt(({string.Join(" + ", distanceTerms)}) / {Sql(weightTotal)})"
                : "0.0",
        };

        if (genreMatch is not null) {
            parts.Add($"- {Sql(GenreBonus)} * ({genreMatch})");
        }

        if (keywordMatches.Count > 0) {
            parts.Add($"- {Sql(KeywordBonus)} * ({string.Join(" + ", keywordMatches.Select(m => $"({m})"))})");
        }

        if (tasteWeight > 0) {
            if (preferredArtistMatch is not null) {
                parts.Add($"- {Sql(PreferredArtistBonusPerWeight * tasteWeight)} * ({preferredArtistMatch})");
            }

            if (preferredGenreMatch is not null) {
                parts.Add($"- {Sql(PreferredGenreBonusPerWeight * tasteWeight)} * ({preferredGenreMatch})");
            }
        }

        parts.Add($"- {Sql(PopularityBonus)} * t.popularity / {Sql(MaxPopularity)}");
        return string.Join("\n", parts);
    }

    private string PopularityColumn(SqliteConnection connection, int minPopularity) {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM tracks WHERE popularity >= $min";
        command.Parameters.AddWithValue("$min", minPopularity);
        int matching = Convert.ToInt32(command.ExecuteScalar());
        return matching <= _database.TrackCount * PopularityIndexMaxShare ? "t.popularity" : "+t.popularity";
    }

    private static string KeywordMatch(string lowerCaseTokenParameter) =>
        $"instr(t.search_text, {lowerCaseTokenParameter}) > 0";

    private static List<ScoredTrack> ReadBestScored(
        SqliteConnection connection,
        TrackSqlFilter filter,
        string scoreExpression) {
        string sql = $"""
            SELECT {LocalCatalogDatabase.TrackColumnsSql}, best.score
              FROM (SELECT t.id, {scoreExpression} AS score, t.popularity
                      FROM tracks t
                      {filter.Where}
                     ORDER BY score, t.popularity DESC
                     LIMIT {RankedCandidateCount}) best
              JOIN tracks t ON t.id = best.id
             ORDER BY best.score, best.popularity DESC
            """;

        using var command = filter.CreateCommand(connection, sql);
        using var reader = command.ExecuteReader();

        var ranked = new List<ScoredTrack>();
        while (reader.Read()) {
            ranked.Add(new ScoredTrack(
                LocalCatalogDatabase.ReadTrack(reader),
                reader.GetDouble(LocalCatalogDatabase.TrackColumnCount)));
        }

        return ranked;
    }

    private static float? ClampUnit(float? value) => value is { } v ? Math.Clamp(v, 0f, 1f) : null;

    private static string Sql(double value) => value.ToString("0.0###", CultureInfo.InvariantCulture);

    private sealed record AudioFeature(string Column, double Weight, double Scale, Func<LocalCatalogQuery, float?> Target);
}
