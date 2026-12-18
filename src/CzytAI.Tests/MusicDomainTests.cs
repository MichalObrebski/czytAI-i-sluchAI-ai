using System.Text.Json;
using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Music;
using CzytAI.Core.Agents.Tools;
using CzytAI.Core.Music;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CzytAI.Tests;

public sealed class MusicDomainTests {
    [Fact]
    public void MusicTrack_ComputesQualifiedIdPrimaryArtistCanonicalKeyAndPrefixStripping() {
        var track = new MusicTrack("spotify", "3n3Ppam7vgaVa1iaRUc9Lp", "Mr. Brightside!", "The Killers, Brandon Flowers");

        Assert.Equal("spotify:3n3Ppam7vgaVa1iaRUc9Lp", track.QualifiedId);
        Assert.Equal("The Killers", track.PrimaryArtist);
        Assert.Equal("'Mr. Brightside!' by The Killers, Brandon Flowers", track.Label);
        Assert.Equal("mr brightside|the killers", track.CanonicalKey);

        Assert.Equal(track.CanonicalKey, MusicTrack.BuildCanonicalKey("  MR.   BRIGHTSIDE!! ", "The Killers, Someone Else"));
        Assert.Equal("abc123", MusicTrack.StripProviderPrefix("spotify:track:abc123"));
        Assert.Equal("abc123", MusicTrack.StripProviderPrefix("apple:abc123"));
        Assert.Equal("abc123", MusicTrack.StripProviderPrefix("  abc123  "));
    }

    [Fact]
    public void SoundtrackQueue_TracksSegmentLabelsDeduplicatesAndClears() {
        var queue = new SoundtrackQueue();
        int changeCount = 0;
        queue.Changed += () => changeCount++;

        var t1 = new MusicTrack("spotify", "id1", "Track One", "Artist A");
        var t2 = new MusicTrack("spotify", "id2", "Track Two", "Artist B");

        queue.SetQueue([
            new QueuedTrackItem(t1, " p. 1 ", " opening mood ", IsNowPlaying: false, DateTimeOffset.UtcNow),
            new QueuedTrackItem(t1, " p. 1 ", " duplicate consecutive ", IsNowPlaying: false, DateTimeOffset.UtcNow),
            new QueuedTrackItem(t2, "p. 2-3", "rising tension", IsNowPlaying: false, DateTimeOffset.UtcNow)
        ]);

        IReadOnlyList<QueuedTrackItem> items = queue.GetItems();
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsNowPlaying);
        Assert.Equal("NOW", items[0].StatusBadge);
        Assert.Equal("p. 1", items[0].SegmentLabel);
        Assert.False(items[1].IsNowPlaying);
        Assert.Equal("NEXT", items[1].StatusBadge);
        Assert.Equal("p. 2-3", items[1].SegmentLabel);

        string? context = queue.FormatPromptContext();
        Assert.NotNull(context);
        Assert.Contains("CURRENT READING QUEUE (2 tracks", context);
        Assert.Contains("(p. 1)", context);
        Assert.Contains("(p. 2-3)", context);

        // Enqueue same consecutive track is ignored
        queue.Enqueue(t2, "p. 4", "same");
        Assert.Equal(2, queue.GetItems().Count);

        var t3 = new MusicTrack("spotify", "id3", "Track Three", "Artist C");
        queue.Enqueue(t3, "p. 4", "finale");
        Assert.Equal(3, queue.GetItems().Count);

        Assert.True(queue.Clear());
        Assert.False(queue.Clear());
        Assert.Empty(queue.GetItems());
        Assert.Null(queue.FormatPromptContext());
        Assert.Equal(3, changeCount);
    }

    [Fact]
    public void RecentTrackHistory_PersistsAcrossInstancesAndRecoversFromIncompatibleSchema() {
        using var temp = new TempDirectoryScope();
        string dbPath = temp.FilePath("history.db");

        // Pre-seed a broken/legacy schema on played_tracks_v2 to verify schema collision resilience.
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString())) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE played_tracks_v2 (legacy_col TEXT); INSERT INTO played_tracks_v2 VALUES ('old');";
            cmd.ExecuteNonQuery();
        }

        var history = new RecentTrackHistory(dbPath, maxEntries: 5);
        Assert.Empty(history.GetExcludedTrackIds());

        var track = new MusicTrack("spotify", "trk1", "Nocturne Op. 9", "Frederic Chopin, Arthur Rubinstein");
        history.Record(track);

        // Reload from disk in a fresh instance.
        var reloaded = new RecentTrackHistory(dbPath, maxEntries: 5);
        HashSet<string> excludedIds = reloaded.GetExcludedTrackIds();
        HashSet<string> excludedKeys = reloaded.GetExcludedCanonicalKeys();
        HashSet<string> recentArtists = reloaded.GetRecentArtists();

        Assert.Contains("trk1", excludedIds);
        Assert.Contains("spotify:trk1", excludedIds);
        Assert.Contains(track.CanonicalKey, excludedKeys);
        Assert.Contains("Frederic Chopin", recentArtists);
        Assert.Contains("RECENTLY PLAYED", reloaded.FormatPromptContext());
    }

    [Fact]
    public async Task UserTasteProfileService_HandlesNullOptionalDepsAndBuildsProfileWithFakes() {
        using var temp = new TempDirectoryScope();
        string pathNull = temp.FilePath("taste_null.json");

        var nullService = new UserTasteProfileService(
            historySource: null,
            catalog: null,
            textSummarizer: null,
            storagePath: pathNull);

        Assert.False(await nullService.RefreshIfStaleAsync());
        Assert.Contains("unavailable", nullService.GetSyncStatusSummary(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(nullService.FormatPromptContext());

        string pathFake = temp.FilePath("taste_fake.json");
        var historySource = new FakeListeningHistorySource(new UserListeningSnapshot(
            TopArtists: [new ArtistProfile("a1", "Nils Frahm", ["neoclassical", "ambient"])],
            TopTracks: [new MusicTrack("spotify", "t1", "Says", "Nils Frahm")],
            RecentTracks: [],
            SavedTracks: [],
            PlaylistNames: ["Deep Reading Focus", "Gym Pump"]));
        var summarizer = new FakeTextSummarizer("Warm neoclassical piano and subtle ambient electronics.");

        var service = new UserTasteProfileService(
            historySource,
            catalog: null,
            summarizer,
            storagePath: pathFake,
            initialStrength: PersonalizationStrength.Strong);

        Assert.True(await service.RefreshIfStaleAsync());
        Assert.Contains("Nils Frahm", service.GetPreferredArtists());
        Assert.Contains("neoclassical", service.GetPreferredGenres());

        string? prompt = service.FormatPromptContext();
        Assert.NotNull(prompt);
        Assert.Contains("Strong", prompt);
        Assert.Contains("Warm neoclassical piano", prompt);
        Assert.Contains("Deep Reading Focus", prompt);

        var liked = new MusicTrack("spotify", "t2", "Hania", "Hania Rani");
        var skipped = new MusicTrack("spotify", "t3", "Loud Track", "Noisy Band");
        service.RecordPositiveListen(liked);
        service.RecordPositiveListen(liked);
        service.RecordEarlySkip(skipped);

        Assert.Contains("Hania Rani", service.GetPreferredArtists());
        Assert.Contains("Noisy Band", service.GetDislikedArtists());
        Assert.Contains("t3", service.GetDislikedTrackIds());

        // Reload persisted JSON into a new service instance
        var reloaded = new UserTasteProfileService(storagePath: pathFake);
        Assert.Contains("t3", reloaded.GetDislikedTrackIds());
        (int clearedSkips, int clearedArtists) = reloaded.ClearSessionFeedback();
        Assert.Equal(1, clearedSkips);
        Assert.Equal(2, clearedArtists);
    }

    [Fact]
    public async Task PlaybackFeedbackMonitor_IsSafeWithNullOrFakeReader() {
        using var temp = new TempDirectoryScope();
        var queue = new SoundtrackQueue();
        var taste = new UserTasteProfileService(storagePath: temp.FilePath("taste_fb.json"));

        using var nullMonitor = new PlaybackFeedbackMonitor(null, queue, taste);
        nullMonitor.Start();
        nullMonitor.ResetTracking();
        nullMonitor.Stop();

        var fakeReader = new FakePlaybackStateReader();
        using var activeMonitor = new PlaybackFeedbackMonitor(fakeReader, queue, taste);
        activeMonitor.Start();
        await Task.Yield();
        activeMonitor.Stop();
    }

    [Fact]
    public async Task AiMusicCatalogService_WorksWithFakeCatalogAndOptionalPlaylistSource() {
        using var temp = new TempDirectoryScope();
        string rosterPath = temp.FilePath("ai_artists.json");
        await File.WriteAllTextAsync(rosterPath, """
            [
              {
                "name": "KIMO Sounds",
                "style": "AmbientElectronic",
                "genres": ["ambient", "electronic"],
                "mood": "calm atmospheric ambient",
                "instrumental": true
              }
            ]
            """);

        var catalog = new FakeMusicCatalog([
            new MusicTrack("mock", "ai1", "Starlight Drift", "KIMO Sounds"),
            new MusicTrack("mock", "ai2", "Nebula Hum", "KIMO Sounds")
        ]);

        // 1. Null IPlaylistSource
        var serviceNoPlaylists = new AiMusicCatalogService(
            catalog,
            playlistSource: null,
            artistsRosterPath: rosterPath,
            cachePath: temp.FilePath("cache_no_pl.json"),
            initialEnabled: true,
            initialStyle: AiMusicStyle.AmbientElectronic);

        int count1 = await serviceNoPlaylists.EnsurePoolLoadedAsync();
        Assert.Equal(2, count1);
        var results = serviceNoPlaylists.Search("ambient", "drift", excludedTrackIds: new HashSet<string> { "ai2" });
        AiCatalogTrack single = Assert.Single(results);
        Assert.Equal("ai1", single.TrackId);
        Assert.True(serviceNoPlaylists.IsAllowedInAiMode(new MusicTrack("mock", "ai1", "Starlight Drift", "KIMO Sounds")));

        string? aiConstraint = serviceNoPlaylists.FormatPromptConstraint(instrumentalOnly: true);
        Assert.NotNull(aiConstraint);
        Assert.Contains("search_ai_catalog", aiConstraint);
        Assert.Contains("start_soundtrack_queue", aiConstraint);
        Assert.DoesNotContain("spotify", aiConstraint, StringComparison.OrdinalIgnoreCase);

        // 2. With fake IPlaylistSource
        var playlistSource = new FakePlaylistSource(
            "pl123",
            [new MusicTrack("mock", "pltrack1", "Custom AI Cut", "Playlist AI Artist")]);
        var serviceWithPlaylists = new AiMusicCatalogService(
            catalog,
            playlistSource,
            artistsRosterPath: rosterPath,
            cachePath: temp.FilePath("cache_with_pl.json"),
            initialEnabled: true,
            initialStyle: AiMusicStyle.PlaylistsOnly,
            initialPlaylistsRaw: "https://example.com/playlist/pl123");

        int count2 = await serviceWithPlaylists.EnsurePoolLoadedAsync();
        Assert.Equal(3, count2);
        var playlistOnlyResults = serviceWithPlaylists.Search("custom", null);
        Assert.Single(playlistOnlyResults);
        Assert.Equal("pltrack1", playlistOnlyResults[0].TrackId);
    }

    [Fact]
    public async Task UniversalMusicTools_StartQueuePlayQueueAndSearch_UseMusicPorts() {
        using var temp = new TempDirectoryScope();
        var track1 = new MusicTrack("mock", "m1", "Opening Light", "Composer One", "https://example.com/m1");
        var track2 = new MusicTrack("mock", "m2", "Night Walk", "Composer Two", "https://example.com/m2");
        var catalog = new FakeMusicCatalog([track1, track2]);
        var player = new FakeMusicPlayer();
        var history = new RecentTrackHistory(temp.FilePath("tools_history.db"));
        var queue = new SoundtrackQueue();

        var startTool = new StartSoundtrackQueueTool(catalog, player, history, queue);
        using var startArgs = JsonDocument.Parse("""
            {
              "tracks": [
                { "song_title": "Opening Light Composer One", "segment_label": "p. 1", "reason": "Sets gentle tone" },
                { "song_title": "Night Walk Composer Two", "segment_label": "p. 2-3", "reason": "Deepens mood" }
              ]
            }
            """);
        string startResult = await startTool.ExecuteAsync(startArgs.RootElement, CancellationToken.None);
        Assert.Equal("Playing queue of 2", startResult);
        Assert.Equal(2, queue.GetItems().Count);
        Assert.Equal("p. 1", queue.GetItems()[0].SegmentLabel);
        Assert.Equal("p. 2-3", queue.GetItems()[1].SegmentLabel);

        var queueTool = new QueueTrackTool(catalog, player, history, queue);
        using var queueArgs = JsonDocument.Parse("""
            { "song_title": "Opening Light Composer One", "segment_label": "p. 4", "reason": "Callbacks" }
            """);
        string queueResult = await queueTool.ExecuteAsync(queueArgs.RootElement, CancellationToken.None);
        Assert.Contains("Queued", queueResult);
        Assert.Equal(3, queue.GetItems().Count);

        var playTool = new PlayTrackTool(catalog, player, history, queue);
        using var playArgs = JsonDocument.Parse("""{ "song_title": "Night Walk Composer Two" }""");
        string playResult = await playTool.ExecuteAsync(playArgs.RootElement, CancellationToken.None);
        Assert.Contains("Playing", playResult);
        Assert.Single(queue.GetItems());

        var searchTool = new SearchMusicTool(catalog);
        using var searchArgs = JsonDocument.Parse("""{ "query": "Opening Light" }""");
        string searchResult = await searchTool.ExecuteAsync(searchArgs.RootElement, CancellationToken.None);
        Assert.Contains("Opening Light", searchResult);
    }

    private sealed class FakeListeningHistorySource(UserListeningSnapshot snapshot) : IUserListeningHistorySource {
        public Task<UserListeningSnapshot?> FetchListeningHistoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult<UserListeningSnapshot?>(snapshot);
    }

    private sealed class FakeTextSummarizer(string summary) : ITextSummarizer {
        public Task<string?> SummarizeAsync(string systemInstruction, string userText, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(summary);
    }

    private sealed class FakePlaybackStateReader : IPlaybackStateReader {
        public Task<PlaybackSnapshot?> GetCurrentPlaybackAsync(CancellationToken cancellationToken) =>
            Task.FromResult<PlaybackSnapshot?>(null);
    }

    private sealed class FakeMusicCatalog(IReadOnlyList<MusicTrack> tracks) : IMusicCatalog {
        public string ProviderId => "mock";

        public Task<MusicTrack?> ResolveAsync(TrackRequest request, CancellationToken cancellationToken) {
            if (!string.IsNullOrWhiteSpace(request.NativeIdHint)) {
                string stripped = MusicTrack.StripProviderPrefix(request.NativeIdHint);
                MusicTrack? byId = tracks.FirstOrDefault(t => string.Equals(t.NativeId, stripped, StringComparison.Ordinal));
                if (byId is not null) {
                    return Task.FromResult<MusicTrack?>(byId);
                }
            }

            string query = request.Query ?? $"{request.Title} {request.Artist}".Trim();
            MusicTrack? match = tracks.FirstOrDefault(t =>
                query.Contains(t.Name, StringComparison.OrdinalIgnoreCase)
                || t.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(match);
        }

        public Task<IReadOnlyList<MusicTrack>> SearchTracksAsync(string query, int limit, CancellationToken cancellationToken) {
            List<MusicTrack> matched = [.. tracks
                .Where(t => query.Contains(t.Artist, StringComparison.OrdinalIgnoreCase)
                    || query.Contains(t.Name, StringComparison.OrdinalIgnoreCase))
                .Take(limit)];
            return Task.FromResult<IReadOnlyList<MusicTrack>>(matched);
        }

        public Task<string> SearchRawJsonAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult(JsonSerializer.Serialize(tracks.Where(t =>
                t.Name.Contains(query, StringComparison.OrdinalIgnoreCase))));
    }

    private sealed class FakePlaylistSource(string expectedId, IReadOnlyList<MusicTrack> tracks) : IPlaylistSource {
        public string? TryExtractPlaylistId(string? input) =>
            input is not null && input.Contains(expectedId, StringComparison.Ordinal) ? expectedId : null;

        public Task<IReadOnlyList<MusicTrack>> GetPlaylistTracksAsync(string playlistId, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(playlistId == expectedId ? tracks : []);
    }

    private sealed class FakeMusicPlayer : IMusicPlayer {
        public Task<PlaybackResult> PlayAsync(MusicTrack track, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaybackResult(true, $"Playing {track.Label}"));

        public Task<PlaybackResult> PlayQueueAsync(IReadOnlyList<MusicTrack> tracks, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaybackResult(true, $"Playing queue of {tracks.Count}"));

        public Task<PlaybackResult> QueueAsync(MusicTrack track, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaybackResult(true, $"Queued {track.Label}"));

        public Task ClearQueueAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
