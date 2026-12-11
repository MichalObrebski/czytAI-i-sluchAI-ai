using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using czytAI_i_sluchAI_ai.Agents.Messages;

namespace czytAI_i_sluchAI_ai.Agents.ModelClients;

/// <summary>
/// Adapter for Google Gemini, through its OpenAI-compatible chat completions endpoint.
/// </summary>
/// <remarks>
/// Gemini attaches a thought signature to every tool call and rejects the next request if
/// the signature is missing. To keep it, the model's message is stored as received in
/// <see cref="AgentMessage.ProviderState"/> and sent back unchanged.
/// </remarks>
public sealed class GeminiChatModelClient : IChatModelClient
{
    private const string ChatEndpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";

    private readonly HttpClient _httpClient;
    private readonly string _apiKey;

    /// <param name="apiKey">Gemini API key, from https://aistudio.google.com/apikey.</param>
    /// <param name="httpClient">Optional; by default a client with a five-minute timeout.</param>
    public GeminiChatModelClient(string apiKey, HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _apiKey = apiKey;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public string ProviderName => "Gemini";

    public async Task<AgentMessage> CompleteAsync(
        string model,
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> tools,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            model,
            messages = conversation.Select(ToGeminiMessage).ToArray(),
            tools = tools.Select(tool => new
            {
                type = "function",
                function = new
                {
                    name = tool.Name,
                    description = tool.Description,
                    parameters = tool.ParametersSchema,
                },
            }).ToArray(),
            tool_choice = "auto",
        };

        // The key is set per request rather than on the shared HttpClient, so the same
        // HttpClient can safely serve other APIs too.
        using var request = new HttpRequestMessage(HttpMethod.Post, ChatEndpoint)
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Gemini API request failed ({(int)response.StatusCode}): {responseBody}");
        }

        using var json = JsonDocument.Parse(responseBody);
        var message = json.RootElement.GetProperty("choices")[0].GetProperty("message").Clone();
        return FromGeminiMessage(message);
    }

    private static object ToGeminiMessage(AgentMessage message) => message.Role switch
    {
        AgentRole.System => new { role = "system", content = message.Content ?? string.Empty },
        AgentRole.User => new { role = "user", content = message.Content ?? string.Empty },

        // A message this adapter received earlier goes back exactly as Gemini sent it.
        AgentRole.Assistant when message.ProviderState is JsonElement original => original,
        AgentRole.Assistant => new
        {
            role = "assistant",
            content = message.Content,
            tool_calls = message.ToolCalls.Select(call => new
            {
                id = call.Id,
                type = "function",
                function = new { name = call.Name, arguments = call.Arguments.GetRawText() },
            }).ToArray(),
        },

        AgentRole.Tool => new { role = "tool", tool_call_id = message.ToolCallId, content = message.Content ?? string.Empty },

        _ => throw new ArgumentOutOfRangeException(nameof(message), message.Role, "Unknown message role."),
    };

    private static AgentMessage FromGeminiMessage(JsonElement message)
    {
        string? content = message.TryGetProperty("content", out var contentElement) && contentElement.ValueKind == JsonValueKind.String
            ? contentElement.GetString()
            : null;

        var toolCalls = new List<AgentToolCall>();
        if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in calls.EnumerateArray())
            {
                var function = call.GetProperty("function");
                toolCalls.Add(new AgentToolCall(
                    call.GetProperty("id").GetString() ?? string.Empty,
                    function.GetProperty("name").GetString() ?? string.Empty,
                    AgentToolCall.ParseArguments(function.TryGetProperty("arguments", out var args) ? args : default)));
            }
        }

        return new AgentMessage(AgentRole.Assistant, content)
        {
            ToolCalls = toolCalls,
            ProviderState = message,
        };
    }
}
