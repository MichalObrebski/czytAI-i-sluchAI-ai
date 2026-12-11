using System.Net.Http;
using czytAI_i_sluchAI_ai.Agents.Messages;

namespace czytAI_i_sluchAI_ai.Agents.ModelClients;

/// <summary>
/// Adapter for Ollama's native chat API (https://ollama.com), which supports tool calling.
/// </summary>
public sealed class OllamaChatModelClient : IChatModelClient
{
    private const string ChatEndpoint = "http://localhost:11434/api/chat";

    private readonly HttpClient _httpClient;

    public OllamaChatModelClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public string ProviderName => "Ollama";

    public async Task<AgentMessage> CompleteAsync(
        string model,
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> tools,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            model,
            messages = conversation.Select(ToOllamaMessage).ToArray(),
            tools = ChatApiJson.DeclareTools(tools),

            // One complete JSON response instead of a stream of partial ones.
            stream = false,
        };

        var response = await ChatApiJson.PostAsync(_httpClient, "Ollama", ChatEndpoint, body, bearerToken: null, cancellationToken);
        return ChatApiJson.ReadAssistantMessage(response.GetProperty("message"));
    }

    private static object ToOllamaMessage(AgentMessage message) => message.Role switch
    {
        AgentRole.System => new { role = "system", content = message.Content ?? string.Empty },
        AgentRole.User => new { role = "user", content = message.Content ?? string.Empty },

        // Ollama sends arguments as a JSON object (not a string) and expects them back the same way.
        AgentRole.Assistant => new
        {
            role = "assistant",
            content = message.Content ?? string.Empty,
            tool_calls = message.ToolCalls.Select(call => new
            {
                function = new { name = call.Name, arguments = call.Arguments },
            }).ToArray(),
        },

        // Ollama links a result to its call by the tool's name.
        AgentRole.Tool => new { role = "tool", content = message.Content ?? string.Empty, tool_name = message.ToolName },

        _ => throw new ArgumentOutOfRangeException(nameof(message), message.Role, "Unknown message role."),
    };
}
