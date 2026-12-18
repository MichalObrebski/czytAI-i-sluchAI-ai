using System.Text;

namespace CzytAI.Contracts.Music;

public sealed record MusicTrack(
    string ProviderId,
    string NativeId,
    string Name,
    string Artist,
    string? ExternalUrl = null) {
    public string QualifiedId => $"{ProviderId}:{NativeId}";

    public string Label => Artist.Length > 0 ? $"'{Name}' by {Artist}" : $"'{Name}'";

    public string PrimaryArtist => PrimaryArtistOf(Artist);

    public string CanonicalKey => BuildCanonicalKey(Name, PrimaryArtist);

    public static string PrimaryArtistOf(string artists) {
        if (string.IsNullOrWhiteSpace(artists)) {
            return string.Empty;
        }

        int comma = artists.IndexOf(',');
        return (comma >= 0 ? artists[..comma] : artists).Trim();
    }

    public static string BuildCanonicalKey(string name, string artist) =>
        $"{NormalizeKeySegment(name)}|{NormalizeKeySegment(PrimaryArtistOf(artist))}";

    public static string StripProviderPrefix(string idOrQualified) {
        if (string.IsNullOrWhiteSpace(idOrQualified)) {
            return string.Empty;
        }

        string trimmed = idOrQualified.Trim();
        const string spotifyTrackPrefix = "spotify:track:";
        if (trimmed.StartsWith(spotifyTrackPrefix, StringComparison.OrdinalIgnoreCase)) {
            return trimmed[spotifyTrackPrefix.Length..];
        }

        int colon = trimmed.IndexOf(':');
        return colon >= 0 ? trimmed[(colon + 1)..] : trimmed;
    }

    private static string NormalizeKeySegment(string? value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        bool lastWasSpace = true;
        foreach (char c in value) {
            if (char.IsLetterOrDigit(c)) {
                sb.Append(char.ToLowerInvariant(c));
                lastWasSpace = false;
            }
            else if (!lastWasSpace) {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }
}

public sealed record TrackRequest(
    string? Query = null,
    string? Title = null,
    string? Artist = null,
    string? NativeIdHint = null,
    string? ProviderHint = null);

public sealed record PlaybackResult(bool Started, string Message);

public interface IMusicProvider {
    string ProviderId { get; }
    string DisplayName { get; }
    string PromptAddendum { get; }
    Task InitializeAsync(CancellationToken cancellationToken = default);
}

public interface IMusicPlayer {
    Task<PlaybackResult> PlayAsync(MusicTrack track, CancellationToken cancellationToken);
    Task<PlaybackResult> PlayQueueAsync(IReadOnlyList<MusicTrack> tracks, CancellationToken cancellationToken);
    Task<PlaybackResult> QueueAsync(MusicTrack track, CancellationToken cancellationToken);
    Task ClearQueueAsync(CancellationToken cancellationToken);
}

public interface IMusicCatalog {
    string ProviderId { get; }
    Task<MusicTrack?> ResolveAsync(TrackRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<MusicTrack>> SearchTracksAsync(string query, int limit, CancellationToken cancellationToken);
    Task<string> SearchRawJsonAsync(string query, CancellationToken cancellationToken);
}

public sealed record PlaybackSnapshot(
    string? NativeId,
    string? QualifiedId,
    string? TrackName,
    string? Artist,
    int ProgressMs,
    int DurationMs,
    bool IsPlaying);

public interface IPlaybackStateReader {
    Task<PlaybackSnapshot?> GetCurrentPlaybackAsync(CancellationToken cancellationToken);
}

public sealed record ArtistProfile(string Id, string Name, IReadOnlyList<string> Genres);

public sealed record UserListeningSnapshot(
    IReadOnlyList<ArtistProfile> TopArtists,
    IReadOnlyList<MusicTrack> TopTracks,
    IReadOnlyList<MusicTrack> RecentTracks,
    IReadOnlyList<MusicTrack> SavedTracks,
    IReadOnlyList<string> PlaylistNames);

public interface IUserListeningHistorySource {
    Task<UserListeningSnapshot?> FetchListeningHistoryAsync(CancellationToken cancellationToken);
}

public interface IPlaylistSource {
    string? TryExtractPlaylistId(string? input);
    Task<IReadOnlyList<MusicTrack>> GetPlaylistTracksAsync(string playlistId, int limit, CancellationToken cancellationToken);
}
