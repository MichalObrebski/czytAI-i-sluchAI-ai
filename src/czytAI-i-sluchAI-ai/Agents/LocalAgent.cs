using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using czytAI_i_sluchAI_ai.Agents.Messages;

namespace czytAI_i_sluchAI_ai.Agents;

/// <summary>
/// Agent backed by a model running locally in Ollama (https://ollama.com).
/// Uses Ollama's native chat API, which supports tool calling.
/// </summary>
/// <remarks>
/// The model must be downloaded first: <c>ollama pull &lt;Model&gt;</c>. It also has to
/// support tool calling (look for the "tools" tag in the Ollama model library).
/// </remarks>
public sealed class LocalAgent : Agent
{
    /// <summary>Ollama model name. Changing this constant switches the local model.</summary>
    public const string Model = "granite4.2:3b";

    private const string ChatEndpoint = "http://localhost:11434/api/chat";

    private readonly HttpClient _httpClient;

    /// <param name="httpClient">
    /// Optional. Local models can be slow on modest hardware, so the default client waits
    /// up to five minutes for an answer.
    /// </param>
    public LocalAgent(IEnumerable<IAgentTool> tools, string systemPrompt, HttpClient? httpClient = null)
        : base(tools, systemPrompt)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public override string Description => $"local model {Model} (Ollama)";

    protected override async Task<AgentMessage> CompleteAsync(IReadOnlyList<AgentMessage> conversation, CancellationToken cancellationToken)
    {
        var request = new
        {
            model = Model,
            messages = conversation.Select(ToOllamaMessage).ToArray(),
            tools = Tools.Select(tool => new
            {
                type = "function",
                function = new
                {
                    name = tool.Name,
                    description = tool.Description,
                    parameters = tool.ParametersSchema,
                },
            }).ToArray(),

            // One complete JSON response instead of a stream of partial ones.
            stream = false,
        };

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsJsonAsync(ChatEndpoint, request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException($"Could not reach Ollama at {ChatEndpoint}. Is Ollama running? {ex.Message}", ex);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Ollama request failed ({(int)response.StatusCode}): {body}");
            }

            using var json = JsonDocument.Parse(body);
            return FromOllamaMessage(json.RootElement.GetProperty("message"));
        }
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

    private static AgentMessage FromOllamaMessage(JsonElement message)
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

                // Older Ollama versions do not give calls an id; a generated one keeps results linked.
                string id = call.TryGetProperty("id", out var idElement) && idElement.GetString() is { Length: > 0 } existingId
                    ? existingId
                    : Guid.NewGuid().ToString("N");

                toolCalls.Add(new AgentToolCall(
                    id,
                    function.GetProperty("name").GetString() ?? string.Empty,
                    AgentToolCall.ParseArguments(function.TryGetProperty("arguments", out var args) ? args : default)));
            }
        }

        return new AgentMessage(AgentRole.Assistant, content) { ToolCalls = toolCalls };
    }
}
