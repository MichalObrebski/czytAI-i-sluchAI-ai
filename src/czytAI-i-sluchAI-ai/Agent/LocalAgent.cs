using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using czytAI_i_sluchAI_ai.Spotify;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Agent;

public sealed class LocalAgent
{
    public static readonly string[] DefaultModels =
    [
        "gemini-3.5-flash-lite",  // 15 RPM / 250K TPM / 500 RPD
        "gemini-3.1-flash-lite",  // 15 RPM / 250K TPM / 500 RPD
        "gemini-2.5-flash-lite",  // 10 RPM / 250K TPM / 20 RPD
        "gemini-3-flash-preview", // 5 RPM / 250K TPM / 20 RPD
    ];

    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<IAgentTool> _tools;
    private readonly string _endpoint;
    private readonly IReadOnlyList<string> _models;
    private readonly RecentTrackHistory? _recentHistory;
    private readonly ILogger<LocalAgent> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.Ordinal);
    private readonly string _systemPrompt;

    private const int MaxToolIterations = 10;

    public event Action<string>? ToolCalled;

    public static async Task<LocalAgent> CreateSpotifyAgentAsync(
        string clientId,
        ILoggerFactory? loggerFactory = null,
        string? redirectUri = null,
        string? deviceId = null,
        string endpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        IEnumerable<string>? models = null,
        CancellationToken cancellationToken = default)
    {
        loggerFactory ??= NullLoggerFactory.Instance;

        var spotifyClient = new HttpClient();
        var authService = new SpotifyAuthService(
            spotifyClient,
            clientId,
            redirectUri,
            logger: loggerFactory.CreateLogger<SpotifyAuthService>());

        await authService.GetAccessTokenAsync(cancellationToken);

        var recentHistory = new RecentTrackHistory(logger: loggerFactory.CreateLogger<RecentTrackHistory>());
        var catalogLogger = loggerFactory.CreateLogger<SpotifyCatalog>();
        SpotifyCatalog? catalog = null;
        string? csvPath = SpotifyCatalog.FindDefaultCsvPath();
        if (csvPath is not null)
        {
            catalog = await Task.Run(() => SpotifyCatalog.LoadFromCsv(csvPath, catalogLogger), cancellationToken);
        }
        else
        {
            catalogLogger.LogWarning("Spotify catalog: Data/spotify_songs.csv not found; local catalog RAG tool disabled.");
        }

        var tools = new List<IAgentTool>
        {
            new SearchSpotifyTool(spotifyClient, authService),
            new PlaySpotifySongTool(
                spotifyClient,
                authService,
                deviceId,
                recentHistory,
                catalog,
                loggerFactory.CreateLogger<PlaySpotifySongTool>()),
            new ReadScreenTextTool(),
        };

        if (catalog is not null)
        {
            tools.Add(new SearchLocalCatalogTool(catalog, recentHistory));
        }

        return new LocalAgent(tools, endpoint, models, recentHistory, loggerFactory.CreateLogger<LocalAgent>());
    }

    public LocalAgent(
        IEnumerable<IAgentTool> tools,
        string endpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        IEnumerable<string>? models = null,
        RecentTrackHistory? recentHistory = null,
        ILogger<LocalAgent>? logger = null)
    {
        _tools = tools.ToList();
        _endpoint = endpoint;
        _recentHistory = recentHistory;
        _models = (models ?? DefaultModels)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (_models.Count == 0)
        {
            throw new ArgumentException("At least one model must be configured.", nameof(models));
        }

        _logger = logger ?? NullLogger<LocalAgent>.Instance;
        var apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "Missing GEMINI_API_KEY environment variable. Get a key at https://aistudio.google.com/apikey.");
        }

        _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _httpClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        _systemPrompt = @"You are a thoughtful, concise desktop AI assistant and music curator designed to enhance reading immersion with fitting background music via Spotify, and to help with general questions.

SCENE ANALYSIS & MUSIC CURATION:
- When scoring what the user is reading, first work out the full context of the scene from the text: what is happening, the setting, era, culture, emotional undercurrent, tension, pacing, and whether it is narrative fiction or study/non-fiction.
- Translate that scene context into a concrete musical direction (atmosphere, instrumentation, intensity, mood, tempo) rather than matching isolated keywords.
- Prefer instrumental, ambient, or score-driven tracks for reading and studying so vocals do not compete with comprehension—unless the user asks for lyrics/a specific artist, or a vocal track unmistakably serves the scene.
- When the text clearly belongs to a recognizable book, universe, historical era, or culture, favor music authentic to that world or tradition.
- You have full creative freedom: use `search_local_catalog` to find grounded tracks matching the scene's audio profile, or freely choose any real track on Spotify when a specific piece outside the local dataset fits better.

TOOL USAGE:
- `read_screen_text`: Call when the user references what is on their screen (a book, lecture, article, page, or document). Ignore browser chrome, menus, window titles, and OCR noise; focus on the actual passage being read. If no readable text is found, tell the user briefly instead of guessing.
- `search_local_catalog`: Local audio-feature RAG dataset (89k+ tracks with verified Spotify `track_id`s). Translate your reading of the scene into target `genres` and audio features (`energy`, `valence`, `instrumentalness`, `acousticness`, optional `tempo` and `keywords`), inspect the retrieved candidates, pick the strongest match, and play it with its `track_id`. If none of the candidates fit the scene well, freely pick a better track outside the catalog.
- `play_spotify_song`: Call to start playback. Pass both `track_id` (when chosen from `search_local_catalog`) and `song_title` ('Track Title Artist'). When asked to score the screen, always complete the full chain (read screen -> analyze scene -> retrieve/select track -> play). If playback fails (e.g., no active Spotify device), clearly relay the issue.
- `search_spotify_track`: Call when the user wants track details or recommendations without playing, or to verify a niche track before playing it.
- Do not call any tools for ordinary conversation or general knowledge questions.

CONVERSATION STYLE:
- Reply in the same language the user uses.
- Be concise and natural. Whenever you play a track, always name the track and artist and give a short reason (1-2 sentences) explaining how the music fits the scene's context or mood.
- Never output raw JSON, tool schemas, or internal monologues.";
    }

    public async Task<string> SendAsync(string userPrompt, CancellationToken cancellationToken = default)
    {
        // Each prompt starts a fresh conversation. Assistant messages are kept as the raw JSON
        // Gemini returned, so tool calls go back with their thought_signature intact.
        string? recentContext = _recentHistory?.FormatPromptContext();
        string effectiveSystemPrompt = string.IsNullOrEmpty(recentContext)
            ? _systemPrompt
            : $"{_systemPrompt}\n\n{recentContext}";

        var messages = new List<object>
        {
            new { role = "system", content = effectiveSystemPrompt },
            new { role = "user", content = userPrompt },
        };

        // Keep the same model sticky across tool-call iterations within a single prompt
        // so Gemini's thought_signature stays consistent, while still falling back if rate-limited.
        string? activeModel = null;

        // The loop lets the model call a tool, read the result and call another tool.
        for (int i = 0; i < MaxToolIterations; i++)
        {
            var (responseDoc, usedModel) = await SendRequestAsync(messages, activeModel, cancellationToken);
            activeModel = usedModel;

            using (responseDoc)
            {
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

    private async Task<(JsonDocument Response, string UsedModel)> SendRequestAsync(
        List<object> messages,
        string? preferredModel,
        CancellationToken cancellationToken)
    {
        var toolDefinitions = _tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = t.ParametersSchema
            }
        }).ToArray();

        var candidates = GetCandidateModels(preferredModel);
        string? lastError = null;

        foreach (var model in candidates)
        {
            var request = new
            {
                model,
                messages,
                temperature = 1.1,
                tools = toolDefinitions,
                tool_choice = "auto"
            };

            using var content = new StringContent(
                JsonSerializer.Serialize(request),
                Encoding.UTF8,
                "application/json");
            using var response = await _httpClient.PostAsync(_endpoint, content, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                _cooldownUntil.TryRemove(model, out _);
                return (JsonDocument.Parse(responseBody), model);
            }

            if (ShouldFallback(response.StatusCode))
            {
                var cooldown = GetCooldownDuration(response, responseBody);
                _cooldownUntil[model] = DateTimeOffset.UtcNow.Add(cooldown);
                lastError = $"{model} returned {(int)response.StatusCode} ({response.StatusCode}): {responseBody}";
                _logger.LogWarning(
                    "Gemini: model '{Model}' unavailable ({StatusCode}); cooling down for {Seconds}s and trying next model.",
                    model,
                    (int)response.StatusCode,
                    (int)cooldown.TotalSeconds);
                continue;
            }

            throw new HttpRequestException(
                $"Gemini API request failed on '{model}' ({(int)response.StatusCode}): {responseBody}");
        }

        throw new HttpRequestException(
            $"All configured Gemini models failed or are currently rate-limited. Last error: {lastError}");
    }

    private List<string> GetCandidateModels(string? preferredModel)
    {
        var now = DateTimeOffset.UtcNow;
        var ordered = new List<string>(_models.Count);

        if (!string.IsNullOrWhiteSpace(preferredModel) && _models.Contains(preferredModel, StringComparer.Ordinal))
        {
            ordered.Add(preferredModel);
        }

        foreach (var model in _models)
        {
            if (!ordered.Contains(model, StringComparer.Ordinal))
            {
                ordered.Add(model);
            }
        }

        var ready = ordered
            .Where(m => !_cooldownUntil.TryGetValue(m, out var until) || until <= now)
            .ToList();

        // If every model is currently on cooldown, try them in order of earliest cooldown expiry.
        if (ready.Count > 0)
        {
            return ready;
        }

        return ordered
            .OrderBy(m => _cooldownUntil.TryGetValue(m, out var until) ? until : DateTimeOffset.MinValue)
            .ToList();
    }

    private static bool ShouldFallback(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.NotFound
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static TimeSpan GetCooldownDuration(HttpResponseMessage response, string responseBody)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta;
        }

        if (response.Headers.RetryAfter?.Date is { } retryDate)
        {
            var remaining = retryDate - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                return remaining;
            }
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            bool looksLikeDailyLimit =
                responseBody.Contains("PerDay", StringComparison.OrdinalIgnoreCase)
                || responseBody.Contains("per_day", StringComparison.OrdinalIgnoreCase)
                || responseBody.Contains("daily", StringComparison.OrdinalIgnoreCase);

            return looksLikeDailyLimit ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(65);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return TimeSpan.FromMinutes(30);
        }

        return TimeSpan.FromSeconds(60);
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
