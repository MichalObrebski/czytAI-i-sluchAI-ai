using czytAI_i_sluchAI_ai.Agents.Messages;
using czytAI_i_sluchAI_ai.Agents.ModelClients;

namespace czytAI_i_sluchAI_ai.Agents;

/// <summary>
/// Agent backed by a cloud model. The API is not fixed: it is whatever
/// <see cref="IChatModelClient"/> adapter is passed in.
/// </summary>
public sealed class CloudAgent : Agent
{
    /// <summary>
    /// Model name. Changing this constant switches the cloud model. The name must be one
    /// the adapter's API knows, so switching to another API usually means changing it too.
    /// </summary>
    public const string Model = "gemini-3.5-flash-lite";

    private readonly IChatModelClient _client;

    public CloudAgent(IChatModelClient client, IEnumerable<IAgentTool> tools, string systemPrompt)
        : base(tools, systemPrompt)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public override string Description => $"cloud model {Model} ({_client.ProviderName})";

    protected override Task<AgentMessage> CompleteAsync(IReadOnlyList<AgentMessage> conversation, CancellationToken cancellationToken) =>
        _client.CompleteAsync(Model, conversation, Tools, cancellationToken);
}
