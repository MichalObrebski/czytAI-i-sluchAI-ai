using System.Net.Http;
using System.Text.Json;

using CzytAI.Contracts.Agents;

namespace CzytAI.Core.Agents.ModelClients;

/// <summary>
/// Adapter for Google Gemini, through its OpenAI-compatible chat completions endpoint.
/// </summary>
public sealed class GeminiChatModelClient : IChatModelClient {
    private const string ChatEndpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";
    private const double Temperature = 1.1;

    private readonly HttpClient _httpClient;
    private readonly string _apiKey;

    public GeminiChatModelClient(string apiKey, HttpClient httpClient) {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _apiKey = apiKey;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public string ProviderName => "Gemini";

    public async Task<AgentMessage> CompleteAsync(
        string model,
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> tools,
        CancellationToken cancellationToken) {
        var body = new {
            model,
            messages = conversation.Select(ToGeminiMessage).ToArray(),
            temperature = Temperature,
            tools = ChatApiJson.DeclareTools(tools),
            tool_choice = "auto",
        };

        JsonElement response = await ChatApiJson.PostAsync(_httpClient, "Gemini API", ChatEndpoint, body, _apiKey, cancellationToken);
        return ChatApiJson.ReadAssistantMessage(response.GetProperty("choices")[0].GetProperty("message"));
    }

    private static object ToGeminiMessage(AgentMessage message) => message.Role switch {
        AgentRole.System => new { role = "system", content = message.Content ?? string.Empty },
        AgentRole.User => new { role = "user", content = message.Content ?? string.Empty },
        AgentRole.Assistant when message.ProviderState is JsonElement original => original,
        AgentRole.Assistant => new {
            role = "assistant",
            content = message.Content,
            tool_calls = message.ToolCalls.Select(call => new {
                id = call.Id,
                type = "function",
                function = new { name = call.Name, arguments = call.Arguments.GetRawText() },
            }).ToArray(),
        },
        AgentRole.Tool => new { role = "tool", tool_call_id = message.ToolCallId, content = message.Content ?? string.Empty },
        _ => throw new ArgumentOutOfRangeException(nameof(message), message.Role, "Unknown message role."),
    };
}
