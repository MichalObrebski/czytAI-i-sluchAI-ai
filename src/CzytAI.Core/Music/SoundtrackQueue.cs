using System.Text;

using CzytAI.Contracts.Music;

namespace CzytAI.Core.Music;

/// <summary>
/// Represents a track currently playing or queued in the active music provider for the current session.
/// </summary>
public sealed record QueuedTrackItem(
    MusicTrack Track,
    string SegmentLabel,
    string Reason,
    bool IsNowPlaying,
    DateTimeOffset AddedAtUtc) {
    public string DisplayTitle => Track.Name;
    public string Artist => Track.Artist;
    public string StatusBadge => IsNowPlaying ? "NOW" : "NEXT";
}

/// <summary>
/// Thread-safe mirror of the active session's soundtrack queue.
/// </summary>
public sealed class SoundtrackQueue {
    private readonly Lock _lock = new();
    private readonly List<QueuedTrackItem> _items = [];

    public event Action? Changed;

    public void SetNowPlaying(MusicTrack track, string? segmentLabel = null, string? reason = null) {
        ArgumentNullException.ThrowIfNull(track);

        lock (_lock) {
            _items.Clear();
            _items.Add(new QueuedTrackItem(
                track,
                Normalize(segmentLabel),
                Normalize(reason),
                IsNowPlaying: true,
                DateTimeOffset.UtcNow));
        }

        Changed?.Invoke();
    }

    public void SetQueue(IReadOnlyList<QueuedTrackItem> items) {
        ArgumentNullException.ThrowIfNull(items);

        lock (_lock) {
            _items.Clear();
            for (int i = 0; i < items.Count; i++) {
                QueuedTrackItem item = items[i];
                if (_items.Count > 0 && string.Equals(_items[^1].Track.QualifiedId, item.Track.QualifiedId, StringComparison.Ordinal)) {
                    continue;
                }

                _items.Add(item with {
                    SegmentLabel = Normalize(item.SegmentLabel),
                    Reason = Normalize(item.Reason),
                    IsNowPlaying = _items.Count == 0
                });
            }
        }

        Changed?.Invoke();
    }

    public void Enqueue(MusicTrack track, string? segmentLabel = null, string? reason = null) {
        ArgumentNullException.ThrowIfNull(track);

        bool changed = false;
        lock (_lock) {
            if (_items.Count > 0 && string.Equals(_items[^1].Track.QualifiedId, track.QualifiedId, StringComparison.Ordinal)) {
                return;
            }

            _items.Add(new QueuedTrackItem(
                track,
                Normalize(segmentLabel),
                Normalize(reason),
                IsNowPlaying: false,
                DateTimeOffset.UtcNow));
            changed = true;
        }

        if (changed) {
            Changed?.Invoke();
        }
    }

    public bool Clear() {
        bool hadItems;
        lock (_lock) {
            hadItems = _items.Count > 0;
            _items.Clear();
        }

        if (hadItems) {
            Changed?.Invoke();
        }

        return hadItems;
    }

    public IReadOnlyList<QueuedTrackItem> GetItems() {
        lock (_lock) {
            return [.. _items];
        }
    }

    public string? FormatPromptContext() {
        QueuedTrackItem[] snapshot;
        lock (_lock) {
            if (_items.Count == 0) {
                return null;
            }

            snapshot = [.. _items];
        }

        var sb = new StringBuilder();
        string trackWord = snapshot.Length == 1 ? "track" : "tracks";
        sb.AppendLine($"CURRENT READING QUEUE ({snapshot.Length} {trackWord} — already playing or queued for this session):");
        for (int i = 0; i < snapshot.Length; i++) {
            QueuedTrackItem item = snapshot[i];
            string status = item.IsNowPlaying ? "Now Playing" : "Queued";
            sb.Append($"{i + 1}. [{status}] {item.Track.Label}");
            if (item.SegmentLabel.Length > 0) {
                sb.Append($" ({item.SegmentLabel})");
            }
            if (item.Reason.Length > 0) {
                sb.Append($" — {item.Reason}");
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
}
