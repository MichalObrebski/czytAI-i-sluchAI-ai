using CzytAI.Contracts.Music;

namespace CzytAI.Core.LocalCatalog.Search;

/// <summary>
/// Refines scores with taste signals the retriever does not cover: tracks spanning several
/// favorite genres, closeness to the preferred acousticness, and disliked artists.
/// Does nothing when personalization is off.
/// </summary>
public sealed class TasteReRanker : ITrackReRanker {
    private const double MultiGenreBonusPerWeight = 0.04;
    private const int MinMatchingGenresForBonus = 2;
    private const double AcousticnessBonusPerWeight = 0.04;
    private const double DislikedArtistPenalty = 0.20;
    private const double DislikedArtistPenaltyPerWeight = 0.08;

    public IReadOnlyList<ScoredTrack> ReRank(IReadOnlyList<ScoredTrack> ranked, LocalCatalogQuery query) {
        double tasteWeight = query.EffectivePersonalizationWeight;
        if (tasteWeight <= 0.0 || ranked.Count == 0) {
            return ranked;
        }

        bool rewardsAcousticness = query.PreferredAcousticness.HasValue && !query.Acousticness.HasValue;
        bool hasRefinements = query.PreferredGenres is { Count: > 0 }
            || query.DislikedArtists is { Count: > 0 }
            || rewardsAcousticness;

        if (!hasRefinements) {
            return ranked;
        }

        var adjusted = new List<ScoredTrack>(ranked.Count);
        foreach (var (track, score) in ranked) {
            double delta = 0.0;
            string primaryArtist = MusicTrack.PrimaryArtistOf(track.Artists);

            if (query.PreferredGenres is { Count: > 0 } && track.Genres.Count >= MinMatchingGenresForBonus) {
                int matchingGenres = track.Genres.Count(query.PreferredGenres.Contains);
                if (matchingGenres >= MinMatchingGenresForBonus) {
                    delta -= MultiGenreBonusPerWeight * tasteWeight;
                }
            }

            if (rewardsAcousticness) {
                double distance = Math.Min(1.0, Math.Abs(track.Acousticness - query.PreferredAcousticness!.Value));
                delta -= AcousticnessBonusPerWeight * tasteWeight * (1.0 - distance);
            }

            if (query.DislikedArtists is { Count: > 0 }
                && primaryArtist.Length > 0
                && query.DislikedArtists.Contains(primaryArtist)) {
                delta += DislikedArtistPenalty + DislikedArtistPenaltyPerWeight * tasteWeight;
            }

            adjusted.Add(new ScoredTrack(track, score + delta));
        }

        return [.. adjusted
            .OrderBy(x => x.Score)
            .ThenByDescending(x => x.Track.Popularity)];
    }
}
