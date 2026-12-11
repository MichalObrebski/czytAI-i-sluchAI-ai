using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using czytAI_i_sluchAI_ai.Agents.Messages;

namespace czytAI_i_sluchAI_ai.Agents.ModelClients;

/// <summary>
/// JSON handling shared by chat APIs that follow the OpenAI chat format (Ollama, Gemini and
/// many others): the same tool declarations, the same shape of the model's reply.
/// Adapters still build their own messages, because the APIs differ in the details.
/// </summary>
internal static class ChatApiJson
{
    /// <summary>Tool declarations in the "function" format.</summary>
    public static object[] DeclareTools(IReadOnlyList<IAgentTool> tools) =>
        tools.Select(tool => (object)new
        {
            type = "function",
            function = new
            {
                name = tool.Name,
                description = tool.Description,
                parameters = tool.ParametersSchema,
            },
        }).ToArray();

    /// <summary>
    /// Sends the request body as JSON and returns the parsed response.
    /// Throws <see cref="HttpRequestException"/> with the API's error text when the call fails.
    /// </summary>
    public static async Task<JsonElement> PostAsync(
        HttpClient httpClient,
        string apiName,
        string endpoint,
        object body,
        string? bearerToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        if (bearerToken is not null)
        {
            // Set per request rather than on the shared HttpClient, which other APIs use too.
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        }

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException($"Could not reach {apiName} at {endpoint}. {ex.Message}", ex);
        }

        using (response)
        {
            string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{apiName} request failed ({(int)response.StatusCode}): {responseBody}");
            }

            using var json = JsonDocument.Parse(responseBody);
            return json.RootElement.Clone();
        }
    }

    /// <summary>
    /// Reads the model's reply message: its text and the tools it asked to call.
    /// The original message is kept in <see cref="AgentMessage.ProviderState"/> for adapters
    /// that must send it back unchanged.
    /// </summary>
    public static AgentMessage ReadAssistantMessage(JsonElement message)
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

                // Some APIs (such as older Ollama versions) give calls no id; a generated one
                // still links each result to its call inside the conversation.
                string id = call.TryGetProperty("id", out var idElement) && idElement.GetString() is { Length: > 0 } existingId
                    ? existingId
                    : Guid.NewGuid().ToString("N");

                toolCalls.Add(new AgentToolCall(
                    id,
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
