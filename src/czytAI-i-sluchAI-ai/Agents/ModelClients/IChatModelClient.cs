using czytAI_i_sluchAI_ai.Agents.Messages;

namespace czytAI_i_sluchAI_ai.Agents.ModelClients;

/// <summary>
/// Common interface of cloud model APIs. Each API gets its own adapter that translates
/// <see cref="AgentMessage"/> to and from the API's format, so <see cref="CloudAgent"/>
/// can use any of them.
/// </summary>
/// <remarks>
/// Two ways to add a new API:
/// <list type="bullet">
/// <item>write an adapter for it, like <see cref="GeminiChatModelClient"/>;</item>
/// <item>use a ready-made Microsoft.Extensions.AI client (OpenAI, Azure, Ollama and others
/// ship one) and wrap it in <see cref="MicrosoftAIChatModelClient"/>.</item>
/// </list>
/// </remarks>
public interface IChatModelClient
{
    /// <summary>Name of the API, for display, such as "Gemini".</summary>
    string ProviderName { get; }

    /// <summary>
    /// Sends the conversation and returns the model's reply: text, or tool calls in
    /// <see cref="AgentMessage.ToolCalls"/>.
    /// </summary>
    /// <param name="model">Model name in the API's own naming.</param>
    /// <param name="conversation">The whole conversation so far, system prompt first.</param>
    /// <param name="tools">Tools the model may call.</param>
    Task<AgentMessage> CompleteAsync(
        string model,
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> tools,
        CancellationToken cancellationToken);
}
