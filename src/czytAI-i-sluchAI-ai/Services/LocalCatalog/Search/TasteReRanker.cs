using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Services.LocalCatalog.Search;

/// <summary>
/// Refines scores with taste signals the retriever does not cover: tracks spanning several
/// favorite genres, closeness to the preferred acousticness, and disliked artists.
/// Does nothing when personalization is off.
/// </summary>
public sealed class TasteReRanker : ITrackReRanker
{
    /// <summary>Score bonus per unit of personalization weight for a track in several favorite genres.</summary>
    private const double MultiGenreBonusPerWeight = 0.04;

    /// <summary>Favorite genres a track needs for the multi-genre bonus.</summary>
    private const int MinMatchingGenresForBonus = 2;

    /// <summary>Score bonus per unit of personalization weight for a track at exactly the preferred acousticness.</summary>
    private const double AcousticnessBonusPerWeight = 0.04;

    /// <summary>Score penalty for a disliked artist: a fixed part plus a part per unit of personalization weight.</summary>
    private const double DislikedArtistPenalty = 0.20;
    private const double DislikedArtistPenaltyPerWeight = 0.08;

    public IReadOnlyList<ScoredTrack> ReRank(IReadOnlyList<ScoredTrack> ranked, LocalCatalogQuery query)
    {
        double tasteWeight = query.EffectivePersonalizationWeight;
        if (tasteWeight <= 0.0 || ranked.Count == 0)
        {
            return ranked;
        }

        bool rewardsAcousticness = query.PreferredAcousticness.HasValue && !query.Acousticness.HasValue;
        bool hasRefinements = query.PreferredGenres is { Count: > 0 }
            || query.DislikedArtists is { Count: > 0 }
            || rewardsAcousticness;

        if (!hasRefinements)
        {
            return ranked;
        }

        var adjusted = new List<ScoredTrack>(ranked.Count);
        foreach (var (track, score) in ranked)
        {
            double delta = 0.0;
            string primaryArtist = SpotifyTrack.PrimaryArtistOf(track.Artists);

            // Multi-genre synergy bonus (single artist & single genre bonuses are already applied by the retriever).
            if (query.PreferredGenres is { Count: > 0 } && track.Genres.Count >= MinMatchingGenresForBonus)
            {
                int matchingGenres = track.Genres.Count(query.PreferredGenres.Contains);
                if (matchingGenres >= MinMatchingGenresForBonus)
                {
                    delta -= MultiGenreBonusPerWeight * tasteWeight;
                }
            }

            if (rewardsAcousticness)
            {
                double distance = Math.Min(1.0, Math.Abs(track.Acousticness - query.PreferredAcousticness!.Value));
                delta -= AcousticnessBonusPerWeight * tasteWeight * (1.0 - distance);
            }

            if (query.DislikedArtists is { Count: > 0 }
                && primaryArtist.Length > 0
                && query.DislikedArtists.Contains(primaryArtist))
            {
                delta += DislikedArtistPenalty + DislikedArtistPenaltyPerWeight * tasteWeight;
            }

            adjusted.Add(new ScoredTrack(track, score + delta));
        }

        return adjusted
            .OrderBy(x => x.Score)
            .ThenByDescending(x => x.Track.Popularity)
            .ToList();
    }
}
