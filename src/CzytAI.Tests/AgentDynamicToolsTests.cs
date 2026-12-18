using System.Text.Json;
using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Core.Agents;
using Xunit;

namespace CzytAI.Tests;

public sealed class AgentDynamicToolsTests {
    [Fact]
    public async Task SendAsync_ResolvesRemoteToolsDynamicallyWithoutRecreatingAgent() {
        var chatClient = new FakeChatModelClient();
        var staticTool = new FakeAgentTool("play_track", "static-ok");
        var env = new FakeSoundtrackEnvironment();
        var promptProvider = new StubSystemPromptProvider("System prompt");

        var agent = new CloudAgent(chatClient, [staticTool], env, promptProvider);

        // 1. Before environment connects: only static tool is passed.
        chatClient.EnqueueText("before-connect");
        string reply1 = await agent.SendAsync("hello");
        Assert.Equal("before-connect", reply1);
        Assert.Single(chatClient.RecordedToolSnapshots);
        Assert.Equal(["play_track"], chatClient.RecordedToolSnapshots[0]);

        // 2. Environment connects and exposes remote tool -> very next SendAsync on SAME Agent sees it.
        var remoteTool = new FakeAgentTool("read_pdf_pages", "page text");
        env.SetConnected(true, [remoteTool]);

        chatClient.EnqueueText("after-connect");
        string reply2 = await agent.SendAsync("score this");
        Assert.Equal("after-connect", reply2);
        Assert.Equal(2, chatClient.RecordedToolSnapshots.Count);
        Assert.Equal(["play_track", "read_pdf_pages"], chatClient.RecordedToolSnapshots[1]);

        // 3. Environment disconnects -> next SendAsync removes remote tool.
        env.SetConnected(false, []);

        chatClient.EnqueueText("after-disconnect");
        string reply3 = await agent.SendAsync("chat again");
        Assert.Equal("after-disconnect", reply3);
        Assert.Equal(3, chatClient.RecordedToolSnapshots.Count);
        Assert.Equal(["play_track"], chatClient.RecordedToolSnapshots[2]);
    }

    [Fact]
    public async Task SendAsync_SnapshotsToolsPerTurnAndDeduplicatesByName() {
        var chatClient = new FakeChatModelClient();
        var env = new FakeSoundtrackEnvironment();
        var staticPlay = new FakeAgentTool("play_track", "static-play");
        var duplicatePlay = new FakeAgentTool("play_track", "remote-play-duplicate");

        var midTurnChangingTool = new FakeAgentTool("inspect_tool", _ => {
            // Mutate environment mid-turn while a tool loop is in progress.
            env.SetConnected(true, [new FakeAgentTool("late_tool", "late")]);
            return "inspected";
        });

        env.SetConnected(true, [duplicatePlay, midTurnChangingTool]);
        var agent = new CloudAgent(chatClient, [staticPlay], env, new StubSystemPromptProvider("System"));

        // Active tools should deduplicate 'play_track' keeping the first (static) instance.
        IReadOnlyList<IAgentTool> active = agent.GetActiveTools();
        Assert.Equal(["play_track", "inspect_tool"], active.Select(t => t.Name).ToArray());

        // Turn 1: model calls inspect_tool, which mutates env mid-turn, then model responds on iteration 2.
        chatClient.EnqueueToolCall("call-1", "inspect_tool");
        chatClient.EnqueueText("done");

        string reply = await agent.SendAsync("run tool");
        Assert.Equal("done", reply);

        // Both CompleteAsync calls inside the same SendAsync turn must see the exact same tool snapshot.
        Assert.Equal(2, chatClient.RecordedToolSnapshots.Count);
        Assert.Equal(["play_track", "inspect_tool"], chatClient.RecordedToolSnapshots[0]);
        Assert.Equal(["play_track", "inspect_tool"], chatClient.RecordedToolSnapshots[1]);

        // Next SendAsync call picks up the new tool.
        chatClient.EnqueueText("next-turn");
        await agent.SendAsync("next");
        Assert.Equal(["play_track", "late_tool"], chatClient.RecordedToolSnapshots[2]);
    }

    private sealed class StubSystemPromptProvider(string prompt) : ISystemPromptProvider {
        public string GetSystemPrompt() => prompt;
    }

    private sealed class FakeAgentTool : IAgentTool {
        private readonly Func<JsonElement, string> _handler;

        public FakeAgentTool(string name, string output)
            : this(name, _ => output) {
        }

        public FakeAgentTool(string name, Func<JsonElement, string> handler) {
            Name = name;
            _handler = handler;
        }

        public string Name { get; }
        public string Description => $"Fake {Name}";
        public object ParametersSchema => new { type = "object" };

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(arguments));
    }

    private sealed class FakeChatModelClient : IChatModelClient {
        private readonly Queue<AgentMessage> _replies = new();

        public string ProviderName => "FakeCloud";
        public List<string[]> RecordedToolSnapshots { get; } = [];

        public void EnqueueText(string text) =>
            _replies.Enqueue(new AgentMessage(AgentRole.Assistant, text));

        public void EnqueueToolCall(string callId, string toolName) =>
            _replies.Enqueue(new AgentMessage(AgentRole.Assistant, null) {
                ToolCalls = [new AgentToolCall(callId, toolName, AgentToolCall.EmptyArguments())]
            });

        public Task<AgentMessage> CompleteAsync(
            string model,
            IReadOnlyList<AgentMessage> conversation,
            IReadOnlyList<IAgentTool> tools,
            CancellationToken cancellationToken) {
            RecordedToolSnapshots.Add([.. tools.Select(t => t.Name)]);
            return Task.FromResult(_replies.Dequeue());
        }
    }

    private sealed class FakeSoundtrackEnvironment : ISoundtrackEnvironment {
        private bool _isConnected;
        private IReadOnlyList<IAgentTool> _remoteTools = [];

        public bool IsConnected => _isConnected;
        public string? EnvironmentId => _isConnected ? "fake-env" : null;
        public string? DisplayName => _isConnected ? "Fake Environment" : null;
        public string? PromptInstructions => _isConnected ? "Use fake tools when needed." : null;
        public string? PromptEmptyHint => "Connect fake environment.";
        public bool HasActiveContext => false;
        public IReadOnlyList<AgentToolDescriptor> DeclaredTools => [];
        public IReadOnlyList<IAgentTool> RemoteTools => _remoteTools;

        public event Action? StateChanged;
        public event Action<EnvironmentSignal>? ContextChanged;
        public event Action? ContextReset;

        public void SetConnected(bool connected, IReadOnlyList<IAgentTool> tools) {
            _isConnected = connected;
            _remoteTools = tools;
            StateChanged?.Invoke();
        }

        public Task<EnvironmentUpdate?> PrepareUpdateAsync(
            bool forceFreshStart,
            string? explicitReason = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<EnvironmentUpdate?>(null);

        internal void RaiseReset() => ContextReset?.Invoke();
        internal void RaiseChanged(EnvironmentSignal signal) => ContextChanged?.Invoke(signal);
    }
}
