using System.Net.Http;
using czytAI_i_sluchAI_ai.Agents.Messages;
using czytAI_i_sluchAI_ai.Agents.ModelClients;
using czytAI_i_sluchAI_ai.Agents.Prompts;

namespace czytAI_i_sluchAI_ai.Agents;

/// <summary>
/// Agent backed by a model running locally in Ollama.
/// </summary>
/// <remarks>
/// The model must be downloaded first (<c>ollama pull &lt;Model&gt;</c>) and has to support
/// tool calling (look for the "tools" tag in the Ollama model library).
/// </remarks>
public sealed class LocalAgent : Agent
{
    /// <summary>Ollama model name. Changing this constant switches the local model.</summary>
    public const string Model = "granite4.2:3b";

    private readonly OllamaChatModelClient _client;

    public LocalAgent(IEnumerable<IAgentTool> tools, ISystemPromptProvider systemPrompt, HttpClient httpClient)
        : base(tools, systemPrompt)
    {
        _client = new OllamaChatModelClient(httpClient);
    }

    public override string Description => $"local model {Model} ({_client.ProviderName})";

    protected override Task<AgentMessage> CompleteAsync(IReadOnlyList<AgentMessage> conversation, CancellationToken cancellationToken) =>
        _client.CompleteAsync(Model, conversation, Tools, cancellationToken);
}
