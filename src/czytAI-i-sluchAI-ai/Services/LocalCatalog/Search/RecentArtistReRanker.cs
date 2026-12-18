using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Services.LocalCatalog.Search;

/// <summary>
/// Soft-excludes artists played very recently (<see cref="LocalCatalogQuery.ExcludedArtists"/>):
/// drops their tracks only when enough tracks by other artists remain to fill the shortlist.
/// </summary>
public sealed class RecentArtistReRanker : ITrackReRanker
{
    public IReadOnlyList<ScoredTrack> ReRank(IReadOnlyList<ScoredTrack> ranked, LocalCatalogQuery query)
    {
        if (query.ExcludedArtists is not { Count: > 0 } excludedArtists)
        {
            return ranked;
        }

        var freshArtists = ranked
            .Where(x => !excludedArtists.Contains(SpotifyTrack.PrimaryArtistOf(x.Track.Artists)))
            .ToList();

        return freshArtists.Count >= query.EffectiveLimit ? freshArtists : ranked;
    }
}
