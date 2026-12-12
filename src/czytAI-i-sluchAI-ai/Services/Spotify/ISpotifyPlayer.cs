namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <param name="Started">True if playback started (or the track was opened for the user).</param>
/// <param name="Message">Outcome in words, passed to the model so it can tell the user.</param>
public sealed record PlaybackResult(bool Started, string Message);

/// <summary>
/// Plays a Spotify track. Implementations differ in where and how the track plays, so the
/// playback method can be switched in one place (App) without touching the tools.
/// </summary>
public interface ISpotifyPlayer
{
    Task<PlaybackResult> PlayAsync(SpotifyTrack track, CancellationToken cancellationToken);

    Task<PlaybackResult> PlayQueueAsync(IReadOnlyList<SpotifyTrack> tracks, CancellationToken cancellationToken);

    Task<PlaybackResult> QueueAsync(SpotifyTrack track, CancellationToken cancellationToken);

    Task ClearQueueAsync(CancellationToken cancellationToken);
}
