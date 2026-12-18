namespace czytAI_i_sluchAI_ai.Services.LocalCatalog.Search;

/// <summary>A candidate track with its score; lower is better.</summary>
public readonly record struct ScoredTrack(LocalTrack Track, double Score);

/// <summary>
/// First stage of a catalog search: finds candidate tracks for the query and scores them,
/// best first. Swap it to search another way (another database, embeddings, an API).
/// </summary>
public interface ITrackCandidateRetriever
{
    IReadOnlyList<ScoredTrack> Retrieve(LocalCatalogQuery query);
}

/// <summary>
/// Middle stage of a catalog search: adjusts, reorders or filters the candidates. Several run
/// in a row, each on the output of the previous one; each must keep the list best first.
/// </summary>
public interface ITrackReRanker
{
    IReadOnlyList<ScoredTrack> ReRank(IReadOnlyList<ScoredTrack> ranked, LocalCatalogQuery query);
}

/// <summary>
/// Last stage of a catalog search: picks the final shortlist, at most
/// <see cref="LocalCatalogQuery.EffectiveLimit"/> tracks, from the ranked candidates.
/// </summary>
public interface ITrackSelector
{
    IReadOnlyList<LocalTrack> Select(IReadOnlyList<ScoredTrack> ranked, LocalCatalogQuery query);
}
