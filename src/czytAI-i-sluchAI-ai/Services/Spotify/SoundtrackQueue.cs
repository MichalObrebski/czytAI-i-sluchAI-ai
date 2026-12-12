using System.Text;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Represents a track currently playing or queued in Spotify for the active reading session.
/// </summary>
public sealed record QueuedTrackItem(
    SpotifyTrack Track,
    string PageRange,
    string Reason,
    bool IsNowPlaying,
    DateTimeOffset AddedAtUtc)
{
    public string DisplayTitle => Track.Name;
    public string Artist => Track.Artist;
    public string StatusBadge => IsNowPlaying ? "NOW" : "NEXT";
}

/// <summary>
/// Thread-safe mirror of the active reading session's Spotify soundtrack queue.
/// </summary>
public sealed class SoundtrackQueue
{
    private readonly object _lock = new();
    private readonly List<QueuedTrackItem> _items = [];

    public event Action? Changed;

    public void SetNowPlaying(SpotifyTrack track, string? pageRange = null, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(track);

        lock (_lock)
        {
            _items.Clear();
            _items.Add(new QueuedTrackItem(
                track,
                Normalize(pageRange),
                Normalize(reason),
                IsNowPlaying: true,
                DateTimeOffset.UtcNow));
        }

        Changed?.Invoke();
    }

    public void SetQueue(IReadOnlyList<QueuedTrackItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        lock (_lock)
        {
            _items.Clear();
            for (int i = 0; i < items.Count; i++)
            {
                QueuedTrackItem item = items[i];
                if (_items.Count > 0 && string.Equals(_items[^1].Track.Id, item.Track.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                _items.Add(item with
                {
                    PageRange = Normalize(item.PageRange),
                    Reason = Normalize(item.Reason),
                    IsNowPlaying = _items.Count == 0
                });
            }
        }

        Changed?.Invoke();
    }

    public void Enqueue(SpotifyTrack track, string? pageRange = null, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(track);

        bool changed = false;
        lock (_lock)
        {
            if (_items.Count > 0 && string.Equals(_items[^1].Track.Id, track.Id, StringComparison.Ordinal))
            {
                return;
            }

            _items.Add(new QueuedTrackItem(
                track,
                Normalize(pageRange),
                Normalize(reason),
                IsNowPlaying: false,
                DateTimeOffset.UtcNow));
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public bool Clear()
    {
        bool hadItems;
        lock (_lock)
        {
            hadItems = _items.Count > 0;
            _items.Clear();
        }

        if (hadItems)
        {
            Changed?.Invoke();
        }

        return hadItems;
    }

    public IReadOnlyList<QueuedTrackItem> GetItems()
    {
        lock (_lock)
        {
            return [.. _items];
        }
    }

    public string? FormatPromptContext()
    {
        QueuedTrackItem[] snapshot;
        lock (_lock)
        {
            if (_items.Count == 0)
            {
                return null;
            }

            snapshot = [.. _items];
        }

        var sb = new StringBuilder();
        string trackWord = snapshot.Length == 1 ? "track" : "tracks";
        sb.AppendLine($"CURRENT READING QUEUE ({snapshot.Length} {trackWord} — already playing or queued for this reading session):");
        for (int i = 0; i < snapshot.Length; i++)
        {
            QueuedTrackItem item = snapshot[i];
            string status = item.IsNowPlaying ? "Now Playing" : "Queued";
            sb.Append($"{i + 1}. [{status}] {item.Track.Label}");
            if (item.PageRange.Length > 0)
            {
                sb.Append($" ({item.PageRange})");
            }
            if (item.Reason.Length > 0)
            {
                sb.Append($" — {item.Reason}");
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
}
