using CzytAI.Contracts.Music;
using CzytAI.Core.LocalCatalog;
using CzytAI.Core.Music;

namespace CzytAI.Core.Agents.Tools;

internal static class TrackResolutionHelper {
    public static async Task<MusicTrack?> ResolveTrackAsync(
        IMusicCatalog musicCatalog,
        LocalTrackCatalog? localCatalog,
        string? trackId,
        string? title,
        CancellationToken cancellationToken,
        AiMusicCatalogService? aiCatalog = null) {
        if (trackId is null) {
            return string.IsNullOrWhiteSpace(title)
                ? null
                : await musicCatalog.ResolveAsync(new TrackRequest(Query: title), cancellationToken);
        }

        string id = MusicTrack.StripProviderPrefix(trackId);
        if (localCatalog is not null && localCatalog.TryGetById(id, out LocalTrack known)) {
            var localTrack = new MusicTrack(musicCatalog.ProviderId, id, known.TrackName, known.Artists);
            if (!string.Equals(musicCatalog.ProviderId, "spotify", StringComparison.OrdinalIgnoreCase)) {
                MusicTrack? crossResolved = await musicCatalog.ResolveAsync(
                    new TrackRequest(
                        Query: $"{known.TrackName} {known.Artists}".Trim(),
                        Title: known.TrackName,
                        Artist: known.Artists,
                        NativeIdHint: trackId,
                        ProviderHint: musicCatalog.ProviderId),
                    cancellationToken);
                if (crossResolved is not null) {
                    return crossResolved;
                }
            }

            return localTrack;
        }

        if (aiCatalog is not null && aiCatalog.TryGetTrackById(id, out MusicTrack aiTrack)) {
            return aiTrack;
        }

        MusicTrack? resolved = await musicCatalog.ResolveAsync(
            new TrackRequest(
                Query: title,
                Title: title,
                NativeIdHint: trackId,
                ProviderHint: musicCatalog.ProviderId),
            cancellationToken);

        return resolved ?? new MusicTrack(musicCatalog.ProviderId, id, title ?? id, Artist: string.Empty);
    }
}
