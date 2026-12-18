using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Services.LocalCatalog.Search;

/// <summary>
/// Builds a pool of the best candidates with at most one track per primary artist, then
/// samples the shortlist from it with weights that decay from the top, so consecutive pages
/// of the same book get fresh, equally fitting shortlists. The result is sorted best first.
/// </summary>
public sealed class DiverseWeightedSelector : ITrackSelector
{
    /// <summary>Pool size for normal personalization: this many tracks per requested track, but at least the minimum.</summary>
    private const int PoolSizePerResult = 6;
    private const int MinPoolSize = 48;

    /// <summary>Smaller pool for strong personalization, so picks stay close to the user's taste.</summary>
    private const int StrongPoolSizePerResult = 2;
    private const int StrongMinPoolSize = 16;

    /// <summary>
    /// Weight decay for normal personalization: the pool position at which a track's weight
    /// falls to 1/e is the requested count, but at least this.
    /// </summary>
    private const double MinDecay = 4;

    /// <summary>Faster decay for strong personalization: this share of the requested count, but at least the minimum.</summary>
    private const double StrongDecayPerResult = 0.5;
    private const double StrongMinDecay = 2.5;

    private readonly Random _random;

    /// <param name="random">Source of randomness; pass a seeded one for repeatable results.</param>
    public DiverseWeightedSelector(Random? random = null)
    {
        _random = random ?? Random.Shared;
    }

    public IReadOnlyList<LocalTrack> Select(IReadOnlyList<ScoredTrack> ranked, LocalCatalogQuery query)
    {
        int limit = query.EffectiveLimit;
        bool strong = query.IsStrongPersonalization;

        int poolSize = strong
            ? Math.Max(limit * StrongPoolSizePerResult, StrongMinPoolSize)
            : Math.Max(limit * PoolSizePerResult, MinPoolSize);
        var diversePool = new List<ScoredTrack>(poolSize);
        var seenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ranked)
        {
            string primaryArtist = SpotifyTrack.PrimaryArtistOf(item.Track.Artists);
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

        double decay = strong
            ? Math.Max(limit * StrongDecayPerResult, StrongMinDecay)
            : Math.Max(limit, MinDecay);
        return WeightedSampleWithoutReplacement(diversePool, limit, decay);
    }

    private List<LocalTrack> WeightedSampleWithoutReplacement(List<ScoredTrack> pool, int count, double decay)
    {
        var remaining = new List<(ScoredTrack Item, double Weight)>(pool.Count);
        for (int i = 0; i < pool.Count; i++)
        {
            remaining.Add((pool[i], Math.Exp(-i / decay)));
        }

        var picked = new List<ScoredTrack>(count);
        for (int n = 0; n < count && remaining.Count > 0; n++)
        {
            double totalWeight = 0;
            for (int i = 0; i < remaining.Count; i++)
            {
                totalWeight += remaining[i].Weight;
            }

            double roll = _random.NextDouble() * totalWeight;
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

            picked.Add(remaining[selectedIndex].Item);
            remaining.RemoveAt(selectedIndex);
        }

        return picked
            .OrderBy(x => x.Score)
            .Select(x => x.Track)
            .ToList();
    }
}
