using System.Net;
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
    /// Throws <see cref="ModelUnavailableException"/> when another model might still work
    /// (rate limit, outage, unknown model), and <see cref="HttpRequestException"/> with the
    /// API's error text for any other failure.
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
            if (IsModelUnavailable(response.StatusCode))
            {
                throw new ModelUnavailableException(
                    $"{apiName} returned {(int)response.StatusCode} ({response.StatusCode}): {responseBody}",
                    SuggestCooldown(response, responseBody));
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{apiName} request failed ({(int)response.StatusCode}): {responseBody}");
            }

            using var json = JsonDocument.Parse(responseBody);
            return json.RootElement.Clone();
        }
    }

    private static bool IsModelUnavailable(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.NotFound
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    /// <summary>
    /// How long to leave the model alone: what the API asks for in Retry-After, otherwise an
    /// estimate. A daily quota resets much later than a per-minute one, and a model the API
    /// does not know (404) will not appear soon.
    /// </summary>
    private static TimeSpan SuggestCooldown(HttpResponseMessage response, string responseBody)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta;
        }

        if (response.Headers.RetryAfter?.Date is { } retryDate && retryDate > DateTimeOffset.UtcNow)
        {
            return retryDate - DateTimeOffset.UtcNow;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            bool looksLikeDailyLimit =
                responseBody.Contains("PerDay", StringComparison.OrdinalIgnoreCase)
                || responseBody.Contains("per_day", StringComparison.OrdinalIgnoreCase)
                || responseBody.Contains("daily", StringComparison.OrdinalIgnoreCase);

            return looksLikeDailyLimit ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(65);
        }

        return response.StatusCode == HttpStatusCode.NotFound
            ? TimeSpan.FromMinutes(30)
            : TimeSpan.FromSeconds(60);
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
