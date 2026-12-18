using System.Net.Http;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Core.Agents.ModelClients;

namespace CzytAI.Core.Agents;

/// <summary>
/// Agent backed by a model running locally in Ollama.
/// </summary>
public sealed class LocalAgent : Agent {
    public const string Model = "granite4.2:3b";

    private readonly OllamaChatModelClient _client;

    public LocalAgent(Func<IReadOnlyList<IAgentTool>> toolSource, ISystemPromptProvider systemPrompt, HttpClient httpClient)
        : base(toolSource, systemPrompt) {
        _client = new OllamaChatModelClient(httpClient);
    }

    public LocalAgent(
        IEnumerable<IAgentTool> staticTools,
        ISoundtrackEnvironment? environment,
        ISystemPromptProvider systemPrompt,
        HttpClient httpClient)
        : base(staticTools, environment, systemPrompt) {
        _client = new OllamaChatModelClient(httpClient);
    }

    public LocalAgent(IEnumerable<IAgentTool> tools, ISystemPromptProvider systemPrompt, HttpClient httpClient)
        : base(tools, systemPrompt) {
        _client = new OllamaChatModelClient(httpClient);
    }

    public override string Description => $"local model {Model} ({_client.ProviderName})";

    protected override Task<AgentMessage> CompleteAsync(
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> activeTools,
        CancellationToken cancellationToken) =>
        _client.CompleteAsync(Model, conversation, activeTools, cancellationToken);
}
