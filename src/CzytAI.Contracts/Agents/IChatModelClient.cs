namespace CzytAI.Contracts.Agents;

/// <summary>
/// Common interface of chat model APIs. Each API gets its own adapter that translates
/// <see cref="AgentMessage"/> to and from the API's format.
/// </summary>
public interface IChatModelClient {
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
