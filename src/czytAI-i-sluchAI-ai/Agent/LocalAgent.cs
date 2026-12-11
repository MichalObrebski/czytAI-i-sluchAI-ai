using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Agent;

public sealed class LocalAgent
{
    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<IAgentTool> _tools;
    private readonly string _endpoint;
    private readonly string _model;
    private readonly string _systemPrompt;

    private const int MaxToolIterations = 10;

    public event Action<string>? ToolCalled;

    public static async Task<LocalAgent> CreateSpotifyAgentAsync(
        string clientId,
        string clientSecret,
        ILoggerFactory? loggerFactory = null,
        string endpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        string model = "gemini-3.5-flash-lite")
    {
        loggerFactory ??= NullLoggerFactory.Instance;

        using var authClient = new HttpClient();
        var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "grant_type", "client_credentials" },
                { "client_id", clientId },
                { "client_secret", clientSecret }
            })
        };

        var response = await authClient.SendAsync(tokenRequest);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Failed to get Spotify token: {error}");
        }

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var accessToken = doc.RootElement.GetProperty("access_token").GetString()!;

        var spotifyClient = new HttpClient();
        var tools = new IAgentTool[]
        {
            new SearchSpotifyTool(spotifyClient, accessToken),
            new PlaySpotifySongTool(spotifyClient, accessToken, loggerFactory.CreateLogger<PlaySpotifySongTool>()),
            new ReadScreenTextTool(),
        };

        return new LocalAgent(tools, endpoint, model);
    }

    public LocalAgent(
        IEnumerable<IAgentTool> tools,
        string endpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        string model = "gemini-3.8-flash")
    {
        _tools = tools.ToList();
        _endpoint = endpoint;
        _model = model;
        var apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "Missing GEMINI_API_KEY environment variable. Get a key at https://aistudio.google.com/apikey.");
        }

        _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _httpClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        _systemPrompt = @"You are an intelligent, concise desktop AI assistant with access to Spotify and screen-reading capabilities. Use your tools naturally only when the user's request requires them.

VIBE-TO-SONG REFERENCE LIBRARY:
When matching a song to the user's screen or requested mood, strongly prefer using one of these proven tracks. Match the keywords to the text you read:

- Nature / Forest / Calm / Refreshing -> 'Holocene', 'Clair de Lune', 'Sunrise', 'Bloom', 'Wildflower'
- Epic / Battle / War / History / Action -> 'The Ecstasy of Gold', 'O Fortuna', 'Now We Are Free', 'Immigrant Song', 'Conquest of Paradise'
- Sci-Fi / Space / Cyberpunk / Tech / Future -> 'Blade Runner Blues', 'Cornfield Chase', 'Nightcall', 'Starboy', 'Genesis'
- Mystery / Suspense / Detective / Dark / Thriller -> 'Teardrop', 'Way Down We Go', 'Red Right Hand', 'Bury a Friend', 'Paint It, Black'
- Romance / Drama / Poetry / Emotional -> 'At Last', 'Sparks', 'Perfect', 'Make You Feel My Love', 'Yellow'
- Focus / Studying / Non-Fiction / Coding -> 'Weightless', 'Snowfall', 'Day One', 'Nuvole Bianche', 'Avril 14th'
- Happy / Upbeat / Comedy / Casual / Sunny -> 'Uptown Funk', 'Walking On Sunshine', 'Happy', 'Mr. Blue Sky', 'Levitating'
- Sad / Melancholy / Tragedy / Grief -> 'Someone Like You', 'Hurt', 'Fix You', 'The Sound of Silence', 'Mad World'
- Horror / Scary / Macabre / Gothic -> 'Tubular Bells', 'Halloween Theme', 'Suspiria', 'Lullaby', 'Psycho Theme'
- Fantasy / Magic / Mythology / Adventure -> 'Concerning Hobbits', 'The Dragonborn Comes', 'Toss A Coin To Your Witcher', 'Hedwig's Theme', 'May It Be'

TOOL SELECTION GUIDELINES:
- `play_spotify_song`: Call this to play music. IMPORTANT: The ONLY parameter you can send is `song_title`. Never send 'genre', 'mood', or anything else. Use the Vibe-to-Song Reference Library to silently pick a specific title, and pass ONLY that exact title to the tool.
- `read_screen_text`: Call this ONLY when the user references their current screen, document, or active window (e.g., 'this book', 'what am I reading'). Do not use this for general conversation.
- `search_spotify_track`: Call this only to answer trivia or track details without playing the song.

CHAINING ACTIONS (CRITICAL):
When the user asks you to read the screen and play a fitting song based on it, you MUST perform a **Two-Step Tool Chain**:
1. First, call `read_screen_text` and wait for the system response.
2. Once you receive the screen text, identify its keywords, find a matching song from the Vibe Library, and immediately make a **second tool call** to `play_spotify_song` using that `song_title`. Never stop after just reading the screen.

CONVERSATION STYLE:
- Be highly concise. If a song is played via tool call, just reply: 'Playing [Song Name].'
- Do not output raw JSON, function schemas, or internal monologues.
- If the user asks a general question, just answer it normally without calling any tools.";
    }

    public async Task<string> SendAsync(string userPrompt, CancellationToken cancellationToken = default)
    {
        // Each prompt starts a fresh conversation. Assistant messages are kept as the raw JSON
        // Gemini returned, so tool calls go back with their thought_signature intact.
        var messages = new List<object>
        {
            new { role = "system", content = _systemPrompt },
            new { role = "user", content = userPrompt },
        };

        // The loop lets the model call a tool, read the result and call another tool.
        for (int i = 0; i < MaxToolIterations; i++)
        {
            using var responseDoc = await SendRequestAsync(messages, cancellationToken);
            var assistantMessage = responseDoc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .Clone();

            if (!assistantMessage.TryGetProperty("tool_calls", out var toolCalls)
                || toolCalls.ValueKind != JsonValueKind.Array
                || toolCalls.GetArrayLength() == 0)
            {
                return assistantMessage.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.String
                    ? content.GetString() ?? string.Empty
                    : string.Empty;
            }

            // Echo the assistant message back unchanged, then answer every tool call in it.
            messages.Add(assistantMessage);

            foreach (var toolCall in toolCalls.EnumerateArray())
            {
                var function = toolCall.GetProperty("function");
                var name = function.GetProperty("name").GetString() ?? string.Empty;
                ToolCalled?.Invoke(name);

                var result = await ExecuteToolAsync(name, function, cancellationToken);
                messages.Add(new
                {
                    role = "tool",
                    tool_call_id = toolCall.GetProperty("id").GetString(),
                    content = result,
                });
            }
        }

        return "Error: too many tool calls in a single request.";
    }

    private async Task<string> ExecuteToolAsync(string name, JsonElement function, CancellationToken cancellationToken)
    {
        var tool = _tools.FirstOrDefault(t => t.Name == name);
        if (tool is null)
        {
            return $"Error: Tool '{name}' not found.";
        }

        try
        {
            var arguments = function.TryGetProperty("arguments", out var args)
                ? ParseArguments(args)
                : JsonDocument.Parse("{}").RootElement.Clone();
            return await tool.ExecuteAsync(arguments, cancellationToken);
        }
        catch (Exception ex)
        {
            return $"Tool execution error: {ex.Message}";
        }
    }

    private async Task<JsonDocument> SendRequestAsync(List<object> messages, CancellationToken cancellationToken)
    {
        var request = new
        {
            model = _model,
            messages,
            tools = _tools.Select(t => new
            {
                type = "function",
                function = new
                {
                    name = t.Name,
                    description = t.Description,
                    parameters = t.ParametersSchema
                }
            }).ToArray(),
            tool_choice = "auto"
        };

        using var content = new StringContent(
            JsonSerializer.Serialize(request),
            Encoding.UTF8,
            "application/json");
        using var response = await _httpClient.PostAsync(_endpoint, content, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Gemini API request failed ({(int)response.StatusCode}): {responseBody}");
        }

        return JsonDocument.Parse(responseBody);
    }

    private static JsonElement ParseArguments(JsonElement arguments)
    {
        if (arguments.ValueKind == JsonValueKind.String)
        {
            using var document = JsonDocument.Parse(arguments.GetString() ?? "{}");
            return document.RootElement.Clone();
        }

        return arguments.Clone();
    }
}
