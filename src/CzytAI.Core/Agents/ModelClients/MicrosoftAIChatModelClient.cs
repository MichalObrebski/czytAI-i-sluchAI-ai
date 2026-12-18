using System.Text.Json;

using CzytAI.Contracts.Agents;

using Microsoft.Extensions.AI;

using AIChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace CzytAI.Core.Agents.ModelClients;

/// <summary>
/// Bridge to Microsoft.Extensions.AI: lets <see cref="CloudAgent"/> use any
/// <see cref="IChatClient"/> from that library.
/// </summary>
public sealed class MicrosoftAIChatModelClient : IChatModelClient {
    private readonly IChatClient _chatClient;

    public MicrosoftAIChatModelClient(IChatClient chatClient, string providerName) {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        ProviderName = providerName;
    }

    public string ProviderName { get; }

    public async Task<AgentMessage> CompleteAsync(
        string model,
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> tools,
        CancellationToken cancellationToken) {
        var options = new ChatOptions {
            ModelId = model,
            ToolMode = ChatToolMode.Auto,
            Tools = [.. tools
                .Select(tool => (AITool)AIFunctionFactory.CreateDeclaration(
                    tool.Name,
                    tool.Description,
                    JsonSerializer.SerializeToElement(tool.ParametersSchema)))],
        };

        ChatResponse response = await _chatClient.GetResponseAsync(conversation.Select(ToAIMessage), options, cancellationToken);
        AIChatMessage reply = response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant)
            ?? new AIChatMessage(ChatRole.Assistant, response.Text);

        var toolCalls = reply.Contents
            .OfType<FunctionCallContent>()
            .Select(call => new AgentToolCall(
                call.CallId,
                call.Name,
                JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, object?>())))
            .ToList();

        return new AgentMessage(AgentRole.Assistant, reply.Text) {
            ToolCalls = toolCalls,
            ProviderState = reply,
        };
    }

    private static AIChatMessage ToAIMessage(AgentMessage message) => message.Role switch {
        AgentRole.System => new AIChatMessage(ChatRole.System, message.Content),
        AgentRole.User => new AIChatMessage(ChatRole.User, message.Content),
        AgentRole.Assistant when message.ProviderState is AIChatMessage original => original,
        AgentRole.Assistant => new AIChatMessage(ChatRole.Assistant, BuildAssistantContents(message)),
        AgentRole.Tool => new AIChatMessage(ChatRole.Tool, [new FunctionResultContent(message.ToolCallId ?? string.Empty, message.Content)]),
        _ => throw new ArgumentOutOfRangeException(nameof(message), message.Role, "Unknown message role."),
    };

    private static List<AIContent> BuildAssistantContents(AgentMessage message) {
        var contents = new List<AIContent>();
        if (!string.IsNullOrEmpty(message.Content)) {
            contents.Add(new TextContent(message.Content));
        }

        foreach (AgentToolCall call in message.ToolCalls) {
            Dictionary<string, object?>? arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments.GetRawText());
            contents.Add(new FunctionCallContent(call.Id, call.Name, arguments));
        }

        return contents;
    }
}
