using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Music;
using CzytAI.Core.Agents.Prompts;
using CzytAI.Core.Coordination;
using CzytAI.Core.Music;
using Xunit;

namespace CzytAI.Tests;

public sealed class PromptAndCoordinatorTests {
    [Fact]
    public void SystemPromptProvider_LoadsNeutralBasePromptAndAppendsEnvironmentAndMusicAddenda() {
        using var temp = new TempDirectoryScope();
        var history = new RecentTrackHistory(temp.FilePath("hist.db"));
        var queue = new SoundtrackQueue();
        var taste = new UserTasteProfileService(storagePath: temp.FilePath("taste.json"));

        // 1. Neutral base prompt (no environment, no music provider)
        var neutralProvider = new SystemPromptProvider(history, queue, taste);
        string basePrompt = neutralProvider.GetSystemPrompt();
        Assert.DoesNotContain("PDF", basePrompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Spotify", basePrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("start_soundtrack_queue", basePrompt);

        // 2. Disconnected environment
        var env = new StubEnvironment {
            IsConnected = false,
            PromptEmptyHint = "Open something in your reader."
        };
        var musicProvider = new StubMusicProvider("mock", "MockMusic", "Use MockMusic IDs.");
        var disconnectedPromptProvider = new SystemPromptProvider(history, queue, taste, null, env, musicProvider);
        string disconnectedPrompt = disconnectedPromptProvider.GetSystemPrompt();
        Assert.Contains("ACTIVE ENVIRONMENT (Disconnected): Open something in your reader.", disconnectedPrompt);
        Assert.Contains("MUSIC PROVIDER (MockMusic):", disconnectedPrompt);
        Assert.Contains("Use MockMusic IDs.", disconnectedPrompt);

        // 3. Connected environment without active context, then with active context
        env.IsConnected = true;
        env.DisplayName = "Custom Reader";
        env.PromptInstructions = "Read carefully.";
        env.HasActiveContext = false;
        string connectedEmptyPrompt = disconnectedPromptProvider.GetSystemPrompt();
        Assert.Contains("ACTIVE ENVIRONMENT (Custom Reader):", connectedEmptyPrompt);
        Assert.Contains("Read carefully.", connectedEmptyPrompt);
        Assert.Contains("Open something in your reader.", connectedEmptyPrompt);

        env.HasActiveContext = true;
        string connectedActivePrompt = disconnectedPromptProvider.GetSystemPrompt();
        Assert.Contains("Read carefully.", connectedActivePrompt);
        Assert.DoesNotContain("Open something in your reader.", connectedActivePrompt);
    }

    [Theory]
    [InlineData(1, "1 fitting track")]
    [InlineData(2, "2 complementary tracks")]
    [InlineData(3, "2 to 3 complementary tracks")]
    public void SoundtrackPromptBuilder_BuildsFreshStartAndIncrementalPrompts(int windowSize, string expectedGuidance) {
        var fresh = new EnvironmentUpdate(
            Kind: EnvironmentUpdateKind.FreshStart,
            FreshStartReason: "New PDF opened",
            CurrentLocationLabel: "p. 1",
            WindowLabel: "p. 1-3",
            NewSegmentLabel: "p. 1-3",
            WindowSize: windowSize,
            IsJump: false,
            HasReadableContent: true,
            ContentText: "Stormy night over the harbor.");

        string freshPrompt = SoundtrackPromptBuilder.BuildFreshStartPrompt(fresh);
        Assert.Contains("New PDF opened", freshPrompt);
        Assert.Contains("p. 1-3", freshPrompt);
        Assert.Contains(expectedGuidance, freshPrompt);
        Assert.Contains("start_soundtrack_queue", freshPrompt);
        Assert.Contains("Stormy night over the harbor.", freshPrompt);

        var incremental = new EnvironmentUpdate(
            Kind: EnvironmentUpdateKind.Incremental,
            FreshStartReason: string.Empty,
            CurrentLocationLabel: "p. 2",
            WindowLabel: "p. 2-4",
            NewSegmentLabel: "p. 4",
            WindowSize: 3,
            IsJump: false,
            HasReadableContent: true,
            ContentText: "Dawn broke quietly.");

        string incPrompt = SoundtrackPromptBuilder.BuildIncrementalPrompt(incremental);
        Assert.Contains("newly entered segment(s): p. 4", incPrompt);
        Assert.Contains("queue_track", incPrompt);
        Assert.Contains("Dawn broke quietly.", incPrompt);
    }

    [Fact]
    public async Task SoundtrackCoordinator_RetainsPreReadySignalAndCoalescesDebouncePreservingFreshStart() {
        var env = new StubEnvironment { IsConnected = true, HasActiveContext = true };
        var player = new RecordingMusicPlayer();
        var queue = new SoundtrackQueue();
        using var coordinator = new SoundtrackCoordinator(env, player, queue);

        var runReceived = new TaskCompletionSource<(string Status, string Prompt)>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.AttachCallbacks(
            (status, _, prompt, _) => {
                runReceived.TrySetResult((status, prompt));
                return Task.CompletedTask;
            },
            _ => { });

        env.NextUpdate = new EnvironmentUpdate(
            Kind: EnvironmentUpdateKind.FreshStart,
            FreshStartReason: "Jumped to a new section",
            CurrentLocationLabel: "p. 10",
            WindowLabel: "p. 10-12",
            NewSegmentLabel: "p. 10-12",
            WindowSize: 3,
            IsJump: true,
            HasReadableContent: true,
            ContentText: "Chapter 10 begins.");

        // Emit rapid signals BEFORE OnAgentReady:
        // First is StartsNewContext=true, IsExplicitJump=true; second is StartsNewContext=false, IsExplicitJump=false.
        // Coalescing must preserve StartsNewContext=true and IsExplicitJump=true!
        env.EmitChanged(new EnvironmentSignal("doc-1", "p. 10", StartsNewContext: true, IsExplicitJump: true, DebounceMs: 25, FreshStartReason: "Jumped to a new section"));
        env.EmitChanged(new EnvironmentSignal("doc-1", "p. 11", StartsNewContext: false, IsExplicitJump: false, DebounceMs: 25));

        Assert.Empty(env.PrepareRequests);
        Assert.False(runReceived.Task.IsCompleted);

        // Now mark agent ready -> pending coalesced signal dispatches!
        coordinator.OnAgentReady();

        (string status, string prompt) = await TestWaiter.WithTimeoutAsync(runReceived.Task);
        Assert.Contains("p. 10-12", status);
        Assert.Contains("Chapter 10 begins.", prompt);
        (bool forceFresh, string? reason) = Assert.Single(env.PrepareRequests);
        Assert.True(forceFresh);
        Assert.Equal("Jumped to a new section", reason);
    }

    [Fact]
    public async Task SoundtrackCoordinator_ContextReset_ClearsQueueAndCancelsActiveRun() {
        var env = new StubEnvironment { IsConnected = true, HasActiveContext = true };
        var player = new RecordingMusicPlayer();
        var queue = new SoundtrackQueue();
        queue.SetNowPlaying(new MusicTrack("mock", "t1", "Active Song", "Artist"), "p. 1");

        using var coordinator = new SoundtrackCoordinator(env, player, queue);
        var runStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        coordinator.AttachCallbacks(
            async (_, _, _, ct) => {
                runStarted.TrySetResult();
                try {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException) {
                    runCancelled.TrySetResult();
                    throw;
                }
            },
            _ => { });

        env.NextUpdate = new EnvironmentUpdate(
            EnvironmentUpdateKind.FreshStart,
            "New PDF opened",
            "p. 1",
            "p. 1",
            "p. 1",
            1,
            false,
            true,
            "Some text.");

        coordinator.OnAgentReady();
        env.EmitChanged(new EnvironmentSignal("doc-2", "p. 1", StartsNewContext: true, IsExplicitJump: false, DebounceMs: 0, FreshStartReason: "New PDF opened"));

        await TestWaiter.WithTimeoutAsync(runStarted.Task);

        // ContextReset should cancel the active run, clear queue, and flush music player.
        env.EmitReset();

        await TestWaiter.WithTimeoutAsync(runCancelled.Task);
        Assert.Empty(queue.GetItems());
        Assert.True(player.ClearQueueCount >= 1);
    }

    private sealed class StubEnvironment : ISoundtrackEnvironment {
        public bool IsConnected { get; set; }
        public string? EnvironmentId => IsConnected ? "stub" : null;
        public string? DisplayName { get; set; }
        public string? PromptInstructions { get; set; }
        public string? PromptEmptyHint { get; set; }
        public bool HasActiveContext { get; set; }
        public IReadOnlyList<AgentToolDescriptor> DeclaredTools => [];
        public IReadOnlyList<IAgentTool> RemoteTools => [];
        public EnvironmentUpdate? NextUpdate { get; set; }
        public List<(bool ForceFreshStart, string? ExplicitReason)> PrepareRequests { get; } = [];

        public event Action? StateChanged;
        public event Action<EnvironmentSignal>? ContextChanged;
        public event Action? ContextReset;

        public void EmitChanged(EnvironmentSignal signal) => ContextChanged?.Invoke(signal);
        public void EmitReset() => ContextReset?.Invoke();

        public Task<EnvironmentUpdate?> PrepareUpdateAsync(
            bool forceFreshStart,
            string? explicitReason = null,
            CancellationToken cancellationToken = default) {
            PrepareRequests.Add((forceFreshStart, explicitReason));
            return Task.FromResult(NextUpdate);
        }

        internal void RaiseStateChanged() => StateChanged?.Invoke();
    }

    private sealed class StubMusicProvider(string id, string displayName, string addendum) : IMusicProvider {
        public string ProviderId => id;
        public string DisplayName => displayName;
        public string PromptAddendum => addendum;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingMusicPlayer : IMusicPlayer {
        public int ClearQueueCount { get; private set; }
        public Task<PlaybackResult> PlayAsync(MusicTrack track, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaybackResult(true, "ok"));
        public Task<PlaybackResult> PlayQueueAsync(IReadOnlyList<MusicTrack> tracks, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaybackResult(true, "ok"));
        public Task<PlaybackResult> QueueAsync(MusicTrack track, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaybackResult(true, "ok"));
        public Task ClearQueueAsync(CancellationToken cancellationToken) {
            ClearQueueCount++;
            return Task.CompletedTask;
        }
    }
}
